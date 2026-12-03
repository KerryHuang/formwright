using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.RecordService.Data;

/// <summary>
/// 歷程的一列（已定決策 3）；Operation 是 create／update／delete／note（補連動註記，NewText 是事件名稱），Detail 只有明細列的歷程才有。
/// Channel 是寫入的來源管道（#81，JSON 為 ui、mcp、job、opsCenter）；功能上線前的舊列為 null。
/// </summary>
public record RecordHistoryResponse(
    long Id, string Operation, string? FieldKey, I18nText? FieldLabel, string? OldText, string? NewText,
    string ChangedUserId, string ChangedUserName, DateTime ChangedTime, HistoryDetailRow? Detail, AuditChannel? Channel = null,
    string? Cause = null, string? OperationId = null, HistoryTrigger? Trigger = null)
{
    /// <summary>這列寫在第幾次變更期間（s2f §4.7）；不在變更期間是 null。</summary>
    public int? AmendmentSeq { get; init; }
}

/// <summary>
/// 歷程列的觸發記錄（s2e 設計 §4.9「歷程 API」）：讀者讀得到（模組 Read＋資料範圍）時帶模組、Id 與標題（標題不可見時空字串）；
/// 讀不到時只有 Readable = false，其餘為 null。
/// </summary>
public record HistoryTrigger(bool Readable, string? ModuleKey = null, I18nText? ModuleName = null, long? RecordId = null, string? Title = null);

/// <summary>歷程所屬的明細列；Title 在讀者看不到明細標題欄位時為空字串。</summary>
public record HistoryDetailRow(string ModuleKey, I18nText ModuleName, long RecordId, string Title);
