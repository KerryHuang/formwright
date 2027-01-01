using System.Globalization;
using System.Text.Json;
using Dapper;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence.Dynamic.Dialects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class PlanRepository(DynamicDbContext db, ISqlDialect dialect, IDatabaseErrors errors) : IPlanRepository
{
    private const int BatchSize = 500;

    public Task<List<PlanSetting>> ListSettingsAsync(CancellationToken ct) =>
        db.Set<PlanSetting>().AsNoTracking().OrderBy(x => x.PlanKey).ToListAsync(ct);

    public async Task<PlanSetting?> GetSettingAsync(string planKey, CancellationToken ct)
    {
        if (await db.Set<PlanSetting>().FirstOrDefaultAsync(x => x.PlanKey == planKey, ct) is not { } setting) return null;
        if (db.Entry(setting).State == EntityState.Unchanged) await db.Entry(setting).ReloadAsync(ct);
        return setting;
    }

    public void AddSetting(PlanSetting setting) => db.Set<PlanSetting>().Add(setting);

    public void AddOutputs(IEnumerable<PlanOutput> outputs) => db.Set<PlanOutput>().AddRange(outputs);

    public async Task<List<PlanOutput>> ListByRunsAsync(IReadOnlyCollection<long> runRecordIds, CancellationToken ct)
    {
        var result = new List<PlanOutput>();
        foreach (var ids in runRecordIds.Distinct().Chunk(BatchSize))
            result.AddRange(await db.Set<PlanOutput>().AsNoTracking().Where(x => ids.Contains(x.RunRecordId)).ToListAsync(ct));
        return result.OrderBy(x => x.Id).ToList();
    }

    public Task<PlanOutput?> FindByOutputAsync(long outputRecordId, CancellationToken ct) =>
        db.Set<PlanOutput>().AsNoTracking().FirstOrDefaultAsync(x => x.OutputRecordId == outputRecordId, ct);

    public Task<List<PlanOutput>> ListLiveByPlanAsync(string planKey, CancellationToken ct) =>
        db.Set<PlanOutput>().AsNoTracking().Where(x => x.PlanKey == planKey && db.Set<Record>().Any(r => r.Id == x.OutputRecordId && !r.DeleteFlag))
            .OrderBy(x => x.Id).ToListAsync(ct);

    public async Task<ILookup<long, string>> ListTraceAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct)
    {
        var lines = new List<(long Record, string Line)>();
        void Add(long record, params object?[] parts) => lines.Add((record, JsonSerializer.Serialize(parts)));
        foreach (var ids in recordIds.Distinct().Order().Chunk(BatchSize))
        {
            foreach (var r in await db.Set<Record>().AsNoTracking().Where(r => ids.Contains(r.Id)).OrderBy(r => r.Id).ToListAsync(ct))
                Add(r.Id, "record", r.ModuleId, r.RowVersion, r.DeleteFlag, r.DeleteBatchId, r.OwnerUserId, r.Title, r.HostKey, r.ModifiedUserId, r.ModifiedTime?.Ticks, r.ValuesJson);
            foreach (var h in await db.Set<RecordHistory>().AsNoTracking().Where(h => ids.Contains(h.RecordId)).GroupBy(h => h.RecordId)
                         .Select(g => new { g.Key, Count = g.Count(), Max = g.Max(h => h.Id) }).ToListAsync(ct))
                Add(h.Key, "history", h.Count, h.Max);
            foreach (var run in await db.Set<TaskRuleRun>().AsNoTracking().Where(x => ids.Contains(x.RecordId)).OrderBy(x => x.RuleId).ThenBy(x => x.Occurrence).ToListAsync(ct))
                Add(run.RecordId, "rule", run.RuleId, run.Occurrence);
            var owners = new Dictionary<long, long>();
            foreach (var t in await TasksAsync(t => t.RecordId != null && ids.Contains(t.RecordId.Value), ct)) Task(owners[t.Id] = t.RecordId!.Value, t);
            // 子任務自己不掛記錄
            foreach (var parents in owners.Keys.ToList().Chunk(BatchSize))
                foreach (var t in (await TasksAsync(t => t.ParentTaskId != null && parents.Contains(t.ParentTaskId.Value), ct)).Where(t => !owners.ContainsKey(t.Id))) Task(owners[t.ParentTaskId!.Value], t);
        }
        return lines.ToLookup(x => x.Record, x => x.Line);

        void Task(long record, TaskItem t)
        {
            Add(record, "task", t.Id, t.ParentTaskId, t.Title, t.Description, t.AssigneeUserId, t.DueDate?.DayNumber, t.StartDate?.DayNumber, (int)t.Status, t.RuleId, t.RuleOccurrence, t.RuleTaskCode,
                t.DueOverridden, t.AssigneeOverridden, t.CancelledByRule, t.CancelledByParent, t.CreatedBy, t.ModifiedBy, t.ModifiedTime?.Ticks, t.CompletedTime?.Ticks);
            foreach (var p in t.Participants.OrderBy(p => p.UserId, StringComparer.Ordinal).ThenBy(p => p.Reason)) Add(record, "participant", t.Id, p.UserId, (int)p.Reason);
            foreach (var c in t.Comments.OrderBy(c => c.Id))
                Add(record, "comment", t.Id, c.Id, (int)c.Kind, c.AuthorUserId, c.Body, c.SystemEvent, c.Withdrawn, string.Join(",", c.Attachments.Select(a => a.Id).Order()));
        }
    }

    private Task<List<TaskItem>> TasksAsync(System.Linq.Expressions.Expression<Func<TaskItem, bool>> where, CancellationToken ct) =>
        db.Set<TaskItem>().AsNoTracking().Include(t => t.Participants).Include(t => t.Comments).ThenInclude(c => c.Attachments).AsSplitQuery().Where(where).OrderBy(t => t.Id).ToListAsync(ct);

    public async Task<HashSet<long>> ListMarkedAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct)
    {
        var result = new HashSet<long>();
        foreach (var ids in recordIds.Distinct().Chunk(BatchSize))
        {
            result.UnionWith(await db.Set<ApprovalInstance>().Where(i => ids.Contains(i.RecordId)).Select(i => i.RecordId).ToListAsync(ct));
            result.UnionWith(await db.Set<RecordAmendment>().Where(a => ids.Contains(a.RecordId)).Select(a => a.RecordId).ToListAsync(ct));
            result.UnionWith(await db.Set<EventFact>().Where(f => ids.Contains(f.SourceRecordId)).Select(f => f.SourceRecordId).ToListAsync(ct));
            result.UnionWith(await db.Set<EventFact>().Where(f => ids.Contains(f.TargetRecordId)).Select(f => f.TargetRecordId).ToListAsync(ct));
            result.UnionWith(await db.Set<LedgerReversal>().Where(l => ids.Contains(l.OriginalRecordId)).Select(l => l.OriginalRecordId).ToListAsync(ct));
            result.UnionWith(await db.Set<LedgerReversal>().Where(l => ids.Contains(l.ReversalRecordId)).Select(l => l.ReversalRecordId).ToListAsync(ct));
        }
        return result;
    }

    public async Task<List<PlanReferrerField>> ListReferrerFieldsAsync(string moduleKey, CancellationToken ct) =>
        (await db.Set<Field>().AsNoTracking().Where(f => f.Type == FieldType.Reference).ToListAsync(ct))
        .Where(f => f.Config.RefTarget is { Kind: ReferenceTarget.ModuleKind } t && t.Key == moduleKey)
        .Select(f => new PlanReferrerField(f.Id, f.ModuleId, f.Key, f.Status == FieldStatus.Active)).ToList();

    public async Task<bool> AnyReferrerAsync(
        IReadOnlyCollection<PlanReferrerField> fields, IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long> exceptIds, CancellationToken ct)
    {
        var (indexed, own) = (fields.Where(f => f.Indexed).Select(f => f.FieldId).ToList(), exceptIds.ToHashSet());
        foreach (var ids in recordIds.Distinct().Chunk(BatchSize))
        {
            var keys = ids.Select(id => id.ToString(CultureInfo.InvariantCulture)).ToList();
            var found = await db.Set<RecordIndex>().AsNoTracking().Where(i => indexed.Contains(i.FieldId) && i.RefKey != null && keys.Contains(i.RefKey)).Select(i => i.RecordId).ToListAsync(ct);
            foreach (var f in fields.Where(f => !f.Indexed))
            {
                var p = new DynamicParameters();
                p.Add("m", f.ModuleId);
                p.Add("k", f.Key);
                found.AddRange(await QueryAsync<long>($"SELECT r.\"Id\" FROM \"Dynamic_Record\" r WHERE r.\"ModuleId\" = @m AND {In(dialect.JsonKeyText(Values, "@k"), "r", keys, p)}", p, ct));
            }
            if (found.Any(id => !own.Contains(id))) return true;
        }
        return false;
    }

    private const string Values = "r.\"ValuesJson\"";

    /// <summary>每一列取出「記錄值」與「索引值」兩份：對象、表頭、表頭狀態、數量。外層再判斷是否計入、是否一致。</summary>
    private (string Sql, DynamicParameters Parameters) SourceRows(PlanSourceQuery q)
    {
        var p = new DynamicParameters();
        p.Add("m", q.ModuleId);
        p.Add("s", q.SubjectFieldId);
        p.Add("sk", $"f_{q.SubjectFieldId}");
        p.Add("q", q.QtyFieldId);
        p.Add("qk", $"f_{q.QtyFieldId}");
        p.Add("tk", $"f_{q.StateFieldId}");
        var parent = "NULL AS \"Parent\", NULL AS \"ParentIdx\", r.\"Id\" AS \"HeaderId\", ";
        var joins = "";
        var holder = Values;
        if (q.ParentFieldId is { } parentId)
        {
            p.Add("p", parentId);
            p.Add("pk", $"f_{parentId}");
            p.Add("hm", q.HeaderModuleId);
            var text = dialect.JsonKeyText(Values, "@pk");
            parent = $"{text} AS \"Parent\", pi.\"RefKey\" AS \"ParentIdx\", h.\"Id\" AS \"HeaderId\", ";
            joins = " LEFT JOIN \"Dynamic_RecordIndex\" pi ON pi.\"RecordId\" = r.\"Id\" AND pi.\"FieldId\" = @p AND pi.\"Seq\" = 0"
                + $" LEFT JOIN \"Dynamic_Record\" h ON h.\"Id\" = {dialect.TextToId(text)} AND h.\"ModuleId\" = @hm AND h.\"DeleteFlag\" = {dialect.Bool(false)}";
            holder = "h.\"ValuesJson\"";
        }
        return ("SELECT r.\"Id\" AS \"Id\", "
            + $"NULLIF({dialect.JsonKeyText(Values, "@sk")}, '') AS \"Subject\", si.\"RefKey\" AS \"SubjectIdx\", {parent}"
            + $"{dialect.JsonKeyText(holder, "@tk")} AS \"State\", "
            + $"CASE WHEN {dialect.JsonKeyEmpty(Values, "@qk")} THEN 1 ELSE 0 END AS \"QtyEmpty\", "
            + $"{dialect.JsonKeyScaled(Values, "@qk", q.QtyScale)} AS \"QtyJson\", qi.\"RecordId\" AS \"QtyRow\", qi.\"ScaledValue\" AS \"QtyIdx\" "
            + "FROM \"Dynamic_Record\" r"
            + " LEFT JOIN \"Dynamic_RecordIndex\" si ON si.\"RecordId\" = r.\"Id\" AND si.\"FieldId\" = @s AND si.\"Seq\" = 0"
            + " LEFT JOIN \"Dynamic_RecordIndex\" qi ON qi.\"RecordId\" = r.\"Id\" AND qi.\"FieldId\" = @q AND qi.\"Seq\" = 0"
            + joins + $" WHERE r.\"ModuleId\" = @m AND r.\"DeleteFlag\" = {dialect.Bool(false)}", p);
    }

    /// <summary>選項值的 IN 清單；空清單不成立。</summary>
    private static string In(string column, string prefix, IReadOnlyList<string> values, DynamicParameters p)
    {
        if (values.Count == 0) return "1 = 0";
        for (var i = 0; i < values.Count; i++) p.Add(prefix + i, values[i]);
        return $"{column} IN ({string.Join(", ", values.Select((_, i) => $"@{prefix}{i}"))})";
    }

    public async Task<PlanSourceSums> SumSourceAsync(PlanSourceQuery q, CancellationToken ct)
    {
        var (rows, p) = SourceRows(q);
        var counted = In("t.\"State\"", "st", q.States, p);
        var known = In("t.\"State\"", "kn", q.KnownStates, p);
        var header = q.ParentFieldId is null ? "" : "WHEN t.\"HeaderId\" IS NULL OR t.\"ParentIdx\" IS NULL OR t.\"Parent\" <> t.\"ParentIdx\" THEN 1 ";
        // 對象欄位本來就空白（記錄值與索引都沒有）的列不屬於任何對象，略過；其餘任何一處對不上都算不完整
        var sql = "SELECT t.\"Subject\" AS \"Subject\", "
            + $"CAST(COALESCE(SUM(CASE WHEN {counted} THEN t.\"QtyIdx\" ELSE 0 END), 0) AS BIGINT) AS \"ScaledSum\", "
            + $"CAST(SUM(CASE WHEN {counted} AND t.\"QtyEmpty\" = 1 THEN 1 ELSE 0 END) AS BIGINT) AS \"MissingQty\", "
            + $"CAST(SUM(CASE {header}WHEN t.\"State\" IS NULL OR NOT ({known}) THEN 1 "
            + $"WHEN NOT ({counted}) THEN 0 "
            + "WHEN t.\"Subject\" IS NULL OR t.\"SubjectIdx\" IS NULL OR t.\"Subject\" <> t.\"SubjectIdx\" THEN 1 "
            + "WHEN t.\"QtyEmpty\" = 1 THEN CASE WHEN t.\"QtyRow\" IS NULL THEN 0 ELSE 1 END "
            + "WHEN t.\"QtyJson\" IS NULL OR t.\"QtyIdx\" IS NULL OR t.\"QtyJson\" <> t.\"QtyIdx\" THEN 1 ELSE 0 END) AS BIGINT) AS \"Broken\" "
            + $"FROM ({rows}) t WHERE t.\"Subject\" IS NOT NULL OR t.\"SubjectIdx\" IS NOT NULL GROUP BY t.\"Subject\"";
        var result = await QueryAsync<SumRow>(sql, p, ct);
        return new PlanSourceSums(
            result.Where(r => r.Subject is not null).Select(r => new PlanSourceRow(r.Subject!, r.ScaledSum, r.MissingQty)).ToList(),
            result.Sum(r => r.Broken));
    }

    public async Task<List<long>> ListSourceRowIdsAsync(PlanSourceQuery q, CancellationToken ct)
    {
        var (rows, p) = SourceRows(q);
        return await QueryAsync<long>(
            $"SELECT t.\"Id\" FROM ({rows}) t WHERE t.\"Subject\" IS NOT NULL AND {In("t.\"State\"", "st", q.States, p)} ORDER BY t.\"Id\"", p, ct);
    }

    public async Task<long> CountIndexGapsAsync(long moduleId, IReadOnlyList<long> refFieldIds, long qtyFieldId, int qtyScale, CancellationToken ct)
    {
        var p = new DynamicParameters();
        p.Add("m", moduleId);
        p.Add("q", qtyFieldId);
        p.Add("qk", $"f_{qtyFieldId}");
        var joins = " LEFT JOIN \"Dynamic_RecordIndex\" qi ON qi.\"RecordId\" = r.\"Id\" AND qi.\"FieldId\" = @q AND qi.\"Seq\" = 0";
        var scaled = dialect.JsonKeyScaled(Values, "@qk", qtyScale);
        var gaps = new List<string>
        {
            $"CASE WHEN {dialect.JsonKeyEmpty(Values, "@qk")} THEN qi.\"RecordId\" IS NOT NULL ELSE {scaled} IS NULL OR qi.\"ScaledValue\" IS NULL OR {scaled} <> qi.\"ScaledValue\" END"
        };
        for (var i = 0; i < refFieldIds.Count; i++)
        {
            p.Add($"d{i}", refFieldIds[i]);
            p.Add($"dk{i}", $"f_{refFieldIds[i]}");
            joins += $" LEFT JOIN \"Dynamic_RecordIndex\" d{i} ON d{i}.\"RecordId\" = r.\"Id\" AND d{i}.\"FieldId\" = @d{i} AND d{i}.\"Seq\" = 0";
            gaps.Add($"COALESCE({dialect.JsonKeyText(Values, $"@dk{i}")}, '') <> COALESCE(d{i}.\"RefKey\", '')");
        }
        var sql = $"SELECT COUNT(*) FROM \"Dynamic_Record\" r{joins} WHERE r.\"ModuleId\" = @m AND r.\"DeleteFlag\" = {dialect.Bool(false)} AND ({string.Join(" OR ", gaps)})";
        return (await QueryAsync<long>(sql, p, ct)).Single();
    }

    private async Task<List<T>> QueryAsync<T>(string sql, DynamicParameters parameters, CancellationToken ct)
    {
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            return (await db.Database.GetDbConnection().QueryAsync<T>(
                new CommandDefinition(sql, parameters, db.Database.CurrentTransaction?.GetDbTransaction(), cancellationToken: ct))).AsList();
        }
        catch (System.Data.Common.DbException e) when (errors.IsNumericOverflow(e))
        {
            throw new AggregateOverflowException(e);
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
    }

    private sealed class SumRow
    {
        public string? Subject { get; init; }
        public long ScaledSum { get; init; }
        public long MissingQty { get; init; }
        public long Broken { get; init; }
    }
}
