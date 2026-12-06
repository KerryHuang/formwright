using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.ConversionService;
using DynamicModules.Application.Dynamic.ConversionService.Commands.SaveConversion;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.WorkflowService.Auto;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 整合的調和函式（設計 §2.3、§5）：冪等，狀態只由當下條件推導。安裝與恢復以整個整合為單位，在同一個 savepoint 內進行，
/// 任何一步失敗整組回滾並標 Blocked；失敗不往外傳，夥伴或擁有者的開啟不會因為整合有問題而失敗。
/// 呼叫端必須在自己的 SaveChanges 之後才呼叫（回滾會清掉 change tracker）。
/// </summary>
public class IntegrationReconciler(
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
        // 只新增欄位的整合先調和（s2g4 D-49）：別的整合可能讀寫夥伴整合新增的欄位（IntegrationWorld），同一輪內要先建好；其餘照原順序
        keys = keys.OrderBy(k => FieldsOnly(appList.FirstOrDefault(a => a.Id == k.AppId), k.Code) ? 0 : 1).ToList();
        // 各整合的重算與自動轉移寫完，才統一檢查一次（複審 R9）；呼叫端已開批次時併入它
        using var batch = BeginRecomputeBatch();
        foreach (var (appId, code) in keys)
        {
            if (only is { } o && (appKeys[appId] != o.AppKey || code != o.Code)) continue;
            if (await ReconcileOneAsync(appId, code, retry, ct) is { } warning) warnings.Add(warning);
        }
        await batch.CompleteAsync(ct);
        return warnings;
    }

    private static bool FieldsOnly(App? app, string code) =>
        app is not null && IntegrationDeclarations.Find(app, code) is { } d && d.Fields.Count > 0 && d.Events.Count == 0 && d.Checks.Count == 0
        && (d.Conversions?.Count ?? 0) == 0 && (d.TraceTotals?.Count ?? 0) == 0;

    private async Task<string?> ReconcileOneAsync(long appId, string code, bool retry, CancellationToken ct)
    {
        var row = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == appId && r.Code == code);
        var appList = await apps.ListAsync(ct);
        var owner = appList.First(a => a.Id == appId);
        var decl = IntegrationDeclarations.Find(owner, code);
        if (decl is null)
        {
            row.Status = IntegrationStatus.Blocked;
            row.Reason = "unbound: 找不到整合宣告";
            await uow.CommitAsync(ct);
            return null;
        }
        var previous = row.Status;
        var items = IntegrationItems.Parse(row.ItemsJson);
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
                if (await ActivateHeldAsync(row, items, decl, ct) is { } blocked) return blocked;
                return await SetStatusAsync(row, IntegrationStatus.Held, $"held: 夥伴 {partners.Missing} 不在，來源寫入會被擋", previous, decl, ct);
            default:
                return await EnsureInSavepointAsync(owner, row, decl, items, appList, allowCreate: target == IntegrationTarget.Install || retry, ct);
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
    /// 找不到擁有者或宣告一律當沒在運作（fail closed）。
    /// </summary>
    public async Task<bool> IsRunningAsync(AppIntegration row, List<App> appList, CancellationToken ct)
    {
        var owner = appList.FirstOrDefault(a => a.Id == row.AppId);
        if (owner is null || IntegrationDeclarations.Find(owner, row.Code) is not { } decl) return false;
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

    /// <summary>
    /// 整合自己停用全部項目，先把當下啟用的記進 suspendedActive（與先前記的合併：已停用的重複調和不會洗掉紀錄）。
    /// retry（管理員修復）時改記宣告為啟用的全部項目：被 Blocked 停用的項目此刻都是停用的，照當下狀態記會是空的，夥伴重開後又判回 Blocked。
    /// 例外是啟用開關屬於客戶的事件（D-45，審查 R10）：只有已在暫停紀錄裡、或此刻啟用的才記，客戶關掉的不會因重試被恢復時打開。
    /// </summary>
    private async Task SuspendAsync(AppIntegration row, IntegrationItems items, AppIntegrationDecl decl, bool retry, CancellationToken ct)
    {
        List<string> activeEvents, activeChecks, activeConversions;
        if (retry)
        {
            activeEvents = [];
            foreach (var k in items.Events.Where(k => decl.Events.FirstOrDefault(x => x.Code == k)?.Active ?? false))
                if (!ActiveIsPolicy(decl, k) || items.SuspendedActive?.Events.Contains(k) == true || await events.GetByKeyAsync(k, ct) is { Active: true })
                    activeEvents.Add(k);
            activeChecks = items.Checks.Where(k => decl.Checks.FirstOrDefault(x => x.Code == k)?.Active ?? false).ToList();
            activeConversions = (await NotForeignConversionsAsync(items, ct)).Where(k => DeclaredActive(decl, k)).ToList();
        }
        else
        {
            activeEvents = new List<string>(items.SuspendedActive?.Events ?? []);
            foreach (var key in items.Events)
                if (!activeEvents.Contains(key) && await events.GetByKeyAsync(key, ct) is { Active: true }) activeEvents.Add(key);
            activeChecks = new List<string>(items.SuspendedActive?.Checks ?? []);
            foreach (var key in items.Checks)
                if (!activeChecks.Contains(key) && await checks.GetByKeyAsync(key, ct) is { Active: true }) activeChecks.Add(key);
            activeConversions = new List<string>(items.SuspendedActive?.Conversions ?? []);
            foreach (var key in items.Conversions)
                if (!activeConversions.Contains(key) && await OwnedConversionAsync(items, key, ct) is { Active: true }) activeConversions.Add(key);
        }
        row.ItemsJson = (items with { SuspendedActive = new IntegrationSuspendedItems(activeEvents, activeChecks, activeConversions) }).ToJson();
        await SetActiveAsync(items, decl, false, ct);
    }

    /// <summary>
    /// 直接切旗標：停用永遠要做得到（來源模組可能已經 Closed）；on 時只恢復宣告為啟用的項目。
    /// 重新啟用事件時補做簽核的定義時交叉檢查（簽核設計 §5.3）：會推動需簽核轉移的事件維持停用，回傳它們的代碼。
    /// </summary>
    public async Task<List<string>> SetActiveAsync(IntegrationItems items, AppIntegrationDecl decl, bool on, CancellationToken ct, bool includeConversions = true)
    {
        var pushing = new List<string>();
        foreach (var key in items.Events)
            if (await events.GetByKeyAsync(key, ct) is { } e)
            {
                var want = on && (decl.Events.FirstOrDefault(x => x.Code == key)?.Active ?? false)
                           // 啟用開關屬於客戶（s2g4 D-45）：打開時只還原整合自己停用的（suspendedActive），客戶停用的維持停用
                           && (!ActiveIsPolicy(decl, key) || items.SuspendedActive is null || items.SuspendedActive.Events.Contains(key));
                if (e.Active == want) continue;
                if (want && await ApprovalService.ApprovalEventCrossCheck.PushesAsync(e, modules, ct))
                {
                    pushing.Add(key);
                    continue;
                }
                e.Active = want;
                e.StampModified(user.UserId, time.Now);
            }
        foreach (var key in items.Checks)
            if (await checks.GetByKeyAsync(key, ct) is { } c)
            {
                var want = on && (decl.Checks.FirstOrDefault(x => x.Code == key)?.Active ?? false);
                if (c.Active == want) continue;
                c.Active = want;
                c.StampModified(user.UserId, time.Now);
            }
        // 轉換（pb1 D-14）：停用全部；打開時只還原整合自己停用的（suspendedActive），客戶自己停用的不打開。Held 打開時不碰轉換（includeConversions: false）
        foreach (var key in on && !includeConversions ? [] : items.Conversions)
            if (await OwnedConversionAsync(items, key, ct) is { } c
                && (on ? !c.Active && DeclaredActive(decl, key) && items.SuspendedActive?.Conversions.Contains(key) == true : c.Active))
            {
                c.Active = on;
                c.StampModified(user.UserId, time.Now);
            }
        await uow.CommitAsync(ct);
        return pushing;
    }

    /// <summary>
    /// Held（D-14、計畫 Step 3）：事件與檢查照常，轉換停用——當下啟用的併進 suspendedActive 再關掉（重複調和不洗掉紀錄），
    /// 回 Active 時 EnsureAsync 照同一份紀錄打開；客戶自己停用的不在紀錄裡，維持停用。
    /// </summary>
    private async Task<IntegrationItems> HoldConversionsAsync(AppIntegration row, IntegrationItems items, CancellationToken ct)
    {
        var active = new List<string>(items.SuspendedActive?.Conversions ?? []);
        foreach (var key in items.Conversions)
            if (await OwnedConversionAsync(items, key, ct) is { Active: true } c)
            {
                if (!active.Contains(key)) active.Add(key);
                c.Active = false;
                c.StampModified(user.UserId, time.Now);
            }
        if (active.Count == 0 && items.SuspendedActive is null) return items;
        var held = items with
        {
            SuspendedActive = new IntegrationSuspendedItems(
                new List<string>(items.SuspendedActive?.Events ?? []), new List<string>(items.SuspendedActive?.Checks ?? []), active)
        };
        row.ItemsJson = held.ToJson();
        await uow.CommitAsync(ct);
        return held;
    }

    /// <summary>登記裡記了這個代號的轉換 id，而目前同代號的是另一個實體（#179）。</summary>
    internal static bool NotOwned(IntegrationItems items, string code, Conversion existing) =>
        items.ConversionIds.TryGetValue(code, out var known) && known != existing.Id;

    /// <summary>整合要啟停的轉換：同代號但不屬於整合（<see cref="NotOwned"/>）回 null，開關不動（#194）。</summary>
    private async Task<Conversion?> OwnedConversionAsync(IntegrationItems items, string code, CancellationToken ct) =>
        await conversions.GetByKeyAsync(code, ct) is { } c && !NotOwned(items, code, c) ? c : null;

    /// <summary>
    /// 登記的轉換代碼裡排除「存在但不屬於整合」的（不在的照列）：retry 的暫停紀錄與升級預覽的停用清單用（#194）。
    /// </summary>
    public async Task<List<string>> NotForeignConversionsAsync(IntegrationItems items, CancellationToken ct)
    {
        var codes = new List<string>();
        foreach (var code in items.Conversions)
            if (await conversions.GetByKeyAsync(code, ct) is not { } c || !NotOwned(items, code, c)) codes.Add(code);
        return codes;
    }

    private static bool DeclaredActive(AppIntegrationDecl decl, string conversionKey) =>
        (decl.Conversions ?? []).FirstOrDefault(x => x.Code == conversionKey)?.Active ?? false;

    private async Task<string?> EnsureInSavepointAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, IntegrationItems items, List<App> appList, bool allowCreate, CancellationToken ct)
    {
        await uow.CommitAsync(ct);
        var ownerId = owner.Id;
        var savepoint = await savepoints.CreateAsync(ct);
        string? failure;
        try
        {
            failure = await EnsureAsync(owner, row, decl, items, appList, allowCreate, ct);
        }
        // 自動轉移失敗（s2e §4.9，複審 R2）不攔：穿過調和、讓最外層整筆 409 回滾，不降成這個整合的 Blocked
        catch (Exception ex) when (ex is not OperationCanceledException and not WorkflowService.Auto.AutoTransitionFailedException)
        {
            failure = $"error: {ex.Message}";
        }
        if (failure is null)
        {
            await savepoint.ReleaseAsync(ct);
            return null;
        }

        await savepoint.RollbackAsync(ct);
        var fresh = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == ownerId && r.Code == decl.Code);
        fresh.Status = IntegrationStatus.Blocked;
        fresh.Reason = failure;
        await uow.CommitAsync(ct);
        await SetActiveAsync(IntegrationItems.Parse(fresh.ItemsJson), decl, false, ct);
        return $"整合「{decl.Name.Resolve(requestLocale.Current)}」無法啟用：{failure}";
    }

    /// <summary>回 null 代表成功（已寫入 ItemsJson、Installed、Status），否則是失敗原因（呼叫端負責回滾）。</summary>
    private async Task<string?> EnsureAsync(
        App owner, AppIntegration row, AppIntegrationDecl decl, IntegrationItems old, List<App> appList, bool allowCreate, CancellationToken ct)
    {
        var (world, problem) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, ct);
        if (world is null) return $"unbound: {problem}";

        var created = IntegrationItems.Empty;

        // ---- 欄位 ----
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            var config = ConfigOf(f, world);
            if (config is null) return $"unbound: 欄位 {name} 的夥伴模組 {ConfigString(f, "app")}/{ConfigString(f, "key")} 解析不到";
            var existing = old.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code);
            if (existing is not null && world.Fields.TryGetValue(existing.FieldId, out var field))
            {
                if (field.Status != FieldStatus.Active) return Why(MessageText.IntegrationFieldDisabled, name);
                if (FieldConflicts(field, f, config))
                    return Why(MessageText.IntegrationFieldChanged, name);
                created.Fields.Add(existing);
                world.FieldIds[name] = existing.FieldId;
                world.FieldTypes[name] = f.Type;
                continue;
            }
            if (!allowCreate) return Why(MessageText.IntegrationFieldMissingRetry, name);
            if (!world.OwnerBlocks.TryGetValue($"{f.Module}.{f.Block}", out var blockId)) return $"unbound: 區塊 {f.Module}.{f.Block} 解析不到";
            var added = await sender.Send(new AddFieldRequest(world.ModuleKeys[f.Module], blockId, f.Type, f.Label, config), ct);
            if (!added.IsSuccess) return $"欄位 {name}：{Describe(added)}";
            var id = ((FieldResponse)added.Data!).Id;
            created.Fields.Add(new IntegrationFieldItem(f.Module, f.Code, id));
            world.FieldIds[name] = id;
            world.FieldTypes[name] = f.Type;
        }

        // ---- 事件（沖銷別人的排在後面）----
        foreach (var e in AppFlowInstaller.InDependencyOrder(decl.Events))
        {
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(e, world.Lookups(used));
            if (input is null) return $"unbound: 事件 {e.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 事件 {e.Code} 用到已停用或不存在的 {inactive}";
            var (fitted, unfit) = await FitFromStatesAsync(input, e.Code, ct);
            if (fitted is null) return unfit;
            NoteSkipped(created, e.Code, input, fitted);
            input = fitted;
            // 自動轉移驗證第 4 條（跨積木包，s2e §4.9）：事件以自動轉移的任一方向為觸發 → Blocked
            if (input.Definition.Trigger is { On: "transition" } tr
                && (await modules.GetByKeyAsync(input.SourceModuleKey, true, ct))?.Workflow is { } triggerFlow
                && triggerFlow.AutoTransitions.Any(a => AutoTransitionRules.TriggeredBy(a.From, a.To, tr.FromStates, tr.ToState)))
                return AutoConflict(e.Code, input.SourceModuleKey);
            var existing = await events.GetByKeyAsync(e.Code, ct);
            if (existing is null)
            {
                if (old.Events.Contains(e.Code) && !allowCreate) return Why(MessageText.IntegrationEventMissingRetry, e.Code);
                var made = await sender.Send(new CreateEventRequest(input), ct);
                if (!made.IsSuccess) return $"事件 {e.Code}：{Describe(made)}";
            }
            else
            {
                if (!old.Events.Contains(e.Code)) return Why(MessageText.IntegrationEventCodeTaken, e.Code);
                if (!world.ModuleIds.TryGetValue(e.Source, out var sourceId) || EventConflicts(existing, input, sourceId, old))
                    return Why(MessageText.IntegrationEventChanged, e.Code);
                // 夥伴補回當初略過的來源狀態（D-52，審查 R9）：帶回事件，啟用開關照舊
                if (Serialize(existing.Definition.Trigger.FromStates) != Serialize(input.Definition.Trigger.FromStates))
                {
                    var widened = await sender.Send(new UpdateEventRequest(e.Code, KeepPolicies(input, existing) with { Active = existing.Active }, FromPackage: true), ct);
                    if (!widened.IsSuccess) return $"事件 {e.Code}：{Describe(widened)}";
                }
                if (!existing.Active && input.Active)
                {
                    var restoring = old.SuspendedActive?.Events.Contains(e.Code) == true;
                    // 啟用開關屬於客戶（activeIsPolicy，s2g4 D-45）：客戶停用的不判受阻、不打開；整合自己停用的照常還原
                    if (e.ActiveIsPolicy == true && !restoring) { created.Events.Add(e.Code); continue; }
                    // 只還原整合自己停用的；客戶停用的（不在 suspendedActive）要管理員 retry
                    if (!allowCreate && !restoring) return Why(MessageText.IntegrationEventDisabled, e.Code);
                    var enabled = await sender.Send(new UpdateEventRequest(e.Code, KeepPolicies(input, existing), FromPackage: true), ct);
                    if (!enabled.IsSuccess) return $"事件 {e.Code}：{Describe(enabled)}";
                }
            }
            created.Events.Add(e.Code);
        }

        // ---- 檢查 ----
        foreach (var c in decl.Checks)
        {
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(c, world.Lookups(used));
            if (input is null) return $"unbound: 檢查 {c.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 檢查 {c.Code} 用到已停用或不存在的 {inactive}";
            var existing = await checks.GetByKeyAsync(c.Code, ct);
            if (existing is null)
            {
                if (old.Checks.Contains(c.Code) && !allowCreate) return Why(MessageText.IntegrationCheckMissingRetry, c.Code);
                var made = await sender.Send(new CreateCheckRequest(input), ct);
                if (!made.IsSuccess) return $"檢查 {c.Code}：{Describe(made)}";
            }
            else
            {
                if (!old.Checks.Contains(c.Code)) return Why(MessageText.IntegrationCheckCodeTaken, c.Code);
                if (CheckConflicts(existing, input)) return Why(MessageText.IntegrationCheckChanged, c.Code);
                if (!existing.Active && input.Active)
                {
                    if (!allowCreate && old.SuspendedActive?.Checks.Contains(c.Code) != true) return Why(MessageText.IntegrationCheckDisabled, c.Code);
                    var enabled = await sender.Send(new UpdateCheckRequest(c.Code, KeepPolicies(input, existing)), ct);
                    if (!enabled.IsSuccess) return $"檢查 {c.Code}：{Describe(enabled)}";
                }
            }
            created.Checks.Add(c.Code);
        }

        // ---- 轉換（pb1 D-14）：來源是夥伴、目標是擁有者，符號照套件轉換的同一套解析 ----
        foreach (var c in decl.Conversions ?? [])
        {
            // fulfills（s2e §4.5 D-F2）：夥伴欄位不存在或沒宣告 traceTotal → Blocked
            if (c.Lines?.Fulfills is { } fulfills
                && !(world.IdMap().FieldIds.TryGetValue(fulfills, out var fulfillsId) && world.Fields.TryGetValue(fulfillsId, out var fulfillsField)
                     && fulfillsField.Config.TraceTotal is not null))
                return Why(MessageText.IntegrationFulfillsInvalid, fulfills);
            var input = AppFlowInstaller.ConversionInputOf(c, world.IdMap(), out var missing);
            if (input is null) return $"unbound: 轉換 {c.Code} 用到解析不到的 {string.Join("、", missing)}";
            var existing = await conversions.GetByKeyAsync(c.Code, ct);
            if (existing is null)
            {
                if (old.Conversions.Contains(c.Code) && !allowCreate) return Why(MessageText.IntegrationConversionMissingRetry, c.Code);
                var made = await sender.Send(new CreateConversionRequest(input), ct);
                if (!made.IsSuccess) return $"轉換 {c.Code}：{Describe(made)}";
                created.ConversionIds[c.Code] = ((ConversionResponse)made.Data!).Id;
            }
            else
            {
                // 登記過別的 id：整合的轉換被刪後，同代號的是客戶重建的，不認領（#179；舊登記沒有 id 照代號認）
                if (!old.Conversions.Contains(c.Code) || NotOwned(old, c.Code, existing)) return Why(MessageText.IntegrationConversionCodeTaken, c.Code);
                if (await ConversionConflictsAsync(existing, input, ct)) return Why(MessageText.IntegrationConversionChanged, c.Code);
                // 只還原整合自己停用的（suspendedActive）與管理員 retry；客戶自己停用的維持停用、不判 Blocked：
                // 轉換停用只少一個按鈕，不會讓兩邊資料對不上（和事件不同）
                if (!existing.Active && input.Active && (allowCreate || old.SuspendedActive?.Conversions.Contains(c.Code) == true))
                {
                    // 名稱保留現值：客戶改過的名稱不算定義衝突，恢復時不蓋回宣告值（同升級段保留開關，審查 T6 建議 6）；
                    // 允許超轉比例同樣是客戶的（超轉容許設計 D-08）
                    var enabled = await sender.Send(
                        new UpdateConversionRequest(c.Code, KeepsTolerance(ClearsSet(input), existing) with { Name = existing.NameI18n }), ct);
                    if (!enabled.IsSuccess) return $"轉換 {c.Code}：{Describe(enabled)}";
                }
                created.ConversionIds[c.Code] = existing.Id;
            }
            created.Conversions.Add(c.Code);
        }

        // ---- 履約來源（s2e §4.4）：夥伴欄位要宣告 traceTotal 並在 accepts 同意本整合；來源列與宣告同步，增刪時同一交易整批重算 ----
        var desired = new List<TraceTotalSource>();
        foreach (var t in decl.TraceTotals ?? [])
        {
            if (await TraceSourceOfAsync(owner, decl, t, world, ct) is not { } source)
                return $"unbound: 履約來源 {t.Target} 用到解析不到的欄位或模組";
            if (world.Fields.GetValueOrDefault(source.TargetFieldId)?.Config.TraceTotal is not { } total
                || !total.Accepts.Any(a => a.App == owner.Key && a.Integration == decl.Code))
                return Why(MessageText.IntegrationTraceTotalNotAccepted, t.Target);
            // 自動轉移驗證第 3 條（跨積木包）：履約來源的狀態判斷模組不能有自動轉移（否則來源狀態會被系統依數量切換，形成迴圈）
            if ((await modules.GetByIdAsync(source.StateModuleId, true, ct)) is { Workflow: { } stateFlow } stateModule && stateFlow.AutoTransitions.Any())
                return AutoConflict(t.Target, stateModule.Key);
            desired.Add(source);
            created.TraceTotals.Add(t.Target);
        }
        await SyncTraceSourcesAsync(owner.Id, decl.Code, desired, ct);

        var fresh = (await apps.ListIntegrationsAsync(ct)).First(r => r.AppId == owner.Id && r.Code == decl.Code);
        fresh.ItemsJson = created.ToJson();
        fresh.Installed = true;
        fresh.Status = IntegrationStatus.Active;
        fresh.Reason = null;
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>
    /// 一條 traceTotals 宣告解析成來源列：target 是夥伴欄位、module 與 trace、sum 是擁有者（含本整合新增的欄位）；
    /// module 是明細時狀態看它的表頭。任一符號解析不到、或 sum 是履約欄位回 null（整合 unbound）。
    /// </summary>
    private async Task<TraceTotalSource?> TraceSourceOfAsync(App owner, AppIntegrationDecl decl, AppTraceTotal t, IntegrationWorld world, CancellationToken ct)
    {
        if (!world.FieldIds.TryGetValue(t.Target, out var targetId) || !world.Fields.TryGetValue(targetId, out var target)
            || target.Status != FieldStatus.Active
            || !world.OwnerModules.TryGetValue(t.Module, out var source)
            || !world.FieldIds.TryGetValue(t.Trace, out var traceId) || !world.FieldIds.TryGetValue(t.Sum, out var sumId)
            || world.Fields.TryGetValue(sumId, out var sum) && sum.Config.TraceTotal is not null)   // 履約欄位不能當合計（§4.4「其他」）
            return null;
        var stateModule = source;
        var stateCode = t.Module;
        if (Domain.Modules.ModuleRelations.ParentKeyOf(source) is { } parentKey)
        {
            var parent = world.OwnerModules.FirstOrDefault(kv => kv.Value.Key == parentKey);
            if (parent.Value is null) return null;
            (stateCode, stateModule) = (parent.Key, parent.Value);
        }
        var states = new List<long>();
        foreach (var code in t.States ?? [])
        {
            if (!world.OptionIds.TryGetValue($"{stateCode}.{code}", out var optionId)) return null;
            states.Add(optionId);
        }
        TraceTotalWhere? where = null;
        if (t.Where is not null && (where = await WhereOfAsync(t.Where, target, world, ct)) is null) return null;
        return new TraceTotalSource
        {
            TargetFieldId = targetId, TargetModuleId = target.ModuleId, AppId = owner.Id, IntegrationCode = decl.Code,
            SourceModuleId = source.Id, TraceFieldId = traceId, SumFieldId = sumId,
            StatesMode = t.States is null ? TraceTotalSource.NonCancelled : TraceTotalSource.Explicit, States = states, StateModuleId = stateModule.Id,
            Where = where
        };
    }

    /// <summary>
    /// 適用條件解析（s2e §4.12）：via 是目標欄位所在模組的模組參照、條件欄位是 via 目標模組（沒有 via 時是目標模組）的下拉、
    /// in 都是它的選項。任一不成立回 null（整合 unbound）。
    /// </summary>
    private async Task<TraceTotalWhere?> WhereOfAsync(AppConversionWhere w, Field target, IntegrationWorld world, CancellationToken ct)
    {
        var dot = w.Field.LastIndexOf('.');
        if (dot <= 0 || !world.FieldIds.TryGetValue(w.Field, out var fieldId)) return null;
        // 主檔符號只有 Id（IntegrationWorld 不載入主檔模組），從模組讀欄位定義
        var field = world.Fields.GetValueOrDefault(fieldId)
            ?? (await modules.GetByFieldIdAsync(fieldId, ct))?.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == fieldId);
        if (field is null || field.Status != FieldStatus.Active || field.Type != FieldType.Enum) return null;
        var prefix = w.Field[..dot];
        long? viaId = null;
        if (w.Via is not null)
        {
            if (!world.FieldIds.TryGetValue(w.Via, out var v) || !world.Fields.TryGetValue(v, out var via) || via.ModuleId != target.ModuleId
                || via.Status != FieldStatus.Active || via.Type != FieldType.Reference || via.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } rt
                || !world.ModuleKeys.TryGetValue(prefix, out var holderKey) || rt.Key != holderKey) return null;
            viaId = v;
        }
        else if (field.ModuleId != target.ModuleId) return null;
        var options = new List<long>();
        foreach (var code in w.In)
        {
            if (!world.OptionIds.TryGetValue($"{prefix}.{code}", out var optionId)) return null;
            options.Add(optionId);
        }
        return options.Count == 0 ? null : new TraceTotalWhere(viaId, fieldId, options);
    }

    /// <summary>
    /// 來源列與宣告同步（§4.4「來源列的增刪」）：多的刪、少的加；有增刪時同一交易對受影響目標模組整批重算（只寫回、不檢查上下限）。
    /// </summary>
    private async Task SyncTraceSourcesAsync(long appId, string code, List<TraceTotalSource> desired, CancellationToken ct)
    {
        static string Sig(TraceTotalSource s) =>
            $"{s.TargetFieldId}|{s.SourceModuleId}|{s.TraceFieldId}|{s.SumFieldId}|{s.StatesMode}|{string.Join(',', s.States)}|{s.StateModuleId}"
            + (s.Where is { } w ? $"|{w.ViaFieldId}:{w.FieldId}:{string.Join(',', w.In)}" : "");   // 適用條件（審查 M2：只差 where 的升級也要更新來源列）
        var existing = await traceTotals.ListSourcesOfAsync(appId, code, ct);
        var want = desired.Select(Sig).ToHashSet();
        var have = existing.Select(Sig).ToHashSet();
        var removed = existing.Where(s => !want.Contains(Sig(s))).ToList();
        var added = desired.Where(s => !have.Contains(Sig(s))).ToList();
        if (removed.Count == 0 && added.Count == 0) return;
        foreach (var s in removed) traceTotals.RemoveSource(s);
        foreach (var s in added)
        {
            s.StampCreated(user.UserId, time.Now);
            traceTotals.AddSource(s);
        }
        await uow.CommitAsync(ct);
        if (await RecomputeAsync(TraceService.TraceTotalRecompute.TargetsOf(removed.Concat(added)), ct) is { } broken)
            services.GetRequiredService<ILogger<IntegrationReconciler>>().LogWarning("履約來源列同步後的重算有目標模組依賴失效、未寫回（{App}/{Integration}）：{Reason}", appId, code, broken.Resolve(I18nText.FallbackLocale));
    }

    /// <summary>開一個重算批次範圍（見 <see cref="TraceService.TraceTotalRecompute.BeginBatch"/>）：跨多個整合或多次重算的入口包住整段，最後呼叫 CompleteAsync。</summary>
    internal TraceService.TraceTotalRecompute.Batch BeginRecomputeBatch() =>
        services.GetRequiredService<TraceService.TraceTotalRecompute>().BeginBatch();

    /// <summary>整批重算（延遲取得：重算服務經履約快照間接依賴本調和器）。</summary>
    internal Task<MessageRef?> RecomputeAsync(IEnumerable<long> moduleIds, CancellationToken ct, string cause = Domain.Entities.Dynamic.HistoryCauses.Recompute) =>
        services.GetRequiredService<TraceService.TraceTotalRecompute>().RecomputeModulesAsync(moduleIds, ct, cause);

    /// <summary>
    /// 輕量完整性檢查（入口守衛用，不寫任何東西）：整合建立的欄位、事件、檢查都在、為啟用，夥伴符號解析得到且欄位啟用。
    /// 回 null 代表完整；否則是原因。
    /// </summary>
    public async Task<string?> CheckIntegrityAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        var items = IntegrationItems.Parse(row.ItemsJson);
        var (world, problem) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, ct);
        if (world is null) return $"unbound: {problem}";
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            var item = items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code);
            if (item is null || !world.Fields.TryGetValue(item.FieldId, out var field)) return Why(MessageText.IntegrationFieldMissing, name);
            if (field.Status != FieldStatus.Active) return Why(MessageText.IntegrationFieldDisabled, name);
            world.FieldIds[name] = item.FieldId;
            world.FieldTypes[name] = f.Type;
        }
        foreach (var e in decl.Events)
        {
            var existing = await events.GetByKeyAsync(e.Code, ct);
            if (existing is null || !items.Events.Contains(e.Code)) return Why(MessageText.IntegrationEventMissing, e.Code);
            if (e.Active && !existing.Active && e.ActiveIsPolicy != true) return Why(MessageText.IntegrationEventDisabled, e.Code);
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(e, world.Lookups(used));
            if (input is null) return $"unbound: 事件 {e.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 事件 {e.Code} 用到已停用或不存在的 {inactive}";
        }
        foreach (var c in decl.Checks)
        {
            var existing = await checks.GetByKeyAsync(c.Code, ct);
            if (existing is null || !items.Checks.Contains(c.Code)) return Why(MessageText.IntegrationCheckMissing, c.Code);
            if (c.Active && !existing.Active) return Why(MessageText.IntegrationCheckDisabled, c.Code);
            var used = new HashSet<string>();
            var (input, errors) = AppEffectsCodec.ToInput(c, world.Lookups(used));
            if (input is null) return $"unbound: 檢查 {c.Code}：{string.Join("；", errors)}";
            if (world.InactiveSymbol(used) is { } inactive) return $"unbound: 檢查 {c.Code} 用到已停用或不存在的 {inactive}";
        }
        // 轉換：在、有登記、符號解析得到（客戶自己停用不算不完整，見 EnsureAsync）
        foreach (var c in decl.Conversions ?? [])
        {
            if (!items.Conversions.Contains(c.Code) || await conversions.GetByKeyAsync(c.Code, ct) is null) return Why(MessageText.IntegrationConversionMissing, c.Code);
            if (AppFlowInstaller.ConversionInputOf(c, world.IdMap(), out var missing) is null)
                return $"unbound: 轉換 {c.Code} 用到解析不到的 {string.Join("、", missing)}";
        }
        return null;
    }

    private static string Serialize<T>(T value) => JsonSerializer.Serialize(value);

    /// <summary>
    /// 整合原因一律由訊息表的繁中範本產生（存進資料的是繁中）：預覽用同一份範本反推回鍵（<see cref="Upgrade.UpgradeDetailText"/>），
    /// 兩邊不會各改各的（#100）。參數只能是代號。
    /// </summary>
    private static string Why(string key, string code) => MessageText.Get(null, key, code);

    /// <summary>與自動轉移衝突（s2e §4.9 驗證第 3、4 條）：參數是整合項目代號與模組代號。</summary>
    /// <summary>
    /// 夥伴狀態機裡沒有的來源狀態（例：客戶的流程沒加上某個狀態）不可能轉出，從觸發條件略過不影響語意（s2g4）；
    /// 全部都不在才回解析不到。之後夥伴補上那個狀態，下一次調和就會帶回來。
    /// </summary>
    private async Task<(EventInput? Input, string? Unbound)> FitFromStatesAsync(EventInput input, string code, CancellationToken ct)
    {
        if (input.Definition.Trigger is not { On: "transition" or EventTrigger.ActionOn or EventTrigger.ScheduleOn, FromStates: { Count: > 0 } froms } tr
            || (await modules.GetByKeyAsync(input.SourceModuleKey, true, ct))?.Workflow is not { } flow) return (input, null);
        var kept = froms.Where(s => flow.States.Any(x => x.OptionId == s)).ToList();
        if (kept.Count == froms.Count) return (input, null);
        if (kept.Count == 0) return (null, $"unbound: 事件 {code} 的來源狀態都不在 {input.SourceModuleKey} 的狀態流程裡");
        return (input with { Definition = input.Definition with { Trigger = tr with { FromStates = kept } } }, null);
    }

    private static string AutoConflict(string code, string moduleKey) => MessageText.Get(null, MessageText.IntegrationAutoTransitionConflict, code, moduleKey);

    // ---- 一致性比對（EnsureAsync 與升級預覽共用，套件更新設計 §9.6.2 整合、Q24）----

    private static bool FieldConflicts(Field field, AppIntegrationField f, FieldConfig config) =>
        field.Type != f.Type || JsonSerializer.Serialize(field.Config.RefTarget) != JsonSerializer.Serialize(config.RefTarget);

    /// <summary>
    /// 定義不同就是衝突；例外是來源狀態（D-52，審查 R9；複審 N2 收窄）：現有事件的 fromStates 正好是宣告（已正規化）扣掉登記裡當初略過的狀態、
    /// 其餘相同，才算夥伴當時沒有那些狀態，不算客戶改過（調和會帶回）。客戶手動縮小的照樣是衝突。
    /// </summary>
    private static bool EventConflicts(ModuleEvent existing, EventInput input, long sourceModuleId, IntegrationItems items)
    {
        if (existing.SourceModuleId != sourceModuleId) return true;
        var have = existing.Definition;
        if (items.SkippedFromStates.TryGetValue(existing.Key, out var skipped) && skipped.Count > 0
            && have.Trigger.FromStates is { } narrowed && input.Definition.Trigger.FromStates is { } declared
            && narrowed.ToHashSet().SetEquals(declared.Where(s => !skipped.Contains(s))))
            have = have with { Trigger = have.Trigger with { FromStates = declared } };
        return Serialize(WithoutPolicies(have)) != Serialize(WithoutPolicies(input.Definition));
    }

    /// <summary>正規化時從宣告的 fromStates 略過的狀態（複審 N2），記進整合登記。</summary>
    private static void NoteSkipped(IntegrationItems items, string code, EventInput declared, EventInput fitted)
    {
        var skipped = (declared.Definition.Trigger.FromStates ?? []).Except(fitted.Definition.Trigger.FromStates ?? []).ToList();
        if (skipped.Count > 0) items.SkippedFromStates[code] = skipped;
    }

    private static bool CheckConflicts(ModuleCheck existing, CheckInput input) =>
        Serialize(existing.Definition with { Severity = null }) != Serialize(input.Definition with { Severity = null });

    /// <summary>
    /// 客戶的業務政策（s2g4，鐵則 2；同超轉容許 D-08）：佔用效果的 onShort、檢查的等級、排程觸發的時間在設計器可改，比對宣告時不算定義衝突，
    /// 照宣告覆寫時保留現值。
    /// </summary>
    private static EventDefinition WithoutPolicies(EventDefinition d) => d with
    {
        Trigger = d.Trigger with { At = null },
        Effects = d.Effects.Select(fx => fx with { OnShort = null }).ToList()
    };

    internal static EventInput KeepPolicies(EventInput input, ModuleEvent existing) => input with
    {
        Definition = input.Definition with
        {
            // 排程時間（s2g4 C-10）也是客戶的政策
            Trigger = existing.Definition.Trigger.At is { } at && input.Definition.Trigger.On == existing.Definition.Trigger.On
                ? input.Definition.Trigger with { At = at } : input.Definition.Trigger,
            Effects = input.Definition.Effects.Select(fx => existing.Definition.Effects.FirstOrDefault(x => x.Code == fx.Code && x.Kind == fx.Kind) is { } old
                ? fx with { OnShort = old.OnShort } : fx).ToList()
        }
    };

    internal static CheckInput KeepPolicies(CheckInput input, ModuleCheck existing) =>
        input with { Definition = input.Definition with { Severity = existing.Definition.Severity } };

    /// <summary>整合事件的啟用開關屬於客戶（格式 21 activeIsPolicy，s2g4 D-45）。</summary>
    private static bool ActiveIsPolicy(AppIntegrationDecl decl, string code) => decl.Events.FirstOrDefault(x => x.Code == code)?.ActiveIsPolicy == true;

    /// <summary>轉換的定義、來源與目標模組和宣告不同（名稱、開關、允許超轉比例不算：比例屬於客戶，超轉容許設計 D-08）。</summary>
    private async Task<bool> ConversionConflictsAsync(Conversion existing, ConversionInput input, CancellationToken ct) =>
        Serialize(NoEmptySet(existing.Definition).WithTolerance(null)) != Serialize(NoEmptySet(input.Definition).WithTolerance(null))
        || (await modules.GetByKeyAsync(input.SourceModuleKey, includeChildren: false, ct))?.Id != existing.SourceModuleId
        || (await modules.GetByKeyAsync(input.TargetModuleKey, includeChildren: false, ct))?.Id != existing.TargetModuleId;

    /// <summary>固定值（header.set）空陣列與沒有視為相同：宣告沒寫 set 解析成 null，清掉後存的是空陣列（審查 T6 必修 5）。</summary>
    private static ConversionDefinition NoEmptySet(ConversionDefinition d) =>
        d with { Header = d.Header with { Set = d.Header.Set is { Count: 0 } ? null : d.Header.Set, Same = d.Header.Same is { Count: 0 } ? null : d.Header.Same } };

    /// <summary>照宣告更新整合轉換時保留資料庫現有的允許超轉比例（超轉容許設計 D-08、TD-02）。</summary>
    private static ConversionInput KeepsTolerance(ConversionInput input, Conversion existing) =>
        input with { Definition = input.Definition.WithTolerance(existing.Definition.Lines?.TolerancePercent) };

    /// <summary>
    /// 照宣告更新整合轉換：宣告沒有 set 時明確送空陣列。更新 handler 收到 null 會保留舊的固定值（設計器不編輯它），
    /// 新版拿掉 set 卻留著舊值，下一次調和就判定義不同、整合卡在 Blocked（審查 T6 必修 5）。
    /// </summary>
    private static ConversionInput ClearsSet(ConversionInput input) =>
        input with { Definition = input.Definition with { Header = input.Definition.Header with
        {
            Set = input.Definition.Header.Set ?? [], Same = input.Definition.Header.Same ?? []   // header.same 同理（s2g2 C-18）
        } } };

    /// <summary>
    /// 唯讀的一致性比對（升級預覽用，不建不改）：整合被擋下，或已安裝的欄位、事件、檢查和保存的宣告不一致，回原因；一致回 null。
    /// 判斷和 <see cref="EnsureAsync"/> 同一份（型別與參照目標、事件與檢查的定義）。夥伴不在、符號解析不到時不在這裡判斷；
    /// 同代號但不屬於整合的轉換（<see cref="NotOwned"/>）定義不比對（#196）。
    /// </summary>
    public async Task<string?> ConflictAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        if (row.Status == IntegrationStatus.Blocked) return row.Reason ?? IntegrationStatus.Blocked;
        if (!row.Installed) return null;
        var (world, _) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, ct);
        if (world is null) return null;
        var items = IntegrationItems.Parse(row.ItemsJson);
        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            if (items.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is not { } item || !world.Fields.TryGetValue(item.FieldId, out var field)) continue;
            if (ConfigOf(f, world) is { } config && FieldConflicts(field, f, config)) return Why(MessageText.IntegrationFieldConflict, name);
            world.FieldIds[name] = item.FieldId;
            world.FieldTypes[name] = f.Type;
        }
        foreach (var e in decl.Events.Where(e => items.Events.Contains(e.Code)))
            if (await events.GetByKeyAsync(e.Code, ct) is { } existing && AppEffectsCodec.ToInput(e, world.Lookups([])).Input is { } declared
                && (await FitFromStatesAsync(declared, e.Code, ct)).Input is { } input   // 和安裝、調和同一套正規化（D-52，審查 R9）
                && world.ModuleIds.TryGetValue(e.Source, out var sourceId) && EventConflicts(existing, input, sourceId, items))
                return Why(MessageText.IntegrationEventConflict, e.Code);
        foreach (var c in decl.Checks.Where(c => items.Checks.Contains(c.Code)))
            if (await checks.GetByKeyAsync(c.Code, ct) is { } existing && AppEffectsCodec.ToInput(c, world.Lookups([])).Input is { } input && CheckConflicts(existing, input))
                return Why(MessageText.IntegrationCheckConflict, c.Code);
        foreach (var c in (decl.Conversions ?? []).Where(c => items.Conversions.Contains(c.Code)))
            if (await OwnedConversionAsync(items, c.Code, ct) is { } existing && AppFlowInstaller.ConversionInputOf(c, world.IdMap()) is { } input
                && await ConversionConflictsAsync(existing, input, ct))
                return Why(MessageText.IntegrationConversionConflict, c.Code);
        return null;
    }

    /// <summary>
    /// 新宣告引用的夥伴模組或欄位解析不到（T51）：回那個夥伴的應用程式 id。夥伴沒開（不存在或已關閉）不判斷，照「沒安裝過」只換宣告。
    /// 擁有者自己的新欄位還不存在，解析時當成有。
    /// </summary>
    public async Task<string?> UnboundPartnerAsync(App owner, AppIntegrationDecl decl, List<App> appList, CancellationToken ct)
    {
        var open = decl.With.Where(w => appList.FirstOrDefault(a => a.Key == w.Id) is { Status: AppStatus.Open }).ToList();
        if (open.Count == 0) return null;
        foreach (var w in open)
            if (w.Modules.FirstOrDefault(m => appList.First(a => a.Key == w.Id).Modules.All(x => x.Code != m)) is not null) return w.Id;
        var partial = decl with { With = open };
        var (world, _) = await IntegrationWorld.LoadAsync(owner, partial, appList, apps, modules, ct);
        if (world is null) return open[0].Id;
        foreach (var f in decl.Fields)
        {
            // derive 寫到擁有者自己的欄位，可能是這次升版才新增、還沒有 Id：不能因此判成夥伴解析不到
            if (f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derive", out var derive) && derive.ValueKind == JsonValueKind.Array)
                foreach (var map in derive.EnumerateArray())
                    if (map.TryGetProperty("to", out var to) && to.GetString() is { } own && !own.Contains('/')) world.FieldIds.TryAdd(own, -1);
            if (f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("derivedFrom", out var derivedFrom) && derivedFrom.ValueKind == JsonValueKind.Object)
                foreach (var name in new[] { "trace", "field" })
                    if (derivedFrom.TryGetProperty(name, out var v) && v.GetString() is { } own && !own.Contains('/')) world.FieldIds.TryAdd(own, -1);
            if (ConfigString(f, "app") is { } app && open.Any(w => w.Id == app) && ConfigOf(f, world) is null) return app;
            world.FieldIds.TryAdd($"{f.Module}.{f.Code}", -1);
            world.FieldTypes.TryAdd($"{f.Module}.{f.Code}", f.Type);
        }
        var missing = new List<string>();
        var lookups = new AppReportCodec.Lookups(
            code => world.ModuleKeys.GetValueOrDefault(code) ?? Miss(code),
            name => world.FieldIds.TryGetValue(name, out var id) ? id : MissId(name),
            name => world.OptionIds.TryGetValue(name, out var id) ? id : MissId(name),
            name => world.FieldTypes.TryGetValue(name, out var t) ? t : null);
        foreach (var e in decl.Events) AppEffectsCodec.ToInput(e, lookups);
        foreach (var c in decl.Checks) AppEffectsCodec.ToInput(c, lookups);
        return missing.FirstOrDefault(m => open.Any(w => w.Id == m));

        string? Miss(string symbol)
        {
            if (symbol.IndexOf('/') is var slash and > 0) missing.Add(symbol[..slash]);
            return null;
        }
        long? MissId(string symbol)
        {
            Miss(symbol);
            return null;
        }
    }

    /// <summary>
    /// 升級已安裝過的整合（T40）：把安裝出來的項目改成新宣告，新建的每一項登記進 ItemsJson，宣告拿掉的項目只取消登記、不刪。
    /// 不改整合的開關：整合目前沒在跑（停用）時，新事件與新檢查建成停用並記進 suspendedActive，恢復時照常打開；
    /// 夥伴不在（暫停）時新事件、新檢查先不建，恢復時由調和照新宣告補建並登記。
    /// 回 null 代表成功，否則是失敗原因（呼叫端回 400、整批回滾）。不調和（T52）。
    /// 宣告拿掉、原本登記的事件與檢查取消登記時一併停用（不刪），新舊事件才不會一起觸發（審查 S7，主控裁決待使用者確認）。
    /// dryRun：升級預覽用同一份判斷先走一遍，不建、不改、不寫（審查 S5）。
    /// </summary>
    public async Task<string?> UpgradeInstalledAsync(App owner, AppIntegration row, AppIntegrationDecl decl, List<App> appList, CancellationToken ct, bool dryRun = false)
    {
        var (world, problem) = await IntegrationWorld.LoadAsync(owner, decl, appList, apps, modules, ct);
        if (world is null) return $"unbound: {problem}";
        var old = IntegrationItems.Parse(row.ItemsJson);
        var running = row.Status is IntegrationStatus.Active or IntegrationStatus.Held;
        // 夥伴不在（暫停中）：新事件、新檢查的目標可能是停用的夥伴模組，建不起來；不建、不登記，恢復時調和照新宣告補建
        var (present, _) = await PartnersAsync(decl, appList, ct);
        var next = IntegrationItems.Empty;
        var suspended = new IntegrationSuspendedItems(new List<string>(old.SuspendedActive?.Events ?? []), new List<string>(old.SuspendedActive?.Checks ?? []),
            new List<string>(old.SuspendedActive?.Conversions ?? []));

        foreach (var f in decl.Fields)
        {
            var name = $"{f.Module}.{f.Code}";
            var config = ConfigOf(f, world);
            // 試走只判斷套用必定會擋的（已安裝項目的衝突、夥伴不存在）；解析不到的交給 UnboundPartnerAsync，這次才建的模組與區塊不算
            if (config is null) { if (dryRun) continue; return $"unbound: 欄位 {name}"; }
            if (old.Fields.FirstOrDefault(x => x.Module == f.Module && x.Code == f.Code) is { } item && world.Fields.TryGetValue(item.FieldId, out var field))
            {
                if (FieldConflicts(field, f, config)) return Why(MessageText.IntegrationFieldConflict, name);
                // EnsureAsync 只比型別與參照對象：標籤等其他屬性換成新宣告
                if (!dryRun && (JsonSerializer.Serialize(field.LabelI18n) != JsonSerializer.Serialize(f.Label) || Serialize(field.Config) != Serialize(config)))
                {
                    var updated = await sender.Send(new FieldService.Commands.UpdateField.UpdateFieldRequest(field.Id, f.Type, f.Label, config, field.BlockId), ct);
                    if (!updated.IsSuccess) return $"欄位 {name}：{Describe(updated)}";
                }
                next.Fields.Add(item);
                world.FieldIds[name] = item.FieldId;
                world.FieldTypes[name] = f.Type;
                continue;
            }
            long id = -1;   // 試走時還沒有 id，解析時當成有
            if (!dryRun)
            {
                if (!world.OwnerBlocks.TryGetValue($"{f.Module}.{f.Block}", out var blockId)) return $"unbound: 區塊 {f.Module}.{f.Block} 解析不到";
                var added = await sender.Send(new AddFieldRequest(world.ModuleKeys[f.Module], blockId, f.Type, f.Label, config), ct);
                if (!added.IsSuccess) return $"欄位 {name}：{Describe(added)}";
                id = ((FieldResponse)added.Data!).Id;
            }
            next.Fields.Add(new IntegrationFieldItem(f.Module, f.Code, id));
            world.FieldIds[name] = id;
            world.FieldTypes[name] = f.Type;
        }

        foreach (var e in AppFlowInstaller.InDependencyOrder(decl.Events))
        {
            var (input, errors) = AppEffectsCodec.ToInput(e, world.Lookups([]));
            if (input is null) { if (dryRun) continue; return $"unbound: 事件 {e.Code}：{string.Join("；", errors)}"; }
            var (fitted, unfit) = await FitFromStatesAsync(input, e.Code, ct);
            if (fitted is null) { if (dryRun) continue; return unfit; }
            NoteSkipped(next, e.Code, input, fitted);
            input = fitted;
            var existing = await events.GetByKeyAsync(e.Code, ct);
            ServiceResult r;
            if (existing is not null && old.Events.Contains(e.Code))
            {
                if (!world.ModuleIds.TryGetValue(e.Source, out var sourceId) || existing.SourceModuleId != sourceId) return Why(MessageText.IntegrationEventSourceChanged, e.Code);
                // 沒衝突但來源狀態比宣告少（夥伴補回當初略過的狀態）也要更新帶回，否則略過登記會在這輪消失（複審 N2）
                if (dryRun || (!EventConflicts(existing, input, existing.SourceModuleId, old) && Serialize(existing.NameI18n) == Serialize(input.Name)
                               && Serialize(existing.Definition.Trigger.FromStates) == Serialize(input.Definition.Trigger.FromStates))) { next.Events.Add(e.Code); continue; }
                r = await sender.Send(new UpdateEventRequest(e.Code, KeepPolicies(input, existing) with { Active = existing.Active }, FromPackage: true), ct);
            }
            else if (existing is not null) return Why(MessageText.IntegrationEventCodeTaken, e.Code);
            else if (!present || dryRun) continue;
            else
            {
                r = await sender.Send(new CreateEventRequest(input with { Active = running && input.Active }), ct);
                if (!running && input.Active) suspended.Events.Add(e.Code);
            }
            if (!r.IsSuccess) return $"事件 {e.Code}：{Describe(r)}";
            next.Events.Add(e.Code);
        }

        foreach (var c in decl.Checks)
        {
            var (input, errors) = AppEffectsCodec.ToInput(c, world.Lookups([]));
            if (input is null) { if (dryRun) continue; return $"unbound: 檢查 {c.Code}：{string.Join("；", errors)}"; }
            var existing = await checks.GetByKeyAsync(c.Code, ct);
            ServiceResult r;
            if (existing is not null && old.Checks.Contains(c.Code))
            {
                if (dryRun || (!CheckConflicts(existing, input) && Serialize(existing.NameI18n) == Serialize(input.Name))) { next.Checks.Add(c.Code); continue; }
                r = await sender.Send(new UpdateCheckRequest(c.Code, KeepPolicies(input, existing) with { Active = existing.Active }), ct);
            }
            else if (existing is not null) return Why(MessageText.IntegrationCheckCodeTaken, c.Code);
            else if (!present || dryRun) continue;
            else
            {
                r = await sender.Send(new CreateCheckRequest(input with { Active = running && input.Active }), ct);
                if (!running && input.Active) suspended.Checks.Add(c.Code);
            }
            if (!r.IsSuccess) return $"檢查 {c.Code}：{Describe(r)}";
            next.Checks.Add(c.Code);
        }

        // 轉換（pb1 TD-06）：同事件與檢查——已登記的改成新宣告（開關保留現值），新的在夥伴在時才建
        foreach (var c in decl.Conversions ?? [])
        {
            var input = AppFlowInstaller.ConversionInputOf(c, world.IdMap(), out var missing);
            var existing = await conversions.GetByKeyAsync(c.Code, ct);
            if (existing is not null && old.Conversions.Contains(c.Code) && NotOwned(old, c.Code, existing))
                return Why(MessageText.IntegrationConversionCodeTaken, c.Code);
            // T48：已轉出過單據就不改追溯或數量欄位（已轉量照目前定義算，改了剩餘量會重算），和套件層轉換同一套判斷；試走與套用都擋
            if (existing is not null && old.Conversions.Contains(c.Code) && TraceChanged(existing, c, world.IdMap())
                && await ledger.ConvertedHeadersAsync(existing.TargetModuleId, existing.Definition.Header.SourceFieldId, ct) is > 0 and var inUse)
                return $"{ConversionInUsePrefix}{inUse}: 轉換 {c.Code}";
            if (input is null) { if (dryRun) continue; return $"unbound: 轉換 {c.Code}：{string.Join("、", missing)}"; }
            ServiceResult r;
            if (existing is not null && old.Conversions.Contains(c.Code))
            {
                next.ConversionIds[c.Code] = existing.Id;
                if (dryRun || (!await ConversionConflictsAsync(existing, input, ct) && Serialize(existing.NameI18n) == Serialize(input.Name))) { next.Conversions.Add(c.Code); continue; }
                r = await sender.Send(
                    new UpdateConversionRequest(c.Code, KeepsTolerance(ClearsSet(input), existing) with { Active = existing.Active }), ct);
            }
            else if (existing is not null) return Why(MessageText.IntegrationConversionCodeTaken, c.Code);
            else if (!present || dryRun) continue;
            else
            {
                // Held 期間轉換也停用（D-14）：新的建成停用、記進暫停紀錄，回 Active 時打開
                var usable = row.Status == IntegrationStatus.Active;
                r = await sender.Send(new CreateConversionRequest(input with { Active = usable && input.Active }), ct);
                if (!usable && input.Active) suspended.Conversions.Add(c.Code);
                if (r.IsSuccess) next.ConversionIds[c.Code] = ((ConversionResponse)r.Data!).Id;
            }
            if (!r.IsSuccess) return $"轉換 {c.Code}：{Describe(r)}";
            next.Conversions.Add(c.Code);
        }

        if (dryRun) return null;
        // 宣告拿掉的項目只取消登記、不刪（Q4）；事件與檢查一併停用，新舊不會一起觸發（審查 S7）。暫停紀錄只留仍登記的
        var retired = RetiredItems(old, decl);
        if (retired.Events.Count + retired.Checks.Count + retired.Conversions.Count > 0) await SetActiveAsync(retired, decl, false, ct);
        suspended = new IntegrationSuspendedItems(suspended.Events.Where(next.Events.Contains).Distinct().ToList(),
            suspended.Checks.Where(next.Checks.Contains).Distinct().ToList(), suspended.Conversions.Where(next.Conversions.Contains).Distinct().ToList());
        row.ItemsJson = (next with
        {
            SuspendedActive = old.SuspendedActive is null && suspended.Events.Count + suspended.Checks.Count + suspended.Conversions.Count == 0 ? null : suspended
        }).ToJson();
        await uow.CommitAsync(ct);
        return null;
    }

    /// <summary>
    /// 整合轉換的追溯或數量欄位改了（T48，同 <see cref="Upgrade.UpgradeCodedGuards"/> 的 TraceChanged，改以 id 比）：表頭追溯欄位、
    /// 明細的來源與目標模組、追溯明細欄位、數量對應，含整個 lines 新增或拿掉。新宣告解析不到的（試走時這次才加的欄位）一律算改了。
    /// </summary>
    private static bool TraceChanged(Conversion existing, AppConversion next, TemplateService.Data.TemplateIdMap ids)
    {
        long? Id(string name) => ids.FieldIds.TryGetValue(name, out var id) ? id : null;
        string? Key(string code) => ids.ModuleKeys.GetValueOrDefault(code);
        var d = existing.Definition;
        if (Id(next.Header.SourceField) != d.Header.SourceFieldId) return true;
        if (d.Lines is null || next.Lines is null) return (d.Lines is null) != (next.Lines is null);
        var (a, b) = (d.Lines, next.Lines);
        return a.SourceModuleKey != Key(b.SourceModule) || a.TargetModuleKey != Key(b.TargetModule) || a.SourceLineFieldId != Id(b.SourceLineField)
            || a.Quantity.From != Id(b.Quantity.From) || a.Quantity.To != Id(b.Quantity.To);
    }

    /// <summary>原本登記、新宣告拿掉的事件、檢查與轉換（升級時停用，預覽列在影響說明，審查 S7）。</summary>
    public static IntegrationItems RetiredItems(IntegrationItems old, AppIntegrationDecl decl) => new([],
        old.Events.Where(code => decl.Events.All(e => e.Code != code)).ToList(),
        old.Checks.Where(code => decl.Checks.All(c => c.Code != code)).ToList(),
        old.Conversions.Where(code => (decl.Conversions ?? []).All(c => c.Code != code)).ToList())
    {
        ConversionIds = old.ConversionIds   // 停用取消登記的轉換時照樣認 id（#194）
    };

    private static string? ConfigString(AppIntegrationField f, string name) =>
        f.Config.ValueKind == JsonValueKind.Object && f.Config.TryGetProperty("refTarget", out var t) && t.ValueKind == JsonValueKind.Object
            && t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>整合欄位的 config：refTarget.app 換成夥伴模組的實際鍵。夥伴模組解析不到回 null。</summary>
    private static FieldConfig? ConfigOf(AppIntegrationField f, IntegrationWorld world)
    {
        var node = f.Config.ValueKind == JsonValueKind.Object ? JsonNode.Parse(f.Config.GetRawText()) as JsonObject ?? new JsonObject() : new JsonObject();
        if (node["refTarget"] is JsonObject target && target["app"]?.GetValue<string>() is { } app)
        {
            target.Remove("app");
            var lineModule = $"{app}/{target["key"]?.GetValue<string>()}";
            if (!world.ModuleKeys.TryGetValue(lineModule, out var key)) return null;
            target["key"] = key;
            if ((node["linePick"] is not null || node["derive"] is not null) && !LinePickSymbols(node, lineModule, f.Module, world)) return null;
        }
        // 目標狀態守衛（s2g3）：夥伴欄位與選項代號換成 Id。任一解析不到回 null（整合 unbound），不能丟掉解析不到的選項放寬守衛
        if (node["refGuard"] is JsonObject refGuard)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (Str(refGuard["field"]) is not { } symbol || !world.FieldIds.TryGetValue(symbol, out var guardId)) return null;
            var module = symbol[..symbol.LastIndexOf('.')];
            var options = new JsonArray();
            foreach (var code in refGuard["in"] as JsonArray ?? [])
            {
                if (Str(code) is not { } c || !world.OptionIds.TryGetValue($"{module}.{c}", out var optionId)) return null;
                options.Add(optionId);
            }
            if (options.Count == 0) return null;
            node["refGuard"] = new JsonObject { ["fieldId"] = guardId, ["optionIds"] = options };
        }
        // 隨追溯推得（s2g2）：trace、field 是擁有者的欄位（含同一個整合先宣告的），換成 Id；解析不到回 null（整合 unbound）
        if (node["derivedFrom"] is JsonObject derivedFrom)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            if (Str(derivedFrom["trace"]) is not { } trace || !world.FieldIds.TryGetValue(trace, out var traceId)
                || Str(derivedFrom["field"]) is not { } field || !world.FieldIds.TryGetValue(field, out var fieldId)) return null;
            node["derivedFrom"] = new JsonObject { ["traceFieldId"] = traceId, ["fieldId"] = fieldId };
        }
        // 帶值鏈（s2g5 T-G50）：ref 是擁有者同模組的參照欄位，field 是擁有者、夥伴或主檔符號，換成 Id；任一層解析不到回 null（整合 unbound，不默默拿掉一層）
        if (node["defaultChain"] is JsonArray chain)
        {
            static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var converted = new JsonArray();
            foreach (var link in chain)
            {
                if (Str(link?["ref"]) is not { } r || !world.FieldIds.TryGetValue($"{f.Module}.{r}", out var refId)
                    || Str(link?["field"]) is not { } source || !world.FieldIds.TryGetValue(source, out var sourceId)) return null;
                converted.Add(new JsonObject
                {
                    ["refFieldId"] = refId, ["parent"] = false, ["fieldId"] = sourceId,
                    ["asSystem"] = link?["asSystem"] is JsonValue a && a.TryGetValue<bool>(out var system) && system
                });
            }
            node["defaultChain"] = converted;
        }
        // 公式（s2g4 D-50）：同模組欄位代號換成 Id（含同一個整合先宣告的欄位）；解析不到回 null（整合 unbound）
        if (node["formula"] is JsonValue formulaNode && formulaNode.TryGetValue<string>(out var formula))
        {
            var unresolved = false;
            node["formula"] = TemplateService.TemplateGraph.FormulaReference().Replace(formula, x =>
            {
                if (world.FieldIds.TryGetValue($"{f.Module}.{x.Groups[1].Value}", out var id)) return $"{{{id}}}";
                unresolved = true;
                return x.Value;
            });
            if (unresolved) return null;
        }
        return node.Deserialize<FieldConfig>(TemplateJson.Options);
    }

    /// <summary>
    /// 可手選追溯（s2e §4.3）的符號換成 Id：headerGuard 的夥伴欄位與選項、where（同轉換明細條件，可用主檔符號）、pickerFields（追溯列模組的欄位代號）、
    /// derive 的 from（夥伴欄位）與 to（擁有者欄位，含同一個整合先宣告的欄位）。任一符號解析不到回 false（整合 unbound，不默默放寬）。
    /// </summary>
    private static bool LinePickSymbols(JsonObject node, string lineModule, string ownerModule, IntegrationWorld world)
    {
        static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        bool Field(string? symbol, out long id) { id = 0; return symbol is not null && world.FieldIds.TryGetValue(symbol, out id); }
        static string ModuleOf(string symbol) => symbol[..symbol.LastIndexOf('.')];
        bool Options(JsonNode? codes, string symbol, out JsonArray ids)
        {
            ids = new JsonArray();
            foreach (var code in codes as JsonArray ?? [])
            {
                if (Str(code) is not { } c || !world.OptionIds.TryGetValue($"{ModuleOf(symbol)}.{c}", out var id)) return false;
                ids.Add(id);
            }
            return ids.Count > 0;
        }

        if (node["linePick"] is JsonObject pick)
        {
            var converted = new JsonObject();
            if (pick["headerGuard"] is JsonObject guard)
            {
                if (!Field(Str(guard["field"]), out var gid) || !Options(guard["in"], Str(guard["field"])!, out var gopts)) return false;
                converted["headerGuard"] = new JsonObject { ["fieldId"] = gid, ["optionIds"] = gopts };
            }
            if (pick["where"] is JsonObject where)
            {
                long? via = null;
                if (Str(where["via"]) is { } viaSymbol) { if (!Field(viaSymbol, out var vid)) return false; via = vid; }
                if (!Field(Str(where["field"]), out var wid) || !Options(where["in"], Str(where["field"])!, out var wopts)) return false;
                converted["where"] = new JsonObject { ["viaFieldId"] = via, ["fieldId"] = wid, ["optionIds"] = wopts };
            }
            if (pick["pickerFields"] is JsonArray pickers)
            {
                var ids = new JsonArray();
                foreach (var code in pickers)
                {
                    if (!Field(Str(code) is { } c ? $"{lineModule}.{c}" : null, out var pid)) return false;
                    ids.Add(pid);
                }
                converted["pickerFieldIds"] = ids;
            }
            node["linePick"] = converted;
        }
        if (node["derive"] is JsonArray derive)
        {
            var maps = new JsonArray();
            foreach (var map in derive)
            {
                if (!Field(Str(map?["from"]), out var from) || Str(map?["to"]) is not { } to || !to.StartsWith(ownerModule + ".", StringComparison.Ordinal)
                    || !Field(to, out var toId)) return false;
                maps.Add(new JsonObject { ["from"] = from, ["to"] = toId });
            }
            node["derive"] = maps;
        }
        return true;
    }

    internal static string Describe(ServiceResult r) =>
        r.Errors.Count > 0 ? string.Join("；", r.Errors.SelectMany(e => e.Value)) : r.Message ?? "失敗";
}
