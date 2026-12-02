using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.TraceService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.WorkflowService;

/// <summary>
/// 鎖定下游旗標的存檔守衛（s2e 設計 §4.7 規則 1～3）：設計器存狀態流程、刪狀態流程、存規則、存檢查、套件升級共用。
/// 規則 3「受保護時不能拆」先判斷（訊息說明是哪個動作），再判斷規則 1、2（旗標的結構）。保護在變更時即時查，不存推得資料。
/// </summary>
public sealed class StateLockGuard(ICheckRepository checks, IRecordRepository records, TraceGraph graph, TraceTotalDependencies traceTotals)
{
    /// <summary>
    /// 候選狀態流程（null＝刪掉狀態流程）是否違反規則 1～3。<paramref name="rules"/>、<paramref name="moduleChecks"/> 是存檔後的規則與檢查（null＝用現有的）。
    /// </summary>
    public async Task<ServiceResult?> CheckAsync(
        Module module, Workflow? candidate, IEnumerable<Rule>? rules, IEnumerable<ModuleCheck>? moduleChecks, CancellationToken ct)
    {
        var old = module.Workflow;
        // 自動轉移的狀態與狀態機（s2e §4.9「依賴保護」）
        if (Auto.AutoTransitionRules.CheckWorkflow(old, candidate,
                candidate is null ? null : Auto.AutoTransitionRules.OptionLabels(module, candidate.StatusFieldId)) is { } autoFailure) return autoFailure;
        // 履約來源以本模組判斷狀態時，會改變計入集合的變更一律擋（s2e §4.4「狀態定義」）
        if (TraceTotalDependencies.ChangesCounting(await traceTotals.StateSourcesAsync(module.Id, ct), old, candidate))
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["states"] = [MessageRef.Of(MessageText.WorkflowUsedByTraceTotal)] });
        if (old?.States.Any(s => s.LocksDownstream) != true && candidate?.States.Any(s => s.LocksDownstream) != true) return null;
        var deadlock = candidate is not null && await DeadlockAsync(module, candidate.StatusFieldId, rules, moduleChecks, ct);
        if (await ProtectedActionAsync(module, candidate, deadlock, ct) is { } action)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["states"] = [MessageRef.Of(MessageText.StateLockProtected, MessageRef.Of(action))] });
        if (candidate is not null && StateLockRules.Invalid(StateLockRules.Shapes(candidate.States), StateLockRules.Pairs(candidate.Transitions), deadlock).Count > 0)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["states"] = [StateLockRules.InvalidMessage] });
        return null;
    }

    public async Task<bool> DeadlockAsync(Module module, long statusFieldId, IEnumerable<Rule>? rules, IEnumerable<ModuleCheck>? moduleChecks, CancellationToken ct) =>
        StateLockRules.HasDeadlock(module, statusFieldId, rules ?? module.Rules, moduleChecks ?? await checks.ListByModuleAsync(module.Id, ct));

    /// <summary>
    /// 規則 3：現有狀態流程裡標了旗標、而且有受保護資料（處於該狀態的記錄還有未刪除、非取消類的下游）的狀態，候選會把它拆掉時，回動作訊息鍵；否則 null。
    /// </summary>
    public async Task<string?> ProtectedActionAsync(Module module, Workflow? candidate, bool deadlock, CancellationToken ct)
    {
        if (module.Workflow is not { } old) return null;
        foreach (var s in old.States.Where(s => s.LocksDownstream))
        {
            var action = ActionOf(old, s, candidate, deadlock);
            if (action is not null && await ProtectedAsync(module, old, s.OptionId, ct)) return action;
        }
        return null;
    }

    private static string? ActionOf(Workflow old, WorkflowState s, Workflow? candidate, bool deadlock)
    {
        if (candidate is null) return MessageText.StateLockActionDeleteWorkflow;
        if (candidate.StatusFieldId != old.StatusFieldId) return MessageText.StateLockActionChangeStateField;
        if (candidate.States.FirstOrDefault(x => x.OptionId == s.OptionId) is not { } cs) return MessageText.StateLockActionDeleteState;
        if (cs.Cancelled) return MessageText.StateLockActionMakeCancelled;
        if (!cs.LocksDownstream) return MessageText.StateLockActionClearFlag;
        var shapes = StateLockRules.Shapes(candidate.States);
        var pairs = StateLockRules.Pairs(candidate.Transitions);
        if (StateLockRules.HasValidReopen(s.OptionId, shapes, pairs, deadlock)) return null;
        if (deadlock && StateLockRules.HasValidReopen(s.OptionId, shapes, pairs, false)) return MessageText.StateLockActionAddRule;
        return candidate.Transitions.Any(t => t.From == s.OptionId) ? MessageText.StateLockActionRetargetReopen : MessageText.StateLockActionDeleteReopen;
    }

    /// <summary>處於 <paramref name="optionId"/> 的未刪除記錄裡，有任何一筆它或它的明細列有未刪除、非取消類的下游。</summary>
    public async Task<bool> ProtectedAsync(Module module, Workflow wf, long optionId, CancellationToken ct)
    {
        var ids = (await records.ListLiveValuesAsync(module.Id, ct))
            .Where(r => wf.StateOf(RecordService.RecordValueProcessor.Parse(r.ValuesJson)) == optionId).Select(r => r.Id).ToList();
        foreach (var id in ids)
            if (await records.GetAsync(id, ct) is { } record && (await graph.DownstreamAsync(record, module, ct)).Any(d => !d.Cancelled))
                return true;
        return false;
    }
}
