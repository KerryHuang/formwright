using Dapper;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Dialects;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class RecordPurgeRepository(DynamicDbContext db, ISqlDialect dialect) : IRecordPurgeRepository
{
    public async Task<IReadOnlyList<long>> ListBatchModulesAsync(CancellationToken ct) =>
        await db.Set<RecordDeleteBatch>().Where(b => b.PurgeDueUtc == null).Select(b => b.ModuleId).Distinct().ToListAsync(ct);

    public async Task<IReadOnlyList<PurgeCandidate>> ListDueAsync(
        IReadOnlyDictionary<long, DateTime> deletedBefore, DateTime nowUtc, int take, CancellationToken ct)
    {
        var batches = db.Set<RecordDeleteBatch>().AsNoTracking();
        var due = await Oldest(batches.Where(b => b.PurgeDueUtc != null && b.PurgeDueUtc <= nowUtc));
        foreach (var (moduleId, before) in deletedBefore)
            due.AddRange(await Oldest(batches.Where(b => b.PurgeDueUtc == null && b.ModuleId == moduleId && b.DeletedUtc <= before)));
        return due.OrderBy(b => b.DeletedUtc).ThenBy(b => b.Id).Take(take).Select(b => new PurgeCandidate(b.Id, b.RowVersion)).ToList();

        Task<List<RecordDeleteBatch>> Oldest(IQueryable<RecordDeleteBatch> query) =>
            query.OrderBy(b => b.DeletedUtc).ThenBy(b => b.Id).Take(take).ToListAsync(ct);
    }

    public async Task<RecordDeleteBatch?> ClaimAsync(PurgeCandidate candidate, CancellationToken ct)
    {
        var version = Guid.NewGuid().ToString();
        var claimed = await db.Set<RecordDeleteBatch>().Where(b => b.Id == candidate.BatchId && b.RowVersion == candidate.RowVersion)
            .ExecuteUpdateAsync(s => s.SetProperty(b => b.RowVersion, version), ct);
        return claimed == 1 ? await db.Set<RecordDeleteBatch>().AsNoTracking().SingleAsync(b => b.Id == candidate.BatchId, ct) : null;
    }

    public async Task<PurgeMembers?> MembersAsync(long batchId, CancellationToken ct)
    {
        var rows = await db.Set<Record>().AsNoTracking().Where(r => r.DeleteBatchId == batchId).Select(r => new { r.Id, r.ModuleId, r.DeleteFlag }).ToListAsync(ct);
        return rows.Any(r => !r.DeleteFlag) ? null : new PurgeMembers(rows.GroupBy(r => r.ModuleId).ToDictionary(g => g.Key, g => g.Select(r => r.Id).ToList()));
    }

    public async Task<IReadOnlyList<long>> ListRemovedRowsAsync(long moduleId, string parentKey, IReadOnlyCollection<long> parentIds, CancellationToken ct)
    {
        // 鍵會進 SQLite 的 JSON 路徑字串，含引號或反斜線的不是系統產生的欄位鍵
        if (parentKey.Contains('"') || parentKey.Contains('\\')) throw new ArgumentException("欄位鍵含不允許的字元", nameof(parentKey));
        var sql = $"""
            SELECT r."Id" FROM "Dynamic_Record" r
            WHERE r."ModuleId" = @m AND r."DeleteFlag" = {dialect.Bool(true)} AND r."DeleteBatchId" IS NULL AND {dialect.JsonKeyText("r.\"ValuesJson\"", "@k")}
            """;
        var found = new List<long>();
        var connection = db.Database.GetDbConnection();
        var transaction = db.Database.CurrentTransaction?.GetDbTransaction();
        await db.Database.OpenConnectionAsync(ct);
        try
        {
            foreach (var parents in parentIds.Select(id => id.ToString(System.Globalization.CultureInfo.InvariantCulture)).Chunk(500))
            {
                // 逐一列參數：Dapper 對 Npgsql 不展開清單（整個當陣列傳），「IN @清單」在 PostgreSQL 是語法錯誤
                var p = new DynamicParameters();
                p.Add("m", moduleId);
                p.Add("k", parentKey);
                for (var i = 0; i < parents.Length; i++) p.Add($"p{i}", parents[i]);
                var list = string.Join(", ", parents.Select((_, i) => $"@p{i}"));
                found.AddRange(await connection.QueryAsync<long>(new CommandDefinition($"{sql} IN ({list})", p, transaction, cancellationToken: ct)));
            }
        }
        finally
        {
            await db.Database.CloseConnectionAsync();
        }
        return found;
    }

    public async Task<IReadOnlyList<string>> DeleteRecordsAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct)
    {
        var ids = recordIds.ToList();
        var records = db.Set<Record>();
        // 任務（含子任務）：留言、參與者、附件的 Cascade 不靠 SQLite 外鍵設定，依序明確刪除（順序同 DeletionRepository.PurgeModuleAsync）
        var tasks = await db.Set<TaskItem>().Where(t => t.RecordId != null && ids.Contains(t.RecordId.Value)).Select(t => t.Id).ToListAsync(ct);
        tasks = tasks.Union(await db.Set<TaskItem>().Where(t => t.ParentTaskId != null && tasks.Contains(t.ParentTaskId.Value)).Select(t => t.Id).ToListAsync(ct)).ToList();
        var comments = db.Set<TaskComment>().Where(c => tasks.Contains(c.TaskId)).Select(c => c.Id);
        var files = await db.Set<TaskCommentAttachment>().Where(a => comments.Contains(a.CommentId)).Select(a => a.StorageKey).ToListAsync(ct);
        await NotificationsAsync("task", tasks, ct);
        await db.Set<TaskCommentAttachment>().Where(a => comments.Contains(a.CommentId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskComment>().Where(c => tasks.Contains(c.TaskId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskParticipant>().Where(p => tasks.Contains(p.TaskId)).ExecuteDeleteAsync(ct);
        await db.Set<TaskItem>().Where(t => tasks.Contains(t.Id)).ExecuteDeleteAsync(ct);
        await db.Set<TaskRuleRun>().Where(r => ids.Contains(r.RecordId)).ExecuteDeleteAsync(ct);

        var approvals = await db.Set<ApprovalInstance>().Where(i => ids.Contains(i.RecordId)).Select(i => i.Id).ToListAsync(ct);
        await NotificationsAsync("approval", approvals, ct);
        await db.Set<ApprovalAction>().Where(a => approvals.Contains(a.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalTask>().Where(t => approvals.Contains(t.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalStageRun>().Where(s => approvals.Contains(s.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalInstanceFlow>().Where(f => approvals.Contains(f.InstanceId)).ExecuteDeleteAsync(ct);
        await db.Set<ApprovalInstance>().Where(i => approvals.Contains(i.Id)).ExecuteDeleteAsync(ct);

        await NotificationsAsync("amendment", await db.Set<RecordAmendment>().Where(a => ids.Contains(a.RecordId)).Select(a => a.Id).ToListAsync(ct), ct);
        await db.Set<RecordAmendment>().Where(a => ids.Contains(a.RecordId)).ExecuteDeleteAsync(ct);
        await db.Set<TraceTotalBaseline>().Where(b => ids.Contains(b.RecordId)).ExecuteDeleteAsync(ct);
        await PlanEvidence.LoseReferrersAsync(db, db.Set<RecordIndex>().Where(i => ids.Contains(i.RecordId)), ct);
        // 執行紀錄留著產出單據的標題快照，單據清掉時一起清
        await db.Set<PlanOutput>().Where(o => ids.Contains(o.RunRecordId) || ids.Contains(o.OutputRecordId)).ExecuteDeleteAsync(ct);
        // 事實與沖銷關係只有編號：另一端還在就保留，刪掉會解開來源的已記帳鎖、讓同一個事件或沖銷可以再做一次（D-23）
        await db.Set<EventFact>().Where(f =>
            ids.Contains(f.SourceRecordId) && (ids.Contains(f.TargetRecordId) || !records.Any(r => r.Id == f.TargetRecordId))
            || ids.Contains(f.TargetRecordId) && !records.Any(r => r.Id == f.SourceRecordId)).ExecuteDeleteAsync(ct);
        await db.Set<LedgerReversal>().Where(l =>
            ids.Contains(l.OriginalRecordId) && (ids.Contains(l.ReversalRecordId) || !records.Any(r => r.Id == l.ReversalRecordId))
            || ids.Contains(l.ReversalRecordId) && !records.Any(r => r.Id == l.OriginalRecordId)).ExecuteDeleteAsync(ct);

        await db.Set<RecordHistory>().Where(h => ids.Contains(h.RecordId)).ExecuteDeleteAsync(ct);
        await db.Set<RecordIndex>().Where(i => ids.Contains(i.RecordId)).ExecuteDeleteAsync(ct);
        await db.Set<Record>().Where(r => ids.Contains(r.Id)).ExecuteDeleteAsync(ct);
        return files;
    }

    public Task DeleteBatchAsync(long batchId, CancellationToken ct) => db.Set<RecordDeleteBatch>().Where(b => b.Id == batchId).ExecuteDeleteAsync(ct);

    public async Task SetPurgeDueAsync(long moduleId, int retentionDays, CancellationToken ct)
    {
        foreach (var batch in await db.Set<RecordDeleteBatch>().Where(b => b.ModuleId == moduleId && b.PurgeDueUtc == null).ToListAsync(ct))
            batch.PurgeDueUtc = batch.DeletedUtc.AddDays(retentionDays);
    }

    private Task NotificationsAsync(string sourceType, List<long> sourceIds, CancellationToken ct) =>
        db.Set<Notification>().Where(n => n.SourceType == sourceType && n.SourceId != null && sourceIds.Contains(n.SourceId.Value)).ExecuteDeleteAsync(ct);
}
