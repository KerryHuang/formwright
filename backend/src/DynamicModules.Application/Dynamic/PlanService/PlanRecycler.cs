using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.DeleteRecord;
using DynamicModules.Application.Dynamic.Rollups;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 回收舊建議（s4p 設計 §8.2 第 4 點、D-64、D-66、D-69、D-70）：刪掉這個計畫先前產生、仍在起始狀態、沒有人動過的單據，計算之前做。
/// 判斷不了一律保留；有要刪的先回 409 請人確認，確認鍵寫明是哪幾張，之後多出來的要重新確認。
/// </summary>
public class PlanRecycler(
    IPlanRepository plans, IRecordRepository records, IModuleRepository modules, ITaskRepository tasks, ITraceTotalRepository traces,
    DeleteRecordChecks checks, PeriodLockIndex periods, IRequestHandler<DeleteRecordRequest, ServiceResult> delete, PlanOutputText text, WriteAcknowledgement ack, ISystemIdentity system)
{
    private const int MaxListed = 20;

    /// <summary>不算有人動過的歷程來由；其餘（含沒有來由的）都算。</summary>
    private static readonly string?[] Harmless = [HistoryCauses.Recompute, HistoryCauses.AppReopen, HistoryCauses.OrgSync, HistoryCauses.RefCleared];

    public async Task<(int Count, ServiceResult? Failure)> RunAsync(ResolvedPlan plan, CancellationToken ct)
    {
        // 只看現在用得到的產出：夥伴關閉時它的舊建議刪不了、也不計入供給
        var targets = plan.Outputs.Select(o => o.Target).DistinctBy(m => m.Id).ToDictionary(m => m.Id);
        var outputs = (await plans.ListLiveByPlanAsync(plan.Key, ct)).Where(o => targets.ContainsKey(o.OutputModuleId)).ToList();
        var untouched = await UntouchedAsync(outputs, targets, ct);
        var candidates = outputs.Where(o => untouched.ContainsKey(o.Id)).ToList();
        if (candidates.Count == 0) return (0, null);
        var prefix = $"plan:{plan.Decl.Code}:";
        var confirmed = ack.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).Select(k => PlanRecycleIds.Parse(k[prefix.Length..])).OfType<PlanRecycleIds>().ToList();
        if (!candidates.All(c => confirmed.Any(k => k.Contains(c.Id)))) return (0, await ConfirmAsync(prefix, candidates, ct));

        var count = 0;
        foreach (var o in candidates)
        {
            // 刪前一張可能影響下一張，實際刪除前再查一次；不再符合的就保留
            if (!(await UntouchedAsync([o], targets, ct)).TryGetValue(o.Id, out var record)) continue;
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

    /// <summary>
    /// 回收判準（s4p 設計 D-115）：產出後沒有任何人碰過、刪了也不會動到別的記錄的單據；任何一項不成立、證據不足或證據被清掉都不在結果裡（保留）。
    /// 確認前與實際刪除前都用這一支。鍵是產出來源 Id。
    /// </summary>
    private async Task<Dictionary<long, Record>> UntouchedAsync(IReadOnlyList<PlanOutput> outputs, IReadOnlyDictionary<long, Module> targets, CancellationToken ct)
    {
        var found = new List<Candidate>();
        foreach (var o in outputs)
        {
            if (o.MaxHistoryId == PlanOutput.EvidenceLost) continue;
            var target = targets[o.OutputModuleId];
            if (await records.GetAsync(o.OutputRecordId, ct) is not { DeleteFlag: false } record || record.ModuleId != target.Id) continue;
            var values = RecordValueProcessor.Parse(record.ValuesJson);
            if (target.Workflow is { } wf && (wf.StateOf(values) ?? wf.InitialOptionId) != wf.InitialOptionId) continue;
            if (JsonSerializer.Deserialize<HashSet<long>>(o.DetailIdsJson) is not { } baseline) continue;
            var (live, all) = (new Dictionary<long, Record>(), new HashSet<long>());
            await PlanDetails.CollectAsync(target, [record.Id], modules, records, live, all, ct);
            if (baseline.SetEquals(live.Keys)) found.Add(new Candidate(o, target, record, baseline, [record, .. live.Values], [record.Id, .. all]));
        }
        var result = new Dictionary<long, Record>();
        if (found.Count == 0) return result;

        // 歷程、簽核與變更紀錄、任務一次取，再逐張判斷
        var ids = found.SelectMany(c => c.AllIds).ToHashSet();
        var history = (await plans.ListHistoryAfterAsync(ids, found.Min(c => c.Output.MaxHistoryId), ct)).ToLookup(h => h.RecordId);
        // 基準之後新增過的明細，刪掉了也留有新增的歷程；沒有歷程的看不出是什麼時候來的
        var known = await plans.MaxHistoryIdsAsync(found.SelectMany(c => c.AllIds.Where(id => id != c.Record.Id && !c.Baseline.Contains(id))).ToList(), ct);
        var marked = await plans.ListMarkedAsync(ids, ct);
        var handled = new HashSet<long>();
        foreach (var task in await tasks.ListByRecordIdsAsync(ids, ct))
            if (await HandledAsync(task, ct)) handled.Add(task.RecordId!.Value);

        foreach (var c in found)
        {
            if (c.AllIds.Any(id => marked.Contains(id) || handled.Contains(id))) continue;
            if (c.AllIds.Any(id => id != c.Record.Id && !c.Baseline.Contains(id) && !known.ContainsKey(id))) continue;
            var after = c.AllIds.SelectMany(id => history[id]).Where(h => h.Id > c.Output.MaxHistoryId).ToList();
            if (after.Any(h => !Harmless.Contains(h.Cause))) continue;
            // 存基準時清掉了修改章；之後蓋上的章要有一筆系統歷程說明，沒有就是有人存過檔、傳過附件或被改過定義
            if (c.Live.Any(r => r.ModifiedTime is { } at && !after.Any(h => h.RecordId == r.Id && h.ChangedTime >= at))) continue;
            if (await EntangledAsync(c, ct)) continue;
            if (await periods.RecordHitAsync(c.Target, RecordValueProcessor.Parse(c.Record.ValuesJson), ct) is not null) continue;
            using (system.Enter(c.Record.OwnerUserId))
            {
                if ((await checks.RunAsync(c.Record.Id, c.Record.RowVersion, ct)).Check is not { } check) continue;
                // 連帶刪除只能是自己的明細，而且不清空任何別的記錄（D-70）
                if (check.Plan.ToClear.Count == 0 && check.Plan.ToDelete.All(r => c.Baseline.Contains(r.Id))) result[c.Output.Id] = c.Record;
            }
        }
        return result;
    }

    /// <summary>Live 是表頭與目前的明細；AllIds 另含已刪除的明細。</summary>
    private sealed record Candidate(PlanOutput Output, Module Target, Record Record, HashSet<long> Baseline, List<Record> Live, HashSet<long> AllIds);

    /// <summary>
    /// 刪了會動到別的記錄：彙總欄位或履約欄位把它算進別的記錄；或有已刪除、還能還原的記錄指著它（還原時就接不回來）。
    /// 還在的記錄指著它由刪除檢查擋。
    /// </summary>
    private async Task<bool> EntangledAsync(Candidate c, CancellationToken ct)
    {
        _traces ??= await traces.ListSourcesAsync(ct);
        foreach (var rows in c.Live.GroupBy(r => r.ModuleId))
        {
            if (!_sources.TryGetValue(rows.Key, out var source))
            {
                var module = (await modules.GetByIdAsync(rows.Key, includeChildren: true, ct))!;
                var incoming = (await modules.ListIncomingReferenceFieldsAsync(module.Key, ct)).Select(x => x.Field.Id).ToList();
                var trace = _traces.Where(t => t.SourceModuleId == module.Id).Select(t => t.TraceFieldId).ToHashSet();
                _sources[rows.Key] = source = new SourceLinks(module, incoming, await modules.ListRollupsBySourceModuleAsync(module.Id, ct),
                    module.Blocks.SelectMany(b => b.Fields).Where(f => trace.Contains(f.Id)).Select(f => f.Key).ToList());
            }
            if (source.Incoming.Count > 0 && await plans.AnyDeletedReferrerAsync(source.Incoming, rows.Select(r => r.Id).ToList(), c.AllIds, ct)) return true;
            foreach (var row in rows)
            {
                var values = RecordValueProcessor.Parse(row.ValuesJson);
                foreach (var (_, parent) in RollupRecalc.CollectParents(source.Module, values, null, source.Rollups))
                    if (!c.AllIds.Contains(parent) && await records.GetAsync(parent, ct) is not null) return true;
                if (source.Trace.Any(key => values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v && !c.AllIds.Contains(v.GetInt64()))) return true;
            }
        }
        return false;
    }

    private sealed record SourceLinks(Module Module, List<long> Incoming, IReadOnlyList<(Module Parent, Field Rollup, Field Source)> Rollups, List<string> Trace);

    private List<TraceTotalSource>? _traces;
    private readonly Dictionary<long, SourceLinks> _sources = [];

    /// <summary>人建的任務，或規則建的任務有人改過、留言、加了參與者或子任務。</summary>
    private async Task<bool> HandledAsync(TaskItem task, CancellationToken ct) =>
        task.CreatedBy is not null || task.RuleId is null || task.ModifiedBy is not null || task.AssigneeOverridden || task.DueOverridden
        || task.Participants.Any(p => p.Reason != TaskParticipantReason.Assignee)
        || await tasks.CountChildrenAsync(task.Id, ct) > 0
        || (await tasks.ListCommentsAsync(task.Id, ct)).Any(c => c.Kind == TaskCommentKind.Comment || c.AuthorUserId is not null);
}

/// <summary>單據的明細與子表逐層：live 是目前的（追蹤中），all 是 Id、另含已刪除的（軟刪除不清索引）。</summary>
internal static class PlanDetails
{
    public static async Task CollectAsync(Module parent, IReadOnlyCollection<long> parentIds, IModuleRepository modules, IRecordRepository records,
        Dictionary<long, Record> live, ISet<long> all, CancellationToken ct)
    {
        foreach (var (child, field) in await modules.ListDetailModulesAsync(parent.Key, ct))
        {
            var ids = new HashSet<long>();
            foreach (var parentId in parentIds)
            {
                var key = parentId.ToString(CultureInfo.InvariantCulture);
                ids.UnionWith(await records.ListDetailRowIdsAsync(field.Id, key, ct));
                foreach (var r in (await records.ListByRefAsync(field.Id, key, ct)).Where(r => r.ModuleId == child.Id)) live[r.Id] = r;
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
