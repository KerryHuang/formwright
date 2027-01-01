namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>歷程的操作；存字串。</summary>
public enum RecordHistoryOperation { Create, Update, Delete, Note, Restore }

/// <summary>記錄的欄位層級歷程（只新增、不修改，不繼承 AuditableEntity）。Create、Delete、Restore 列的 FieldId 為 null。</summary>
public class RecordHistory
{
    public long Id { get; set; }
    public long RecordId { get; set; }
    /// <summary>新記錄還沒有 Id 時掛這個導覽屬性，由 EF 在同一次 SaveChanges 補上 RecordId。</summary>
    public Record? Record { get; set; }
    public long? FieldId { get; set; }
    public RecordHistoryOperation Operation { get; set; }
    /// <summary>原始 JSON 文字；null 表示沒有值。</summary>
    public string? OldValue { get; set; }
    public string? NewValue { get; set; }
    public string ChangedUserId { get; set; } = "";
    public DateTime ChangedTime { get; set; }
    /// <summary>寫入的來源管道（#81，沿用稽核的 <see cref="AuditChannel"/>）；功能上線前的舊列為 null。</summary>
    public AuditChannel? Channel { get; set; }
    /// <summary>來由（s2e 設計 §4.9「歷程」）：autoTransition、appReopen、recompute、catchUp；null 是一般寫入。</summary>
    public string? Cause { get; set; }
    /// <summary>造成這列的操作識別（同事件事實）；一般寫入為 null。</summary>
    public string? OperationId { get; set; }
    /// <summary>觸發這列的記錄（例：出貨單）；沒有觸發記錄時為 null。</summary>
    public long? TriggerRecordId { get; set; }
    /// <summary>變更狀態中寫的歷程（s2f 設計 §4.6）：所屬的變更紀錄 Id；其餘為 null。</summary>
    public long? AmendmentId { get; set; }
}

/// <summary>歷程來由的值（<see cref="RecordHistory.Cause"/>）。</summary>
public static class HistoryCauses
{
    public const string AutoTransition = "autoTransition", AppReopen = "appReopen", Recompute = "recompute", CatchUp = "catchUp";
    /// <summary>變更再確認時事件調和自動調整的目標（s2f 設計 §6.3）。</summary>
    public const string Amend = "amend";
    /// <summary>組織異動（調動使用者部門、停用部門、應用程式重開調和）更新帶入部門的 follow 欄位（HRM 設計 §7.2）。</summary>
    public const string OrgSync = "orgSync";
    /// <summary>還原已刪除的記錄時，接回刪除當時清空的參照（階段 5 設計 §8.3）。</summary>
    public const string RestoreRelink = "restoreRelink";
    /// <summary>匯入檔案寫入的記錄，與它觸發的事件在別的模組寫出的記錄（匯入設計 §4 C-02）；OperationId 是那次匯入請求的識別。</summary>
    public const string Import = "import";
}
