using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 回收舊建議（s4p 設計 §8.2 第 4 點、D-64、D-66、D-69、D-70）：刪掉這個計畫先前產生、仍在起始狀態、沒有人動過的單據，計算之前做。
/// 判斷不了一律保留；有要刪的先回 409 請人確認，確認鍵寫明是哪幾張，之後多出來的要重新確認。
/// </summary>
public class PlanRecycler(
    IPlanRepository plans, IRecordRepository records, IModuleRepository modules, ITaskRepository tasks, IApprovalInstanceRepository approvals,
    DeleteRecordChecks checks, PeriodLockIndex periods, IRequestHandler<DeleteRecordRequest, ServiceResult> delete, PlanOutputText text, WriteAcknowledgement ack, ISystemIdentity system)
{
    private const int MaxListed = 20;

    /// <summary>不算有人動過的歷程來由；其餘（含沒有來由的）都算。</summary>
    private static readonly string[] Harmless = [HistoryCauses.Recompute, HistoryCauses.AppReopen, HistoryCauses.OrgSync, HistoryCauses.RefCleared];

    public async Task<(int Count, ServiceResult? Failure)> RunAsync(ResolvedPlan plan, CancellationToken ct)
    {
        // 只看現在用得到的產出：夥伴關閉時它的舊建議刪不了、也不計入供給
        var targets = plan.Outputs.Select(o => o.Target).DistinctBy(m => m.Id).ToDictionary(m => m.Id);
        var candidates = new List<PlanOutput>();
        foreach (var o in await plans.ListLiveByPlanAsync(plan.Key, ct))
            if (targets.TryGetValue(o.OutputModuleId, out var target) && await UntouchedAsync(o, target, ct) is not null) candidates.Add(o);
        if (candidates.Count == 0) return (0, null);
        var prefix = $"plan:{plan.Decl.Code}:";
        var confirmed = ack.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => PlanRecycleIds.Parse(k[prefix.Length..])).OfType<PlanRecycleIds>().ToList();
        if (!candidates.All(c => confirmed.Any(k => k.Contains(c.Id)))) return (0, await ConfirmAsync(prefix, candidates, ct));

        var count = 0;
        foreach (var o in candidates)
        {
            // 刪前一張可能影響下一張，實際刪除前再查一次；不再符合的就保留
            if (await UntouchedAsync(o, targets[o.OutputModuleId], ct) is not { } record) continue;
            using (system.Enter(record.OwnerUserId))
                if (await delete.Handle(new DeleteRecordRequest(record.Id, record.RowVersion), ct) is { IsSuccess: false } failed) return (0, failed);
            count++;
        }
        return (count, null);
    }

    private async Task<ServiceResult> ConfirmAsync(string prefix, List<PlanOutput> candidates, CancellationToken ct)
    {
        var key = prefix + PlanRecycleIds.Format(candidates.Select(c => c.Id));
        var titles = await text.VisibleTitlesAsync(candidates, ct);
        object list = titles.Take(MaxListed).Select(t => MessageRef.Literal(t)).ToArray();
        if (titles.Count > MaxListed || titles.Count < candidates.Count) list = MessageRef.Of(MessageText.PlanRecycleMore, list);
        return ServiceResult.Conflict(titles.Count == 0
                ? MessageRef.Of(MessageText.PlanRecycleConfirmCount, candidates.Count) : MessageRef.Of(MessageText.PlanRecycleConfirm, candidates.Count, list),
            MessageText.PlanRecycleConfirm, new { warnings = key });
    }

    /// <summary>沒有人動過、刪得掉、刪了也不會動到別的記錄時回那張單據；任何一項不成立或判斷不了回 null（保留）。</summary>
    private async Task<Record?> UntouchedAsync(PlanOutput o, Module target, CancellationToken ct)
    {
        if (await records.GetAsync(o.OutputRecordId, ct) is not { DeleteFlag: false } record || record.ModuleId != target.Id) return null;
        var values = RecordValueProcessor.Parse(record.ValuesJson);
        if (target.Workflow is { } wf && (wf.StateOf(values) ?? wf.InitialOptionId) != wf.InitialOptionId) return null;
        if (await approvals.GetPendingByRecordAsync(record.Id, ct) is not null) return null;
        if (JsonSerializer.Deserialize<HashSet<long>>(o.DetailIdsJson) is not { } baseline) return null;

        var (live, all) = (new HashSet<long>(), new HashSet<long>());
        await PlanDetails.CollectAsync(target, [record.Id], modules, records, live, all, ct);
        if (!live.SetEquals(baseline)) return null;
        // 基準之後新增過的明細，刪掉了也留有新增的歷程；沒有歷程的看不出是什麼時候來的
        var history = await plans.MaxHistoryIdsAsync(all, ct);
        if (all.Any(id => !baseline.Contains(id) && !history.ContainsKey(id))) return null;
        if (await plans.AnyHistoryAfterAsync([record.Id, .. all], o.MaxHistoryId, Harmless, ct)) return null;

        foreach (var task in await tasks.ListByRecordIdsAsync([record.Id, .. all], ct))
            if (await HandledAsync(task, ct)) return null;

        if (await periods.RecordHitAsync(target, values, ct) is not null) return null;
        using (system.Enter(record.OwnerUserId))
        {
            if ((await checks.RunAsync(record.Id, record.RowVersion, ct)).Check is not { } check) return null;
            // 連帶刪除只能是自己的明細，而且不清空任何別的記錄（D-70）
            return check.Plan.ToClear.Count == 0 && check.Plan.ToDelete.All(r => baseline.Contains(r.Id)) ? record : null;
        }
    }

    /// <summary>人建的任務，或規則建的任務有人改過、留言、加了參與者或子任務。</summary>
    private async Task<bool> HandledAsync(TaskItem task, CancellationToken ct) =>
        task.CreatedBy is not null || task.RuleId is null || task.ModifiedBy is not null || task.AssigneeOverridden || task.DueOverridden
        || task.Participants.Any(p => p.Reason != TaskParticipantReason.Assignee)
        || await tasks.CountChildrenAsync(task.Id, ct) > 0
        || (await tasks.ListCommentsAsync(task.Id, ct)).Any(c => c.Kind == TaskCommentKind.Comment || c.AuthorUserId is not null);
}

