using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 套件宣告的計畫裝進應用程式（開啟、升版共用）：整份依宣告同步，並在紀錄模組記上計畫鍵，守衛只看這個鍵。
/// 升版時另外守兩件事：已經有執行紀錄就不能拿掉或改指紀錄模組、備註、單號欄位；範圍改了就關閉排程（U-35）。
/// </summary>
public class PlanInstaller(
    IModuleRepository modules, IRecordRepository records, IAppRepository apps, IPlanRepository plans, PlanCatalog catalog, PlanNotifier notifier,
    IUnitOfWork uow, IMessageCatalog messages, RequestLocale locale, Common.Security.ICurrentUser user, Common.Time.IBusinessTime time)
{
    /// <summary>新版拿掉或改了哪個計畫的紀錄，而它已經有執行紀錄；沒有回 null。</summary>
    public async Task<AppPlan?> LostRunLogAsync(App app, AppPackageData next, CancellationToken ct)
    {
        foreach (var old in PlanDeclarations.Parse(app.PlansJson))
        {
            var log = old.RunLog;
            if (next.Plans?.FirstOrDefault(p => p.Code == old.Code) is { RunLog: { } now } plan && SameMask(old, plan) && now.Module == log.Module && now.Lines == log.Lines && now.Note == log.Note
                && now.Header.Outputs == log.Header.Outputs && now.Columns.Output == log.Columns.Output) continue;
            if (app.Modules.FirstOrDefault(m => m.Code == log.Module) is { } member && await records.AnyByModuleAsync(member.ModuleId, ct)) return old;
        }
        return null;
    }

    /// <summary>
    /// 遮罩依目前的宣告決定（D-98）：舊的供給來源要都還在、對到同一欄、看的是同一份資料，合計也要同一欄，否則舊紀錄的那一欄就變成一般欄位。新增來源可以。
    /// 「夥伴從沒開過就不遮」靠整合與欄位認定，所以改掛整合、換日期欄位也算換來源。
    /// 計入的狀態可以增減；整組換掉就可能是另一個狀態欄位，視同換了來源。
    /// </summary>
    private static bool SameMask(AppPlan old, AppPlan now) =>
        old.RunLog.Columns.Total == now.RunLog.Columns.Total
        && old.RunLog.Columns.Demand == now.RunLog.Columns.Demand
        && old.RunLog.Columns.Net == now.RunLog.Columns.Net
        && (old.Demand ?? []).All(s => (now.Demand ?? []).FirstOrDefault(x => x.Code == s.Code) is { } same && SameSource(s, same))
        && old.Supply.All(s => now.Supply.FirstOrDefault(x => x.Code == s.Code) is { } same && SameSource(s, same)
            && now.RunLog.Columns.Supply.GetValueOrDefault(s.Code) == old.RunLog.Columns.Supply.GetValueOrDefault(s.Code));

    private static bool SameSource(AppPlanSource s, AppPlanSource same) =>
        (s.Balance, s.Measure, s.Module, s.Subject, s.Qty, s.Integration) == (same.Balance, same.Measure, same.Module, same.Subject, same.Qty, same.Integration)
        && (s.Date ?? []).SequenceEqual(same.Date ?? [], StringComparer.Ordinal)
        && (s.HeaderStates is not { Count: > 0 } states || states.Intersect(same.HeaderStates ?? [], StringComparer.Ordinal).Any());

    /// <summary>
    /// 新版要依讀者遮住、但舊版已經當一般欄位用的欄位（s4p 設計 D-97）；沒有回 null。客戶可能已經拿它加總、帶值或寫進條件，不逐一查引用，一律擋。
    /// </summary>
    public async Task<I18nText?> NewlyMaskedAsync(App app, AppPackageData next, CancellationToken ct)
    {
        var known = PlanDeclarations.Parse(app.PlansJson).SelectMany(p => PlanCatalog.MaskedSymbols(p.RunLog)).ToHashSet(StringComparer.Ordinal);
        var bound = (await apps.GetBindingsAsync(app.Id, ct)).Fields;
        foreach (var symbol in (next.Plans ?? []).SelectMany(p => PlanCatalog.MaskedSymbols(p.RunLog)).Where(s => !known.Contains(s)))
            if (bound.TryGetValue(symbol, out var id))
                return (await modules.GetByFieldIdAsync(id, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id)?.LabelI18n ?? app.NameI18n;
        return null;
    }

    /// <summary>升版前的宣告；舊版沒有計畫時是 null，所以另外記是不是升版。</summary>
    private string? _previous;
    private bool _upgrading;

    /// <summary>升版套用之前先換成新版的宣告：引用保護要看新版，不然舊版用到、新版不用的欄位停用不了。之後照常呼叫 <see cref="SyncAsync"/>。</summary>
    public void Prepare(App app, AppPackageData package) => (_upgrading, _previous, app.PlansJson) = (true, app.PlansJson, PlanDeclarations.ToJson(package.Plans));

    /// <summary>寫入宣告與模組的計畫鍵、存檔，再試著解析；解析不了的（例：開啟時排除了用到的欄位）回一句說明，計畫不能執行但不擋開啟。</summary>
    public async Task<List<string>> SyncAsync(App app, AppPackageData package, CancellationToken ct)
    {
        var before = _upgrading ? _previous : app.PlansJson;
        app.PlansJson = PlanDeclarations.ToJson(package.Plans);
        // 自己沒有計畫，但可能替別的應用程式的計畫加產出
        if (before is null && app.PlansJson is null) return await CloseChangedAsync(null, ct);
        var keys = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var plan in package.Plans ?? [])
            keys[plan.RunLog.Module] = keys[plan.RunLog.Lines] = PlanDeclarations.KeyOf(app.Key, plan.Code);
        foreach (var member in app.Modules)
            if (await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct) is { } module && module.PlanKey != keys.GetValueOrDefault(member.Code))
            {
                module.PlanKey = keys.GetValueOrDefault(member.Code);
                module.TouchVersion(user.UserId, time.Now);
            }
        await uow.CommitAsync(ct);

        var warnings = new List<string>();
        var lc = locale.Current;
        var all = await apps.ListAsync(ct);
        foreach (var plan in package.Plans ?? [])
            if (await catalog.ResolveAsync(app, plan, all, ct) is { Plan: null } broken)
                warnings.Add($"{plan.Name.Resolve(lc)}: {messages.Get(lc, MessageText.PlanUnavailable, (broken.Broken ?? app.NameI18n).Resolve(lc))}");
        await RenewClosedAsync(app, before, ct);
        warnings.AddRange(await CloseChangedAsync(null, ct));
        return warnings;
    }

    /// <summary>
    /// 排程關著（或從沒設定過）的計畫，範圍改了、或舊版沒有這個計畫（可能更早的版本有過，那時開著的設定頁還在），就換版本號（D-99）：
    /// 升版前開著的設定頁不能直接開啟，要重新讀過。不通知，本來就沒在跑。
    /// </summary>
    private async Task RenewClosedAsync(App app, string? before, CancellationToken ct)
    {
        var old = PlanDeclarations.Parse(before).ToDictionary(d => d.Code, PlanFingerprint.Of, StringComparer.Ordinal);
        var renewed = false;
        foreach (var decl in PlanDeclarations.Parse(app.PlansJson).Where(d => d.Schedule is not null
            && (old.TryGetValue(d.Code, out var print) ? print != PlanFingerprint.Of(d) : _upgrading)))
        {
            var key = PlanDeclarations.KeyOf(app.Key, decl.Code);
            var setting = await plans.GetSettingAsync(key, ct);
            if (setting is { Active: true }) continue;
            if (setting is null) plans.AddSetting(setting = new PlanSetting { PlanKey = key, AppId = app.Id });
            setting.TouchRowVersion();
            renewed = true;
        }
        if (renewed) await uow.CommitAsync(ct);
    }

    /// <summary>
    /// 開著的排程，計畫範圍（含夥伴加的產出，D-118）和開啟當時不同就關掉（保留時間與執行身分）並通知系統管理員；回給結果頁看的說明。
    /// <paramref name="appId"/> 是 null 時看全部應用程式：夥伴開啟或升版也可能改到別人的計畫。
    /// </summary>
    public async Task<List<string>> CloseChangedAsync(long? appId, CancellationToken ct)
    {
        var closed = new List<string>();
        var rows = (await plans.ListSettingsAsync(ct)).Where(s => s.Active && (appId is null || s.AppId == appId)).ToList();
        if (rows.Count == 0) return closed;
        var all = await apps.ListAsync(ct);
        foreach (var row in rows)
        {
            if (all.FirstOrDefault(a => a.Id == row.AppId) is not { } app) continue;
            var decl = PlanDeclarations.Parse(app.PlansJson).FirstOrDefault(d => PlanDeclarations.KeyOf(app.Key, d.Code) == row.PlanKey);
            if (decl?.Schedule is not null && PlanFingerprint.Of(app, decl, all) == row.Fingerprint) continue;
            if (await plans.GetSettingAsync(row.PlanKey, ct) is not { Active: true } setting) continue;
            setting.Active = false;
            setting.ClosedByChange = true;
            setting.TouchRowVersion();
            var name = decl?.Name ?? app.NameI18n;
            await notifier.ChangedAsync(name, ct);
            closed.Add(messages.Get(locale.Current, MessageText.PlanChangedNotice, name.Resolve(locale.Current)));
        }
        if (closed.Count > 0) await uow.CommitAsync(ct);
        return closed;
    }
}
