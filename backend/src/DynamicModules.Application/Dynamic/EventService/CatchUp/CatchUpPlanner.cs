using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService.CatchUp;

/// <summary>一個可補連動的整合事件：事件本身、登記它的整合（擁有者、整合列、宣告）與目前的積木包清單。</summary>
public sealed record CatchUpTarget(ModuleEvent Event, App Owner, AppIntegration Row, AppIntegrationDecl Decl, List<App> Apps);

/// <summary>記錄回應的 catchUp 項目：可補而且呼叫者有權補的事件。</summary>
public sealed record CatchUpOption(string Event, Domain.ValueObjects.I18nText Name);

/// <summary>
/// 補連動（s2e §4.14）的判斷：哪個整合登記了這個事件、前提 (a)～(e)、授權。記錄回應的 catchUp、候選 API、POST 都用這裡，
/// (b)「補了會真的建出東西」與執行共用 <see cref="EffectApplier.PlanCreateAsync"/>（前提判斷用寬鬆模式：判斷不到的列算會建立）。
/// </summary>
public class CatchUpPlanner(
    IAppRepository apps, IEventRepository events, IntegrationReconciler reconciler, EffectApplier applier, IModuleRepository modules,
    IRecordRepository records, IDynamicAccessGuard guard, WorkflowEnforcer workflow, EventWhen eventWhen, GrantEpoch epoch)
{
    private List<AppIntegration>? _rows;
    private List<App>? _apps;
    /// <summary>(a) 的結果依整合快取：候選查詢逐筆判斷時同一個整合只推導一次。</summary>
    private readonly Dictionary<(long, string), bool> _running = [];
    private int? _seen;

    /// <summary>定義跟著請求換代重讀（#638）。</summary>
    private void Renew()
    {
        if (!epoch.RequestChanged(ref _seen)) return;
        (_rows, _apps) = (null, null);
        _running.Clear();
    }

    /// <summary>有 catchUp、而且由某個已安裝整合登記的事件；否則 null（呼叫端回 404）。</summary>
    public async Task<CatchUpTarget?> FindAsync(string eventKey, CancellationToken ct) =>
        await events.GetByKeyAsync(eventKey, ct) is { Definition.CatchUp: not null } ev ? await TargetOfAsync(ev, ct) : null;

    private async Task<CatchUpTarget?> TargetOfAsync(ModuleEvent ev, CancellationToken ct)
    {
        Renew();
        _rows ??= await apps.ListIntegrationsAsync(ct);
        var row = _rows.FirstOrDefault(r => r.Installed && IntegrationRegistry.Items(r)?.Events.Contains(ev.Key) == true);
        if (row is null) return null;
        _apps ??= await apps.ListAsync(ct);
        var owner = _apps.First(a => a.Id == row.AppId);
        return IntegrationRegistry.Read(owner, row) is { Decl: { } decl, Items: not null } ? new CatchUpTarget(ev, owner, row, decl, _apps) : null;   // 不可信就不能補（#578）
    }

    /// <summary>來源模組上所有可補連動的整合事件。</summary>
    public async Task<List<CatchUpTarget>> ForModuleAsync(long moduleId, CancellationToken ct)
    {
        var list = new List<CatchUpTarget>();
        foreach (var ev in (await events.ListBySourceAsync(moduleId, ct)).Where(e => e.Definition.CatchUp is not null).OrderBy(e => e.Key, StringComparer.Ordinal))
            if (await TargetOfAsync(ev, ct) is { } t) list.Add(t);
        return list;
    }

    /// <summary>前提 (a)～(e)；全部成立回 null，否則回原因（片段鍵）。</summary>
    public async Task<MessageRef?> ReasonAsync(CatchUpTarget t, Record record, Module module, CancellationToken ct)
    {
        var def = t.Event.Definition;
        // (a) 整合目前推導為 Active
        Renew();
        if (!_running.TryGetValue((t.Row.AppId, t.Row.Code), out var running))
            _running[(t.Row.AppId, t.Row.Code)] = running = t.Row.Status != IntegrationStatus.Blocked
                && (await reconciler.CurrentTargetAsync(t.Owner, t.Row, t.Decl, t.Apps, ct)).Target == IntegrationTarget.Run;
        if (!running || !t.Event.Active) return MessageRef.Of(MessageText.CatchUpReasonInactive);

        var values = RecordValueProcessor.Parse(record.ValuesJson);
        // (c) 狀態在 catchUp.states（省略時 transition 觸發取 [to]）、不在取消類
        if (module.Workflow is { } wf)
        {
            var states = def.CatchUp!.States ?? (def.Trigger is { On: "transition", ToState: { } to } ? [to] : null);
            var state = wf.StateOf(values) ?? wf.InitialOptionId;
            if (wf.IsCancelledState(state) || (states is not null && !states.Contains(state))) return MessageRef.Of(MessageText.CatchUpReasonState);
        }

        // (d) 有未刪除記錄以同一整合任一 reverse 效果的 ofRecord 欄位指向它
        if (IntegrationRegistry.Items(t.Row) is not { } items) return MessageRef.Of(MessageText.CatchUpReasonInactive);
        foreach (var key in items.Events)
            if (await events.GetByKeyAsync(key, ct) is { } other)
                foreach (var fx in other.Definition.Effects.Where(x => x is { Kind: "reverse", OfRecordFieldId: not null }))
                    if ((await records.ListByRefAsync(fx.OfRecordFieldId!.Value, record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ct))
                        .Any(r => !r.DeleteFlag))
                        return MessageRef.Of(MessageText.CatchUpReasonReversed);

        // (e) when 對目前值成立
        if (!await eventWhen.HoldsAsync(def, module, values, ct)) return MessageRef.Of(MessageText.CatchUpReasonWhen);

        // (b) 補了會真的建出東西：與執行同一個「這次會建立的列」
        var run = new EffectRun(t.Event, module, record.Id, record.OwnerUserId, values, 1);
        foreach (var fx in def.Effects)
        {
            if (await modules.GetByKeyAsync(fx.TargetModuleKey ?? "", includeChildren: true, ct) is not { } target) continue;
            var (lines, _) = await applier.PlanCreateAsync(run, fx, target, ct, lenient: true);
            if (lines.Count > 0) return null;
        }
        return MessageRef.Of(MessageText.CatchUpReasonDone);
    }

    /// <summary>
    /// 授權：呼叫者能做「觸發這個事件的那個操作」，而且記錄在那個權限的資料範圍內。transition → 模組 Edit 且能執行那條轉移（群組規則）；
    /// create → 模組 Add；update → 模組 Edit。讀不到權限輸入一律當沒有權限。
    /// </summary>
    public async Task<bool> AuthorizedAsync(CatchUpTarget t, Record record, Module module, CancellationToken ct) =>
        await ActionPermissionsAsync(t, module, ct) is { } perms && await records.InScopeAsync(perms, record, ct);

    /// <summary>
    /// <see cref="AuthorizedAsync"/> 不看記錄的部分：呼叫者觸發那個操作的權限（transition 另要能執行那條轉移），不成立回 null。
    /// 候選清單用它的資料範圍和讀取範圍一起套在同一次查詢上（#539 修正第二輪），不逐筆另查。
    /// </summary>
    public async Task<EffectivePermissions?> ActionPermissionsAsync(CatchUpTarget t, Module module, CancellationToken ct)
    {
        var trigger = t.Event.Definition.Trigger;
        var action = trigger.On == "create" ? PermissionAction.Add : PermissionAction.Edit;
        if ((await guard.AuthorizeAsync(module, action, ct)).Permissions is not { } perms) return null;
        if (trigger.On != "transition") return perms;
        var permitted = await workflow.PermittedTransitionsAsync(module, perms, ct) ?? [];
        return permitted.Any(tr => tr.To == trigger.ToState && (trigger.FromStates is not { Count: > 0 } from || from.Contains(tr.From))) ? perms : null;
    }

    /// <summary>記錄回應用：可補而且呼叫者有權補的事件（判斷失敗一律不列）。</summary>
    public async Task<List<CatchUpOption>> AvailableAsync(Record record, Module module, CancellationToken ct)
    {
        var options = new List<CatchUpOption>();
        foreach (var t in await ForModuleAsync(module.Id, ct))
            if (await AuthorizedAsync(t, record, module, ct) && await ReasonAsync(t, record, module, ct) is null)
                options.Add(new CatchUpOption(t.Event.Key, t.Event.NameI18n));
        return options;
    }
}
