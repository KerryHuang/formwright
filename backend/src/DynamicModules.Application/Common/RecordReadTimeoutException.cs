namespace DynamicModules.Application.Common;

/// <summary>
/// 一致讀取快照（<c>IRecordReadSnapshot</c>）裡的查詢超過時間上限而被中斷（SQLite 的 SQLITE_INTERRUPT、PostgreSQL 的 57014）。
/// 不是伺服器錯誤：呼叫端接住後回「請加條件縮小範圍」的使用者可處理錯誤，對應報表快照逾時的「報表執行逾時」。
/// 請求本身被取消時不會丟它，而是照常丟 <see cref="OperationCanceledException"/>。
/// </summary>
public sealed class RecordReadTimeoutException(Exception inner) : Exception("讀取快照超過時間上限，已中斷", inner);
