namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>
/// 一致讀取快照：<c>body</c> 裡經同一個請求範圍的 repository 下的讀取，都看到同一個時間點的資料，且不取寫入鎖。
/// 看板分頁用它讓欄版本、總數、卡片在同一份資料上算出來（階段 5 設計 §6.10 第 5 點）。
/// </summary>
public interface IRecordReadSnapshot
{
    Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken ct);
}
