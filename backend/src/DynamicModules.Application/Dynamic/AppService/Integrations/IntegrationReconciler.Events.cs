using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.WorkflowService.Auto;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

// 整合事件：安裝段、來源狀態正規化、一致性比對與客戶政策保留。
public partial class IntegrationReconciler
{
    // ---- 事件（沖銷別人的排在後面）----
    private async Task<string?> EnsureEventsAsync(
        AppIntegrationDecl decl, IntegrationItems old, IntegrationWorld world, IntegrationItems created, bool allowCreate, CancellationToken ct)
    {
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
                if (!world.ModuleIds.TryGetValue(e.Source, out var sourceId) || EventConflicts(existing, input, sourceId, old, world.LiveGroups))
                    return Why(MessageText.IntegrationEventChanged, e.Code);
                // 通知對象照現況（#544）：只清掉已不存在的群組，宣告多出來的（升級時重新對應）不在調和裡替客戶加上
                input = KeepNotifyGroups(input, existing, world.LiveGroups);
                if (existing.Definition.Amend?.NotifyGroupIds is { } notify && !notify.All(world.LiveGroups.Contains))
                {
                    existing.Definition = existing.Definition with { Amend = existing.Definition.Amend with { NotifyGroupIds = input.Definition.Amend!.NotifyGroupIds } };
                    existing.StampModified(user.UserId, time.Now);
                    await uow.CommitAsync(ct);
                }
                // 夥伴補回當初略過的來源狀態（D-52，審查 R9）：帶回事件，啟用開關照舊
                if (Serialize(existing.Definition.Trigger.FromStates) != Serialize(input.Definition.Trigger.FromStates))
                {
                    var widened = await sender.Send(new UpdateEventRequest(e.Code, KeepNotify(KeepPolicies(input, existing), existing) with { Active = existing.Active }, FromPackage: true), ct);
                    if (!widened.IsSuccess) return $"事件 {e.Code}：{Describe(widened)}";
                }
                if (!existing.Active && input.Active)
                {
                    var restoring = old.SuspendedActive?.Events.Contains(e.Code) == true;
                    // 啟用開關屬於客戶（activeIsPolicy，s2g4 D-45）：客戶停用的不判受阻、不打開；整合自己停用的照常還原
                    if (e.ActiveIsPolicy == true && !restoring) { created.Events.Add(e.Code); continue; }
                    // 只還原整合自己停用的；客戶停用的（不在 suspendedActive）要管理員 retry
                    if (!allowCreate && !restoring) return Why(MessageText.IntegrationEventDisabled, e.Code);
                    var enabled = await sender.Send(new UpdateEventRequest(e.Code, KeepNotify(KeepPolicies(input, existing), existing), FromPackage: true), ct);
                    if (!enabled.IsSuccess) return $"事件 {e.Code}：{Describe(enabled)}";
                }
            }
            created.Events.Add(e.Code);
        }
        return null;
    }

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

    /// <summary>
    /// 定義不同就是衝突；例外是來源狀態（D-52，審查 R9；複審 N2 收窄）：現有事件的 fromStates 正好是宣告（已正規化）扣掉登記裡當初略過的狀態、
    /// 其餘相同，才算夥伴當時沒有那些狀態，不算客戶改過（調和會帶回）。客戶手動縮小的照樣是衝突。
    /// 通知對象（#544）：現況扣掉已不存在的群組後都在宣告裡，就不是客戶改過——少掉的只會是刪群組造成的（設計器不能改這個清單）；多出來的照樣是衝突。
    /// </summary>
    private static bool EventConflicts(ModuleEvent existing, EventInput input, long sourceModuleId, IntegrationItems items, IReadOnlySet<long> liveGroups)
    {
        if (existing.SourceModuleId != sourceModuleId) return true;
        var have = existing.Definition;
        if (items.SkippedFromStates.TryGetValue(existing.Key, out var skipped) && skipped.Count > 0
            && have.Trigger.FromStates is { } narrowed && input.Definition.Trigger.FromStates is { } declared
            && narrowed.ToHashSet().SetEquals(declared.Where(s => !skipped.Contains(s))))
            have = have with { Trigger = have.Trigger with { FromStates = declared } };
        var notify = input.Definition.Amend?.NotifyGroupIds;
        if (have.Amend is { NotifyGroupIds: { } current } amend && current.Where(liveGroups.Contains).All(id => notify?.Contains(id) == true))
            have = have with { Amend = amend with { NotifyGroupIds = notify } };
        return Serialize(WithoutPolicies(have)) != Serialize(WithoutPolicies(input.Definition));
    }

    /// <summary>通知對象保留現況、只拿掉已不存在的群組（#544）；現況沒有這個清單就照宣告。</summary>
    private static EventInput KeepNotifyGroups(EventInput input, ModuleEvent existing, IReadOnlySet<long> liveGroups) =>
        input.Definition.Amend is { } amend && existing.Definition.Amend?.NotifyGroupIds is { } current
            ? input with { Definition = input.Definition with { Amend = amend with { NotifyGroupIds = current.Where(liveGroups.Contains).ToList() } } }
            : input;

    /// <summary>正規化時從宣告的 fromStates 略過的狀態（複審 N2），記進整合登記。</summary>
    private static void NoteSkipped(IntegrationItems items, string code, EventInput declared, EventInput fitted)
    {
        var skipped = (declared.Definition.Trigger.FromStates ?? []).Except(fitted.Definition.Trigger.FromStates ?? []).ToList();
        if (skipped.Count > 0) items.SkippedFromStates[code] = skipped;
    }

    /// <summary>
    /// 客戶的業務政策（s2g4，鐵則 2；同超轉容許 D-08）：佔用效果的 onShort、檢查的等級、排程觸發的時間、變更調和的通知群組在設計器可改，比對宣告時不算定義衝突，
    /// 照宣告覆寫時保留現值。
    /// </summary>
    private static EventDefinition WithoutPolicies(EventDefinition d) => d with
    {
        Trigger = d.Trigger with { At = null },
        Effects = d.Effects.Select(fx => fx with { OnShort = null }).ToList(),
        // 通知群組是通知對象（鐵則 2）；調整積木包的群組對應後，宣告解析出來的群組也會和安裝時不同（v4，#385）
        Amend = d.Amend is { } amend ? amend with { NotifyGroupIds = null } : null
    };

    /// <summary>調和覆寫定義時保留事件現在的通知群組（v4，#385）；升級照原本的比對與勾選，不走這裡。</summary>
    private static EventInput KeepNotify(EventInput input, ModuleEvent existing) =>
        input.Definition.Amend is { } amend && existing.Definition.Amend?.NotifyGroupIds is { } mine
            ? input with { Definition = input.Definition with { Amend = amend with { NotifyGroupIds = mine } } } : input;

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

    /// <summary>整合事件的啟用開關屬於客戶（格式 21 activeIsPolicy，s2g4 D-45）。</summary>
    private static bool ActiveIsPolicy(AppIntegrationDecl decl, string code) => decl.Events.FirstOrDefault(x => x.Code == code)?.ActiveIsPolicy == true;
}
