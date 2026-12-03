using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class RecordAmendmentRepository(DynamicDbContext db) : IRecordAmendmentRepository
{
    public Task<RecordAmendment?> GetOpenAsync(long recordId, CancellationToken ct) =>
        db.Set<RecordAmendment>().FirstOrDefaultAsync(a => a.RecordId == recordId && a.ClosedTime == null, ct);

    public Task<int> CountAsync(long recordId, CancellationToken ct) =>
        db.Set<RecordAmendment>().CountAsync(a => a.RecordId == recordId, ct);

    public Task<List<RecordAmendment>> ListAsync(long recordId, CancellationToken ct) =>
        db.Set<RecordAmendment>().AsNoTracking().Where(a => a.RecordId == recordId).OrderBy(a => a.Seq).ToListAsync(ct);

    public async Task<Dictionary<long, int>> SeqByIdsAsync(IReadOnlyCollection<long> amendmentIds, CancellationToken ct) =>
        amendmentIds.Count == 0 ? []
        : await db.Set<RecordAmendment>().AsNoTracking().Where(a => amendmentIds.Contains(a.Id)).ToDictionaryAsync(a => a.Id, a => a.Seq, ct);

    public void Add(RecordAmendment a) => db.Set<RecordAmendment>().Add(a);
}
