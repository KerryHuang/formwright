using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Postgres;

/// <summary>
/// 鎖定組列的列鎖（s3b 設計 §4.5、D-06）：寫入後盾 <c>FOR SHARE</c>、鎖定與解鎖 <c>FOR UPDATE</c>。正式環境另有全庫寫入鎖（已序列化），
/// 這道是無鎖模式（<see cref="PostgresWriteSettings.Unserialized"/>）與日後放寬序列化時的保證：鎖定與寫入兩者之一先提交、另一個看到結果。
/// 只鎖列、不讀值；呼叫端之後在同一交易內用 Read Committed 重新讀，拿到的是取鎖後的最新提交值。
/// </summary>
public sealed class PostgresPeriodLockRowLocks(DynamicDbContext db) : IPeriodLockRowLocks
{
    public async Task ShareAsync(IReadOnlyCollection<long> groupIds, CancellationToken ct)
    {
        if (groupIds.Count == 0) return;
        var ids = groupIds.Distinct().OrderBy(x => x).ToArray();
        await db.Database.ExecuteSqlRawAsync(
            "SELECT 1 FROM \"Dynamic_PeriodLockGroup\" WHERE \"Id\" = ANY({0}) ORDER BY \"Id\" FOR SHARE", [ids], ct);
    }

    public Task ExclusiveAsync(long groupId, CancellationToken ct) =>
        db.Database.ExecuteSqlRawAsync("SELECT 1 FROM \"Dynamic_PeriodLockGroup\" WHERE \"Id\" = {0} FOR UPDATE", [groupId], ct);
}
