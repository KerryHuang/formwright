using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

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
            if (next.Plans?.FirstOrDefault(p => p.Code == old.Code)?.RunLog is { } now && now.Module == log.Module && now.Lines == log.Lines && now.Note == log.Note
                && now.Header.Outputs == log.Header.Outputs && now.Columns.Output == log.Columns.Output) continue;
            if (app.Modules.FirstOrDefault(m => m.Code == log.Module) is { } member && await records.AnyByModuleAsync(member.ModuleId, ct)) return old;
        }
        return null;
    }

    private string? _previous;

    /// <summary>升版套用之前先換成新版的宣告：引用保護要看新版，不然舊版用到、新版不用的欄位停用不了。之後照常呼叫 <see cref="SyncAsync"/>。</summary>
    public void Prepare(App app, AppPackageData package) => (_previous, app.PlansJson) = (app.PlansJson, PlanDeclarations.ToJson(package.Plans));

    /// <summary>寫入宣告與模組的計畫鍵、存檔，再試著解析；解析不了的（例：開啟時排除了用到的欄位）回一句說明，計畫不能執行但不擋開啟。</summary>
    public async Task<List<string>> SyncAsync(App app, AppPackageData package, CancellationToken ct)
    {
        var before = _previous ?? app.PlansJson;
        app.PlansJson = PlanDeclarations.ToJson(package.Plans);
        if (before is null && app.PlansJson is null) return [];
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
        warnings.AddRange(await CloseChangedAsync(app, ct));
        return warnings;
    }

    /// <summary>開著的排程，計畫範圍和開啟當時不同就關掉（保留時間與執行身分）並通知系統管理員；回給結果頁看的說明。</summary>
    public async Task<List<string>> CloseChangedAsync(App app, CancellationToken ct)
    {
        var closed = new List<string>();
        var declared = PlanDeclarations.Parse(app.PlansJson).ToDictionary(d => PlanDeclarations.KeyOf(app.Key, d.Code), StringComparer.Ordinal);
        foreach (var row in (await plans.ListSettingsAsync(ct)).Where(s => s.AppId == app.Id && s.Active))
        {
            var decl = declared.GetValueOrDefault(row.PlanKey);
            if (decl?.Schedule is not null && PlanFingerprint.Of(decl) == row.Fingerprint) continue;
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
