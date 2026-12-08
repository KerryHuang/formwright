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
        if (existing is not null)
        {
            db.Entry(existing).CurrentValues.SetValues(run);
            await db.SaveChangesAsync(ct);
            return;
        }
        db.Set<DataFeedRun>().Add(run);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException)
        {
            // 第一次寫入撞主鍵（別的執行剛好先補了這一列；正常有執行鎖不會發生）：改成覆寫那一列
            db.Entry(run).State = EntityState.Detached;
            var other = await db.Set<DataFeedRun>().FirstOrDefaultAsync(r => r.FeedKey == run.FeedKey, ct) ?? throw new InvalidOperationException("執行狀態寫入失敗");
            db.Entry(other).CurrentValues.SetValues(run);
            await db.SaveChangesAsync(ct);
        }
    }

    public Task DeleteByAppAsync(string appKey, CancellationToken ct)
    {
        var prefix = appKey + ".";
        return db.Set<DataFeedRun>().Where(r => r.FeedKey.StartsWith(prefix)).ExecuteDeleteAsync(ct);
    }
}
