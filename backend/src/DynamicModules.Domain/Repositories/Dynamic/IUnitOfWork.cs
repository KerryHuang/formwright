namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>SaveChanges；交易由 TransactionBehavior 負責，同一交易內可多次呼叫。</summary>
public interface IUnitOfWork
{
    Task CommitAsync(CancellationToken ct);

    /// <summary>
    /// 清掉追蹤中的實體，還沒存檔的修改一起丟掉（失敗的請求回滾之後、同一個 scope 還要另寫一筆時用；
    /// 長時間共用一個 scope 的批次在兩步之間用）。
    /// </summary>
    void Discard();

    /// <summary>
    /// 沒有未存的修改時清掉追蹤中的實體並回 true；有未存的修改就不動、回 false（不丟資料）。給一次請求內依序做好幾件
    /// 各自存好檔的大工作（開啟應用程式時先開的主檔、Demo 依序開的應用程式）在兩件之間放掉用不到的實體：追蹤得越多，每次存檔的變更偵測越慢（pf1 §8）。
    /// 呼叫端要確定之後不再修改先前拿到的實體（脫離追蹤後改了不會存）。
    /// </summary>
    bool DiscardIfSaved();
}
