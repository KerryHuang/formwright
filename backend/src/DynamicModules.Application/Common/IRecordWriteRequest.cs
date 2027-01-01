namespace DynamicModules.Application.Common;

/// <summary>
/// 會寫入記錄的請求（新增、修改、刪除、轉換、沖銷；匯入逐列送出它們，自己不是）。Idempotency 與 RecordEffects 管線行為只處理這類請求，
/// 設計器、帳號等其他請求直接放行。也是 <see cref="IIdempotentRequest"/>（MCP 寫入稽核以它認寫入請求）。
/// </summary>
public interface IRecordWriteRequest : IIdempotentRequest { }

/// <summary>
/// 沖銷類請求（s2e §4.11、T-S19）：沖銷造成的跨記錄驗證違規（例：沖回後餘額變負）不是使用者輸入錯誤，
/// 是已發生的後續單據讓這筆不能沖，回 409；一般寫入的檢查違規照舊 400。由 <see cref="Behaviors.RecordEffectsBehavior{TReq, TRes}"/> 依情境映射。
/// </summary>
public interface IReversalRequest : IRecordWriteRequest { }
