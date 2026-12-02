namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 履約欄位的一個來源（s2e 設計 §4.4、§5.4）：由整合安裝時寫入。TargetFieldId 是履約欄位；SourceModuleId 的記錄中
/// TraceFieldId 指向被追溯列、狀態符合者，SumFieldId 的值計入。StatesMode：explicit（只算 StatesJson 列出的狀態選項 Id）或
/// nonCancelled（StateModuleId 狀態機的非取消類狀態）；StateModuleId 是狀態判斷所在模組（來源模組或其表頭模組）。
/// </summary>
public class TraceTotalSource : AuditableEntity
{
    public const string Explicit = "explicit", NonCancelled = "nonCancelled";

    public long Id { get; set; }
    public long TargetFieldId { get; set; }
    /// <summary>履約欄位所在的明細模組（重算定位、模組刪除時清除）。</summary>
    public long TargetModuleId { get; set; }
    public long AppId { get; set; }
    public string IntegrationCode { get; set; } = "";
    public long SourceModuleId { get; set; }
    public long TraceFieldId { get; set; }
    public long SumFieldId { get; set; }
    public string StatesMode { get; set; } = NonCancelled;
    public List<long> States { get; set; } = [];
    public long StateModuleId { get; set; }
}

/// <summary>履約欄位的人工基準量（§4.4）：只在人工改時寫；隨欄位或所在模組刪除清除，明細列軟刪時保留。</summary>
public class TraceTotalBaseline
{
    public long RecordId { get; set; }
    public long FieldId { get; set; }
    public decimal Qty { get; set; }
    public DateTime UpdatedTimeUtc { get; set; }
    public string UpdatedBy { get; set; } = "";
}
