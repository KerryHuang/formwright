using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class RecordHistoryRepository(DynamicDbContext db) : IRecordHistoryRepository
{
    public void Add(RecordHistory h) => db.Set<RecordHistory>().Add(h);

    public async Task<(IReadOnlyList<RecordHistory> Items, int Total)> QueryAsync(
        IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long> hiddenFieldIds, int page, int size, CancellationToken ct)
    {
        var query = db.Set<RecordHistory>().AsNoTracking().Where(h => recordIds.Contains(h.RecordId)
            && (h.FieldId == null || !hiddenFieldIds.Contains(h.FieldId.Value)));
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(h => h.ChangedTime).ThenByDescending(h => h.Id)
            .Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return (items, total);
    }

    public async Task<Dictionary<long, DateTime>> LastChangedAsync(IReadOnlyCollection<long> recordIds, long fieldId, CancellationToken ct)
    {
        var result = new Dictionary<long, DateTime>();
        // 分批：IN 清單不無限長
        foreach (var chunk in recordIds.Distinct().Chunk(500))
        {
            var rows = await db.Set<RecordHistory>().AsNoTracking()
                .Where(h => chunk.Contains(h.RecordId) && h.FieldId == fieldId)
                .GroupBy(h => h.RecordId).Select(g => new { g.Key, Last = g.Max(h => h.ChangedTime) }).ToListAsync(ct);
            foreach (var r in rows) result[r.Key] = r.Last;
        }
        return result;
    }
}
