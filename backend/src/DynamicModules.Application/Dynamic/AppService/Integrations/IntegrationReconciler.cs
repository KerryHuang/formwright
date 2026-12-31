using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 整合的調和函式（設計 §2.3、§5）：冪等，狀態只由當下條件推導。安裝與恢復以整個整合為單位，在同一個 savepoint 內進行，
/// 任何一步失敗整組回滾並標 Blocked；失敗不往外傳，夥伴或擁有者的開啟不會因為整合有問題而失敗。
/// 呼叫端必須在自己的 SaveChanges 之後才呼叫（回滾會清掉 change tracker）。
/// </summary>
public partial class IntegrationReconciler(
    IAppRepository apps, IModuleRepository modules, IEventRepository events, ICheckRepository checks, ISender sender,
    IUnitOfWork uow, IWorkSavepoints savepoints, ICurrentUser user, IBusinessTime time, RequestLocale requestLocale,
    IMessageCatalog messages, IConversionRepository conversions, ConversionLedger ledger, ITraceTotalRepository traceTotals,
    IServiceProvider services)
{
    /// <summary>
    /// 升級失敗原因：已轉出過單據的整合轉換，新版改了追溯或數量欄位（T48）。格式「conversionInUse:&lt;張數&gt;: 轉換 &lt;代碼&gt;」，
    /// 預覽據此標成和套件轉換同一個原因（<see cref="Upgrade.UpgradeClassifier.ReasonConversionInUse"/>）。
    /// </summary>
    public const string ConversionInUsePrefix = "conversionInUse:";

    /// <summary>這次升級時夥伴不在、新項目留到恢復才建的整合：接著的調和之前，狀態還是運作中而登記少了它們。</summary>
    private readonly HashSet<(long AppId, string Code)> _awaitingPartner = [];

    private IPermissionRepository Permissions => services.GetRequiredService<IPermissionRepository>();

    /// <summary>調和全部整合；<paramref name="only"/> 指定時只調和那一個；<paramref name="retry"/> 為真時缺的項目補建（管理員確認過）。回傳要給使用者看的警告。</summary>
    public virtual async Task<List<string>> ReconcileAsync(CancellationToken ct, (string AppKey, string Code)? only = null, bool retry = false)
    {
        // 整合補的欄位與事件來自套件宣告，只要求繁中（判斷 12）
        using var packageText = Common.PackageTextScope.Begin();
        var warnings = new List<string>();
        var keys = (await apps.ListIntegrationsAsync(ct)).Select(r => (r.AppId, r.Code)).ToList();
        if (keys.Count == 0) return warnings;
        var appList = await apps.ListAsync(ct);
        var appKeys = appList.ToDictionary(a => a.Id, a => a.Key);
        if (only is { } o) keys = keys.Where(k => appKeys[k.AppId] == o.AppKey && k.Code == o.Code).ToList();
        keys = Order(appList, keys);
        // 各整合的重算與自動轉移寫完，才統一檢查一次（複審 R9）；呼叫端已開批次時併入它
        using var batch = BeginRecomputeBatch();
        foreach (var (appId, code) in keys)
        {
            if (await ReconcileOneAsync(appId, code, retry, warnings, ct) is { } warning) warnings.Add(warning);
        }
        await batch.CompleteAsync(ct);
        return warnings;
    }

    /// <summary>
    /// 調和順序（全部調和與升級共用）：只新增欄位的整合先做（s2g4 D-49）——別的整合可能讀寫夥伴整合新增的欄位（IntegrationWorld），同一輪內要先建好；
    /// 引用別的整合新增的欄位時排在它後面，不靠代號字母順序（#518）；其餘照傳入順序。
    /// </summary>
    public static List<(long AppId, string Code)> Order(IReadOnlyList<App> appList, IReadOnlyList<(long AppId, string Code)> keys)
    {
        var byId = appList.ToDictionary(a => a.Id);
        return Order(keys, k => new IntegrationOrder.Node(byId[k.AppId].Key, IntegrationRegistry.Declaration(byId[k.AppId], k.Code)));
    }

    /// <summary>同一套順序，宣告由呼叫端給（升級套用整合項目時要看新版宣告，還沒寫進應用程式）。</summary>
    public static List<T> Order<T>(IEnumerable<T> items, Func<T, IntegrationOrder.Node> nodeOf)
    {
        var sorted = items.Select(i => (Item: i, Node: nodeOf(i))).OrderBy(x => FieldsOnly(x.Node.Decl) ? 0 : 1).ToList();
        return IntegrationOrder.Sort(sorted.Select(x => x.Node).ToList()).Select(i => sorted[i].Item).ToList();
    }

    private static bool FieldsOnly(AppIntegrationDecl? d) =>
        d is not null && d.Fields.Count > 0 && d.Events.Count == 0 && d.Checks.Count == 0
        && (d.Conversions?.Count ?? 0) == 0 && (d.TraceTotals?.Count ?? 0) == 0;

    private async Task<string?> ReconcileOneAsync(long appId, string code, bool retry, List<string> warnings, CancellationToken ct)
    {
        var row = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == appId && r.Code == code);
        var appList = await apps.ListAsync(ct);
        var owner = appList.First(a => a.Id == appId);
        // 宣告或登記讀不出來（#578）：標受阻、寫原因，登記原封不動（不猜、不重建），由入口守衛擋下會觸發它的寫入
        // 剛升級、夥伴不在而還沒補建新項目的，登記少了它們是正常的，只看兩份各自完不完整
        var read = _awaitingPartner.Contains((appId, code)) ? new(IntegrationRegistry.Declaration(owner, code), IntegrationRegistry.Items(row)) : IntegrationRegistry.Read(owner, row);
        if (read.Items is { } listed && await IntegrationIdentity.FieldsMisplacedAsync(owner, listed, modules, ct)) read = read with { Items = null };
        if (read is not { Decl: { } decl, Items: { } items })
        {
            var reason = MessageText.Get(null, read.Damage!);
            var told = row.Status == IntegrationStatus.Blocked && row.Reason == reason && !retry;
            row.Status = IntegrationStatus.Blocked;
            row.Reason = reason;
            await uow.CommitAsync(ct);
            return told ? null : messages.Get(requestLocale.Current, MessageText.IntegrationUnreadable, owner.NameI18n, code);
        }
        var previous = row.Status;
        // 夥伴是範本（範本套件設計 §7.5）：在 Derive 之前分流，一律等待、不論 onPartnerClosed；已安裝的照暫停的做法停用。停用的整合照舊 Disabled
        if (row.Enabled && TemplatePartner(decl, appList) is { } template)
        {
            if (row.Installed) await SuspendAsync(row, items, decl, retry, ct);
            return await SetStatusAsync(row, IntegrationStatus.Waiting, TemplatePartnerReason(messages, template, requestLocale.SystemDefault), previous, decl, ct);
        }
        var partners = await PartnersAsync(decl, appList, ct);
        var target = IntegrationState.Derive(row.Enabled, row.Installed, owner.Status == AppStatus.Open, partners.Present, decl.OnPartnerClosed == "block");

        // 上一次已判定被阻擋（含客戶單獨停用某項）：調和不自動啟用項目、不解除阻擋，只有 retry（管理員）能修復；停用整合照常
        if (previous == IntegrationStatus.Blocked && row.Installed && !retry && target != IntegrationTarget.Disabled)
        {
            await SetActiveAsync(items, decl, false, ct);
            return null;
        }

        switch (target)
        {
            case IntegrationTarget.Disabled:
                if (row.Installed) await SuspendAsync(row, items, decl, retry, ct);
                return await SetStatusAsync(row, IntegrationStatus.Disabled, null, previous, decl, ct);
            case IntegrationTarget.Waiting:
                return await SetStatusAsync(row, IntegrationStatus.Waiting, partners.Missing is null ? null : $"waiting: 等待 {partners.Missing}", previous, decl, ct);
            case IntegrationTarget.Suspended:
                await SuspendAsync(row, items, decl, retry, ct);
                return await SetStatusAsync(row, IntegrationStatus.Suspended,
                    owner.Status == AppStatus.Open ? $"suspended: 夥伴 {partners.Missing} 不在" : "suspended: 擁有者已關閉", previous, decl, ct);
            case IntegrationTarget.Held:
                // 上次沒接完的先接（#574）：下面會重新啟用項目，不能讓它們帶著舊的接線恢復
                if (items.Rewire is { } pending)
                {
                    if (await InSavepointAsync(appId, decl, kept => RewireWhileHeldAsync(owner, row, decl, pending, appList, kept, ct), warnings, ct) is { } stuck) return stuck;
                    row = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == appId && r.Code == code);
                    items = IntegrationRegistry.Items(row) ?? items;   // 剛由 NoteRewireAsync 寫回，讀得出來
                }
                if (await ActivateHeldAsync(row, items, decl, ct) is { } blocked) return blocked;
                if (previous is not (IntegrationStatus.Held or IntegrationStatus.Active)) warnings.AddRange(await StaleReadersAsync(owner, row, decl, appList, ct));
                return await SetStatusAsync(row, IntegrationStatus.Held, $"held: 夥伴 {partners.Missing} 不在，來源寫入會被擋", previous, decl, ct);
            default:
                return await EnsureInSavepointAsync(owner, row, decl, items, appList, allowCreate: target == IntegrationTarget.Install || retry, warnings, ct);
        }
    }

    /// <summary>
    /// Held：重新啟用項目；有事件會把狀態推進需簽核轉移（裁決 18、25）→ 整合標 Blocked 並寫原因、全部項目停用，回警告；全部可啟用回 null。
    /// </summary>
    public async Task<string?> ActivateHeldAsync(AppIntegration row, IntegrationItems items, AppIntegrationDecl decl, CancellationToken ct)
    {
        items = await HoldConversionsAsync(row, items, ct);
        if (await SetActiveAsync(items, decl, true, ct, includeConversions: false) is not { Count: > 0 } pushing) return null;
        row.Status = IntegrationStatus.Blocked;
        row.Reason = Why(MessageText.IntegrationEventNeedsApproval, string.Join("、", pushing));
        await uow.CommitAsync(ct);
        await SetActiveAsync(items, decl, false, ct);   // 和 EnsureInSavepointAsync 的 Blocked 路徑一致：全部項目停用
        return $"整合「{decl.Name.Resolve(requestLocale.Current)}」無法啟用：{row.Reason}，已維持停用";
    }

    private async Task<string?> SetStatusAsync(AppIntegration row, string status, string? reason, string previous, AppIntegrationDecl decl, CancellationToken ct)
    {
        row.Status = status;
        row.Reason = reason;
        await uow.CommitAsync(ct);
        return status == IntegrationStatus.Suspended && previous is IntegrationStatus.Active or IntegrationStatus.Held
            ? $"整合「{decl.Name.Resolve(requestLocale.Current)}」已暫停，暫停期間的來源記錄不會補入"
            : null;
    }

    /// <summary>整合宣告的夥伴（<c>with[]</c>）裡第一個是範本的應用程式 id；沒有回 null。範本不能當夥伴（V5、V6），這是直接寫資料庫造出來時的防線。</summary>
    internal static string? TemplatePartner(AppIntegrationDecl decl, IReadOnlyList<App> appList) =>
        decl.With.FirstOrDefault(w => appList.Any(a => a.Key == w.Id && a.Kind == AppKind.Template))?.Id;

    /// <summary>「夥伴是範本」的原因字串（沿用 row.Reason 的「代碼: 說明」格式）；存進資料用系統預設語系，回應時依請求語系重組。</summary>
    internal static string TemplatePartnerReason(IMessageCatalog messages, string partner, LocaleContext locale) =>
        $"waiting: {messages.Get(locale, MessageText.IntegrationPartnerIsTemplate, partner)}";

    /// <summary>
    /// 整合此刻由條件推導的目標（設計 §5.1，不看 row.Status 這個上一次調和的結果）；入口守衛與整合轉換閘門共用同一份（pb1 TD-02）。
    /// Missing 是不在的夥伴（給訊息用）。
    /// </summary>
    public async Task<(IntegrationTarget Target, string? Missing)> CurrentTargetAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        var partners = await PartnersAsync(decl, appList, ct);
        return (IntegrationState.Derive(row.Enabled, row.Installed, owner.Status == AppStatus.Open, partners.Present, decl.OnPartnerClosed == "block"),
            partners.Missing);
    }

    /// <summary>
    /// 整合此刻在運作（推導為 Run、上一次調和沒有判定 Blocked、夥伴不是範本）：整合轉換只有這時才存在（pb1 TD-02）。
    /// 找不到擁有者、宣告或登記讀不出來一律當沒在運作（fail closed）。
    /// </summary>
    public async Task<bool> IsRunningAsync(AppIntegration row, List<App> appList, CancellationToken ct)
    {
        var owner = appList.FirstOrDefault(a => a.Id == row.AppId);
        if (owner is null || IntegrationRegistry.Read(owner, row) is not { Decl: { } decl, Items: not null }) return false;
        if (row.Status == IntegrationStatus.Blocked || TemplatePartner(decl, appList) is not null) return false;
        return (await CurrentTargetAsync(owner, row, decl, appList, ct)).Target == IntegrationTarget.Run;
    }

    /// <summary>夥伴都在：應用程式 Open，且用到的模組都是 Active。Missing 列出不在的。</summary>
    internal async Task<(bool Present, string? Missing)> PartnersAsync(AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        var missing = new List<string>();
        foreach (var w in decl.With)
        {
            var app = appList.FirstOrDefault(a => a.Key == w.Id);
            if (app is null || app.Status != AppStatus.Open) { missing.Add(w.Id); continue; }
            foreach (var code in w.Modules)
            {
                var member = app.Modules.FirstOrDefault(m => m.Code == code);
                var module = member is null ? null : await modules.GetByIdAsync(member.ModuleId, includeChildren: false, ct);
                if (!module.IsWritable()) missing.Add($"{w.Id}/{code}");
            }
        }
        return (missing.Count == 0, missing.Count == 0 ? null : string.Join("、", missing));
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value);

    /// <summary>
    /// 整合原因一律由訊息表的繁中範本產生（存進資料的是繁中）：預覽用同一份範本反推回鍵（<see cref="Upgrade.UpgradeDetailText"/>），
    /// 兩邊不會各改各的（#100）。參數只能是代號。
    /// </summary>
    private static string Why(string key, string code) => MessageText.Get(null, key, code);

    internal static string Describe(ServiceResult r) =>
        r.Errors.Count > 0 ? string.Join("；", r.Errors.SelectMany(e => e.Value)) : r.Message ?? "失敗";
}
