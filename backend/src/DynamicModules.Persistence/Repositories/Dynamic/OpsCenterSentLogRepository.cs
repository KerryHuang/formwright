using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

/// <summary><see cref="IOpsCenterSentLogRepository"/>：兩種資料庫同一份 LINQ。</summary>
public class OpsCenterSentLogRepository(DynamicDbContext db) : IOpsCenterSentLogRepository
{
    private IQueryable<OpsCenterSentLog> Rows => db.Set<OpsCenterSentLog>();

    public void Add(OpsCenterSentLog row) => db.Set<OpsCenterSentLog>().Add(row);

    public Task<OpsCenterSentLog?> GetTrackedAsync(long id, CancellationToken ct) => Rows.FirstOrDefaultAsync(x => x.Id == id, ct);

    public Task<OpsCenterSentLog?> GetAsync(long id, CancellationToken ct) => Rows.AsNoTracking().FirstOrDefaultAsync(x => x.Id == id, ct);

    public Task<List<OpsCenterSentLog>> ListAsync(long? beforeId, int take, CancellationToken ct) =>
        Summaries(Rows.AsNoTracking().Where(x => beforeId == null || x.Id < beforeId).OrderByDescending(x => x.Id).Take(take)).ToListAsync(ct);

    public Task<OpsCenterSentLog?> LatestAsync(string kind, CancellationToken ct) =>
        Summaries(Rows.AsNoTracking().Where(x => x.Kind == kind).OrderByDescending(x => x.Id).Take(1)).FirstOrDefaultAsync(ct);

    public async Task<int> PurgeBatchAsync(DateTime cutoffUtc, int batchSize, CancellationToken ct)
    {
        var upper = await Rows.Where(x => x.SentUtc < cutoffUtc).OrderBy(x => x.Id).Take(batchSize).Select(x => (long?)x.Id).MaxAsync(ct);
        if (upper is not { } max) return 0;
        return await Rows.Where(x => x.SentUtc < cutoffUtc && x.Id <= max).ExecuteDeleteAsync(ct);
    }

    /// <summary>不讀原文（清單一頁 50 筆，原文最多數十 KB）。</summary>
    private static IQueryable<OpsCenterSentLog> Summaries(IQueryable<OpsCenterSentLog> q) => q.Select(x => new OpsCenterSentLog
    {
        Id = x.Id, SentUtc = x.SentUtc, Kind = x.Kind, Endpoint = x.Endpoint, ItemCount = x.ItemCount, HttpStatus = x.HttpStatus,
        ResultCode = x.ResultCode, ResponseSummary = x.ResponseSummary, DurationMs = x.DurationMs,
    });
}
