using System.Text.Json;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Observability;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.RulePause;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Rules;

namespace DynamicModules.Application.Dynamic.EventService;

/// <summary>
/// 寫入後的事件階段（設計 §2 步驟 8、§4.5、§4.6）：依寫入日誌分輪處理。第 0 輪是 handler 結束時日誌裡的項目，
/// 效果寫入的記錄是下一輪的輸入；輪數就是深度，上限是政策 event.maxDepth（出廠 5）。同一輪內同一筆記錄的多個項目合併，跨輪不合併。
/// 彙總重算寫入的父記錄（靜默）不觸發。
/// </summary>
public class EventStage(
    IWriteJournal journal, IEventRepository events, IModuleRepository modules, FieldTypeRegistry registry, IBusinessTime time,
    EffectApplier applier, AppService.Integrations.IntegrationGuardStage integrationGuard, RuleFailureNote notes,
    IPolicyReader policies, AppService.Integrations.TemplatePartnerScan templatePartners, AmendService.AmendmentStage amendmentStage,
    AmendService.AmendmentScope amendmentScope, Amend.AmendReconciler reconciler) : IWriteStage
{
    public const string Loop = "自動動作形成循環";

    public int Order => 8;

    public async Task<ServiceResult?> RunAsync(CancellationToken ct)
    {
        var cursor = 0;
        var round = 0;
        var visited = new HashSet<string>();
        var eventsByModule = new Dictionary<long, List<ModuleEvent>>();
        var modulesById = new Dictionary<long, Module?>();
        var maxDepth = await policies.IntAsync(PolicyCatalog.EventMaxDepth, null, ct);

        while (journal.Entries.Count > cursor)
        {
            var end = journal.Entries.Count;
            var slice = journal.Entries.Skip(cursor).Take(end - cursor).ToList();
            cursor = end;

            var merged = JournalView.Merge(slice);
            // 第 0 輪已由入口守衛判定過；之後每輪是事件效果寫入的記錄，同樣過一次整合守衛
            if (round > 0 && await integrationGuard.CheckAsync(merged, ct) is { } guarded) return guarded;
            // 事件效果造成的進出變更狀態走同一套生命週期（s2f §4.2）；第 0 輪已由 AmendmentStage（Order 6）處理
            if (round > 0 && await amendmentStage.ProcessAsync(merged, ct) is { } amendFailed) return amendFailed;
            foreach (var entry in merged)
            {
                if (entry.Silent || entry.AfterDeleted) continue;
                if (!eventsByModule.TryGetValue(entry.ModuleId, out var list))
                {
                    list = await events.ListActiveBySourceAsync(entry.ModuleId, ct);
                    if (list.Count > 0)
                    {
                        // 夥伴是範本的整合登記的事件不執行，即使調和還沒把它停用（範本套件設計 §7.5）
                        var templatePartnerEvents = (await templatePartners.ItemsAsync(ct)).Events;   // 有候選事件時才讀
                        if (templatePartnerEvents.Count > 0) list = list.Where(e => !templatePartnerEvents.Contains(e.Key)).ToList();
                    }
                    eventsByModule[entry.ModuleId] = list;
                }
                if (list.Count == 0) continue;
                if (!modulesById.TryGetValue(entry.ModuleId, out var module))
                    modulesById[entry.ModuleId] = module = await modules.GetByIdAsync(entry.ModuleId, includeChildren: true, ct);
                if (module is null) continue;

                var after = RecordValueProcessor.Parse(entry.AfterValues);
                var before = entry.BeforeValues is null || entry.Kind == JournalKind.Added ? null : RecordValueProcessor.Parse(entry.BeforeValues);
                foreach (var ev in list)
                {
                    try
                    {
                        if (!Triggers(ev, module, before, after, entry.Kind)) continue;
                        if (await WhenHoldsAsync(ev, module, after, ct) is false) continue;
                        if (ev.Definition.Effects.Count == 0) continue;

                        if (round >= maxDepth) return Known(ev, module, ServiceResult.Conflict(EventMessages.TooDeep(maxDepth), RuleErrorCodes.EventTooDeep));
                        if (!visited.Add($"{ev.Key}|{entry.RecordId}|{ev.Definition.Trigger.On}"))
                            return Known(ev, module, ServiceResult.Conflict(Loop, RuleErrorCodes.EventLoop));
                        // 變更再確認（這次轉移結束了變更紀錄、轉到的就是事件的目標狀態）：補建前先固定既有事實，再依差異調和（s2f §6.3）
                        var closed = ev.Definition.Amend is not null && amendmentScope.ClosedFor(entry.RecordId) is { } c
                            && c.Row.ClosedToOptionId == ev.Definition.Trigger.ToState ? c : null;
                        // 佔用效果的調和模式（s2g4 C-12）：resync 先釋放多佔的，再由效果照常補足；ignore 不調和；沒有模式是 s2f 的逐列新增調和
                        var mode = ev.Definition.Amend?.Mode;
                        var classic = closed is not null && mode is null ? closed : null;
                        var run = new EffectRun(ev, module, entry.RecordId, entry.OwnerUserId, after, round + 1) { AmendReconfirm = classic is not null };
                        if (closed is not null && mode == EventAmend.ResyncMode && await applier.ResyncAsync(run, closed, ct) is { } resyncFailed)
                            return Known(ev, module, resyncFailed);
                        var existingItems = classic is null ? null : await reconciler.ExistingItemsAsync(run, ct);
                        if (await applier.ApplyAsync(run, ct) is { } failure) return Known(ev, module, failure);
                        if (classic is not null && await reconciler.ReconcileAsync(run, classic, existingItems!, ct) is { } reconcileFailed)
                            return Known(ev, module, reconcileFailed);
                    }
                    catch (Exception e) when (RuleFailureTag.Mark(e, RuleFailureTag.Event, ev.Id)) { throw; }
                }
            }
            round++;
        }
        return null;
    }

    /// <summary>已知錯誤碼記進 <see cref="RuleFailureNote"/>，請求失敗時在交易外開客戶設定事件（維運設計 §17.2.2、O2-T17）。</summary>
    private ServiceResult Known(ModuleEvent ev, Module module, ServiceResult failure)
    {
        if (failure.Code is { } code && RuleErrorCodes.All.Contains(code))
            notes.Add(RuleFailureTag.Event, ev.Id, code, module.Key, ev.Key, RuleIncidents.EditorOf(ev));
        return failure;
    }

    internal static bool Triggers(
        ModuleEvent ev, Module module, IReadOnlyDictionary<string, JsonElement?>? before, IReadOnlyDictionary<string, JsonElement?> after, JournalKind kind)
    {
        var t = ev.Definition.Trigger;
        switch (t.On)
        {
            case "create":
                return kind == JournalKind.Added;
            case "update":
                if (kind != JournalKind.Modified || before is null) return false;
                var watched = (t.Watch ?? []).Select(id => $"f_{id}").ToList();
                return watched.Count == 0
                    ? Keys(before, after).Any(k => Differs(before, after, k))
                    : watched.Any(k => Differs(before, after, k));
            case "transition":
                if (kind != JournalKind.Modified || before is null || module.Workflow is not { } wf) return false;
                var from = wf.StateOf(before) ?? wf.InitialOptionId;
                var to = wf.StateOf(after);
                return to is not null && to != from && to == t.ToState
                       && (t.FromStates is not { Count: > 0 } || t.FromStates.Contains(from));
            default:
                return false;
        }
    }

    private static IEnumerable<string> Keys(IReadOnlyDictionary<string, JsonElement?> a, IReadOnlyDictionary<string, JsonElement?> b) =>
        a.Keys.Union(b.Keys);

    private static bool Differs(IReadOnlyDictionary<string, JsonElement?> a, IReadOnlyDictionary<string, JsonElement?> b, string key) =>
        Raw(a, key) != Raw(b, key);

    private static string? Raw(IReadOnlyDictionary<string, JsonElement?> d, string key) =>
        d.TryGetValue(key, out var v) && v is { ValueKind: not JsonValueKind.Null } e ? e.GetRawText() : null;

    private async Task<bool?> WhenHoldsAsync(ModuleEvent ev, Module module, IReadOnlyDictionary<string, JsonElement?> after, CancellationToken ct)
    {
        if (ev.Definition.When is not { ValueKind: JsonValueKind.Object } when) return true;
        var parsed = ConditionParser.Parse(when, module, registry, ConditionUsage.Rule, await modules.ListUserIdsAsync(ct));
        return parsed.Node is null ? false : ConditionEvaluator.Evaluate(parsed.Node, after, registry, time.Today);
    }
}
