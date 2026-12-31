using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Dialects;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class RecordDeleteBatchRepository(DynamicDbContext db, ISqlDialect dialect) : IRecordDeleteBatchRepository
{
    public void Add(RecordDeleteBatch batch) => db.Set<RecordDeleteBatch>().Add(batch);

    public Task<RecordDeleteBatch?> GetAsync(long id, CancellationToken ct) =>
        db.Set<RecordDeleteBatch>().FirstOrDefaultAsync(b => b.Id == id, ct);

    public async Task<(IReadOnlyList<DeletedBatchRow> Items, int Total)> ListAsync(
        long moduleId, DateTime deletedAfterUtc, RecordScope scope, int page, int size, CancellationToken ct)
    {
        var roots = db.Set<Record>().AsNoTracking().Where(r => r.ModuleId == moduleId && r.DeleteFlag).WhereInScope(db, dialect, scope);
        var query = db.Set<RecordDeleteBatch>().AsNoTracking()
            .Where(b => b.ModuleId == moduleId && b.Origin == RecordDeleteBatch.UserOrigin && b.ReversedUtc == null && b.RestoredUtc == null
                        && b.DeletedUtc > deletedAfterUtc)
            .Join(roots, b => b.RootRecordId, r => r.Id, (b, r) => new { b, r })
            .Where(x => x.r.DeleteBatchId == x.b.Id);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(x => x.b.DeletedUtc).ThenByDescending(x => x.b.Id)
            .Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return (items.Select(x => new DeletedBatchRow(x.b, x.r)).ToList(), total);
    }

    public Task<bool> InScopeAsync(Record record, RecordScope scope, CancellationToken ct) =>
        db.Set<Record>().AsNoTracking().Where(r => r.Id == record.Id && r.ModuleId == record.ModuleId).WhereInScope(db, dialect, scope).AnyAsync(ct);

    public Task<List<Record>> ListMembersAsync(long batchId, CancellationToken ct) =>
        db.Set<Record>().Where(r => r.DeleteBatchId == batchId).OrderBy(r => r.Id).ToListAsync(ct);

    public async Task<(RecordDeleteBatch? Batch, IReadOnlyList<long> MemberIds)> ReadCurrentAsync(long id, CancellationToken ct)
    {
        // 先成員、後批次：兩次查詢之間才發生的變更，一定反映在批次的版本上
        var members = await db.Set<Record>().AsNoTracking().Where(r => r.DeleteBatchId == id).OrderBy(r => r.Id).Select(r => r.Id).ToListAsync(ct);
        return (await db.Set<RecordDeleteBatch>().AsNoTracking().FirstOrDefaultAsync(b => b.Id == id, ct), members);
    }

    public Task<List<Record>> ListAnyAsync(IReadOnlyCollection<long> recordIds, CancellationToken ct) =>
        db.Set<Record>().AsNoTracking().Where(r => recordIds.Contains(r.Id)).ToListAsync(ct);

    public async Task<RecordDeleteBatch?> FindOpenByRecordAsync(long recordId, CancellationToken ct)
    {
        var batchId = await db.Set<Record>().AsNoTracking().Where(r => r.Id == recordId && r.DeleteFlag).Select(r => r.DeleteBatchId).FirstOrDefaultAsync(ct);
        return batchId is { } id ? await db.Set<RecordDeleteBatch>().FirstOrDefaultAsync(b => b.Id == id && b.RestoredUtc == null, ct) : null;
    }
}
