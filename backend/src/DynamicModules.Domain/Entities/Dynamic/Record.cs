namespace DynamicModules.Domain.Entities.Dynamic;

public class Record : AuditableEntity
{
    public long Id { get; set; }
    public long ModuleId { get; set; }
    public string Title { get; set; } = "";
    /// <summary>擴充模組記錄所屬的既有資料主鍵；standalone 為 null。</summary>
    public string? HostKey { get; set; }
    public string OwnerUserId { get; set; } = "";
    public string ValuesJson { get; set; } = "{}";
    /// <summary>GUID 字串，每次寫入都換新值。</summary>
    public string RowVersion { get; set; } = "";
    public bool DeleteFlag { get; set; }
    /// <summary>已刪除的記錄屬於哪個刪除批次（<see cref="RecordDeleteBatch"/>）；未刪除、編輯表頭時移除的明細列、功能上線前刪除的是 null。</summary>
    public long? DeleteBatchId { get; set; }
    public List<RecordIndex> Index { get; set; } = [];
}
