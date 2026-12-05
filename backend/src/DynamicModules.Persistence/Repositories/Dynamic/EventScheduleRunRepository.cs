using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class EventScheduleRunRepository(DynamicDbContext db) : IEventScheduleRunRepository
{
    public Task<EventScheduleRun?> GetAsync(string eventKey, CancellationToken ct) =>
        db.Set<EventScheduleRun>().AsNoTracking().FirstOrDefaultAsync(r => r.EventKey == eventKey, ct);

    public async Task SaveAsync(EventScheduleRun run, CancellationToken ct)
    {
        var existing = await db.Set<EventScheduleRun>().FirstOrDefaultAsync(r => r.EventKey == run.EventKey, ct);
        if (existing is null) db.Set<EventScheduleRun>().Add(run);
        else db.Entry(existing).CurrentValues.SetValues(run);
        await db.SaveChangesAsync(ct);
    }
}
