using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Query;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Persistence.Repositories.Dynamic;

/// <summary>
/// 記錄讀取快照：沿用報表的 <see cref="IReportSqlSnapshot"/>（SQLite 是 WAL 下延遲開始的交易，PostgreSQL 是
/// REPEATABLE READ READ ONLY、不經寫入閘門），交易掛在同一個 DbContext 上，<see cref="RecordRepository"/> 的命令自動帶入。
/// 時間上限沿用報表 SQL 的上限（<see cref="ReportOptions.SqlTimeoutSeconds"/>）。
/// 被中斷時（SQLite 的 SQLITE_INTERRUPT、PostgreSQL 的 57014，<see cref="IDatabaseErrors.IsQueryCanceled"/>）：請求已取消就丟
/// <see cref="OperationCanceledException"/>，否則是逾時，丟 <see cref="RecordReadTimeoutException"/> 讓呼叫端回使用者可處理的錯誤（不是一般 500）。
/// </summary>
public sealed class RecordReadSnapshot(
    DynamicDbContext db, IReportSqlSnapshot snapshot, ReportOptions options, IDatabaseErrors errors, ILogger<RecordReadSnapshot> logger)
    : IRecordReadSnapshot
{
    public async Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken ct)
    {
        var done = false;
        T result = default!;
        string? reason;
        try
        {
            reason = await snapshot.RunAsync(db, TimeSpan.FromSeconds(options.SqlTimeoutSeconds), async (_, _) =>
            {
                result = await body();
                done = true;
                return null;
            }, ct);
        }
        catch (Exception e) when (errors.IsQueryCanceled(e))
        {
            // 請求取消也會讓 SQLite 的 progress handler 以 SQLITE_INTERRUPT 中斷：先認取消，再認逾時
            ct.ThrowIfCancellationRequested();
            logger.LogWarning("記錄讀取快照超過時間上限 {Seconds} 秒，已中斷", options.SqlTimeoutSeconds);
            throw new RecordReadTimeoutException(e);
        }
        // 快照放棄（例如 SQLite 找不到指定的索引）時沒有結果可回，不能當成空結果
        if (reason is not null || !done) throw new InvalidOperationException($"讀取快照沒有完成：{reason}");
        return result;
    }
}
