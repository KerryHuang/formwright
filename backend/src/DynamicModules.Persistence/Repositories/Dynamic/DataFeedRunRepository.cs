using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class DataFeedRunRepository(DynamicDbContext db) : IDataFeedRunRepository
{
    public Task<List<DataFeedRun>> ListAsync(CancellationToken ct) =>
        db.Set<DataFeedRun>().AsNoTracking().OrderBy(r => r.FeedKey).ToListAsync(ct);

    public Task<DataFeedRun?> GetAsync(string feedKey, CancellationToken ct) =>
        db.Set<DataFeedRun>().AsNoTracking().FirstOrDefaultAsync(r => r.FeedKey == feedKey, ct);

    public async Task SaveAsync(DataFeedRun run, CancellationToken ct)
    {
        var existing = await db.Set<DataFeedRun>().FirstOrDefaultAsync(r => r.FeedKey == run.FeedKey, ct);
        if (existing is null) db.Set<DataFeedRun>().Add(run);
        else db.Entry(existing).CurrentValues.SetValues(run);
        await db.SaveChangesAsync(ct);
    }
}
