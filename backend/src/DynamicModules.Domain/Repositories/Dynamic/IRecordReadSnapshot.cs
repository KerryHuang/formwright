namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>
/// 一致讀取快照：<c>body</c> 裡經同一個請求範圍的 repository 下的讀取，都看到同一個時間點的資料，且不取寫入鎖。
/// 看板分頁用它讓欄版本、總數、卡片在同一份資料上算出來（階段 5 設計 §6.10 第 5 點）。
/// <para>
/// 前提：呼叫時沒有外層交易。SQLite 與 PostgreSQL 在已有外層交易時都直接沿用它，不另開快照；PostgreSQL 沿用外層的隔離等級，
/// 在 READ COMMITTED 下 <c>body</c> 的各條 SQL 之間沒有跨 SQL 的一致快照（每條陳述式各看各的）。
/// 現行入口（看板第一屏與欄分頁）沒有外層交易；之後有入口要在交易裡呼叫，要自己確認外層的隔離等級夠用。
/// </para>
/// <para>
/// 查詢超過時間上限被中斷時丟 <c>RecordReadTimeoutException</c>（Application），請求取消則丟 <see cref="OperationCanceledException"/>。
/// </para>
/// </summary>
public interface IRecordReadSnapshot
{
    Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken ct);
}