/// <summary>單據的明細與子表逐層：live 是目前的，all 另含已刪除的（軟刪除不清索引）。</summary>
internal static class PlanDetails
{
    public static async Task CollectAsync(Module parent, IReadOnlyCollection<long> parentIds, IModuleRepository modules, IRecordRepository records,
        ISet<long> live, ISet<long> all, CancellationToken ct)
    {
        foreach (var (child, field) in await modules.ListDetailModulesAsync(parent.Key, ct))
        {
            var ids = new HashSet<long>();
            foreach (var parentId in parentIds)
            {
                var key = parentId.ToString(CultureInfo.InvariantCulture);
                ids.UnionWith(await records.ListDetailRowIdsAsync(field.Id, key, ct));
                live.UnionWith((await records.ListByRefAsync(field.Id, key, ct)).Where(r => r.ModuleId == child.Id).Select(r => r.Id));
            }
            if (ids.Count == 0) continue;
            all.UnionWith(ids);
            await CollectAsync(child, ids, modules, records, live, all, ct);
        }
    }
}

/// <summary>確認鍵裡的產出來源 Id 清單（D-69）：由小到大、連號寫成區間、用 . 分隔（41-43.52）。不展開區間，免得亂填的大範圍吃掉記憶體。</summary>
public sealed class PlanRecycleIds
{
    private readonly List<(long From, long To)> _ranges = [];

    public bool Contains(long id) => _ranges.Any(r => r.From <= id && id <= r.To);

    public static string Format(IEnumerable<long> ids)
    {
        var ranges = new List<(long From, long To)>();
        foreach (var id in ids.Distinct().Order())
            if (ranges.Count > 0 && ranges[^1].To + 1 == id) ranges[^1] = (ranges[^1].From, id);
            else ranges.Add((id, id));
        return string.Join(".", ranges.Select(r => r.From == r.To ? $"{r.From}" : $"{r.From}-{r.To}"));
    }

    /// <summary>格式不對、沒有清單或沒有照順序寫就回 null（當成沒確認）。</summary>
    public static PlanRecycleIds? Parse(string text)
    {
        var result = new PlanRecycleIds();
        foreach (var part in text.Split('.'))
        {
            var ends = part.Split('-');
            if (ends.Length > 2 || !long.TryParse(ends[0], NumberStyles.None, CultureInfo.InvariantCulture, out var from)
                || !long.TryParse(ends[^1], NumberStyles.None, CultureInfo.InvariantCulture, out var to)
                || to < from || result._ranges.Count > 0 && from <= result._ranges[^1].To) return null;
            result._ranges.Add((from, to));
        }
        return result;
    }
}
