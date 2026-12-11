using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Query;

namespace DynamicModules.Persistence.Repositories.Dynamic;

/// <summary>
/// 記錄讀取快照：沿用報表的 <see cref="IReportSqlSnapshot"/>（SQLite 是 WAL 下延遲開始的交易，PostgreSQL 是
/// REPEATABLE READ READ ONLY、不經寫入閘門），交易掛在同一個 DbContext 上，<see cref="RecordRepository"/> 的命令自動帶入。
/// 時間上限沿用報表 SQL 的上限（<see cref="ReportOptions.SqlTimeoutSeconds"/>），逾時的例外照常往外丟。
/// </summary>
public sealed class RecordReadSnapshot(DynamicDbContext db, IReportSqlSnapshot snapshot, ReportOptions options) : IRecordReadSnapshot
{
    public async Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken ct)
    {
        var done = false;
        T result = default!;
        var reason = await snapshot.RunAsync(db, TimeSpan.FromSeconds(options.SqlTimeoutSeconds), async (_, _) =>
        {
            result = await body();
            done = true;
            return null;
        }, ct);
        // 快照放棄（例如 SQLite 找不到指定的索引）時沒有結果可回，不能當成空結果
        if (reason is not null || !done) throw new InvalidOperationException($"讀取快照沒有完成：{reason}");
        return result;
    }
}
