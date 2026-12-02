using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class TraceTotalRepository(DynamicDbContext db) : ITraceTotalRepository
{
    public Task<List<TraceTotalSource>> ListSourcesAsync(CancellationToken ct) =>
        db.Set<TraceTotalSource>().AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);

    public Task<List<TraceTotalSource>> ListSourcesOfAsync(long appId, string integrationCode, CancellationToken ct) =>
        db.Set<TraceTotalSource>().Where(s => s.AppId == appId && s.IntegrationCode == integrationCode).OrderBy(s => s.Id).ToListAsync(ct);

    public Task<List<TraceTotalSource>> ListSourcesTouchingAsync(
        IReadOnlyCollection<long> fieldIds, IReadOnlyCollection<long> moduleIds, CancellationToken ct) =>
        db.Set<TraceTotalSource>()
            .Where(s => fieldIds.Contains(s.TargetFieldId) || fieldIds.Contains(s.TraceFieldId) || fieldIds.Contains(s.SumFieldId)
                        || moduleIds.Contains(s.TargetModuleId) || moduleIds.Contains(s.SourceModuleId) || moduleIds.Contains(s.StateModuleId))
            .OrderBy(s => s.Id).ToListAsync(ct);

    public void AddSource(TraceTotalSource source) => db.Set<TraceTotalSource>().Add(source);

    public void RemoveSource(TraceTotalSource source) => db.Set<TraceTotalSource>().Remove(source);

    public Task<List<TraceTotalBaseline>> ListBaselinesAsync(
        IReadOnlyCollection<long> recordIds, IReadOnlyCollection<long> fieldIds, CancellationToken ct) =>
        db.Set<TraceTotalBaseline>().Where(b => recordIds.Contains(b.RecordId) && fieldIds.Contains(b.FieldId)).ToListAsync(ct);

    public void AddBaseline(TraceTotalBaseline baseline) => db.Set<TraceTotalBaseline>().Add(baseline);

    public async Task RemoveBaselinesOfFieldsAsync(IReadOnlyCollection<long> fieldIds, CancellationToken ct)
    {
        var rows = await db.Set<TraceTotalBaseline>().Where(b => fieldIds.Contains(b.FieldId)).ToListAsync(ct);
        db.Set<TraceTotalBaseline>().RemoveRange(rows);
    }
}
