using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>外部資料來源的執行狀態（tx1a §9.3）。</summary>
public interface IDataFeedRunRepository
{
    /// <summary>不追蹤。</summary>
    Task<List<DataFeedRun>> ListAsync(CancellationToken ct);
    /// <summary>不追蹤。</summary>
    Task<DataFeedRun?> GetAsync(string feedKey, CancellationToken ct);
    /// <summary>新增或覆寫一列，並存檔。</summary>
    Task SaveAsync(DataFeedRun run, CancellationToken ct);
    /// <summary>刪掉某個應用程式全部來源的狀態（來源鍵「應用程式 id.」開頭；應用程式 id 不含句點）。</summary>
    Task DeleteByAppAsync(string appKey, CancellationToken ct);
}
