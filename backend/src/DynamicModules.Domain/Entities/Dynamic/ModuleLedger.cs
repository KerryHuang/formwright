using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>不可修改分錄：一個模組一列。記錄建立後不能改、不能刪，只能新增沖銷分錄（設計 §6）。</summary>
public class ModuleLedger : AuditableEntity
{
    public long Id { get; set; }
    public long ModuleId { get; set; }
    public LedgerDefinition Definition { get; set; } = new();
}

/// <summary>ReversalFieldId：本模組指向自己的唯讀參照欄位；Negate：沖銷時取負號；Swap：沖銷時互換值的欄位對。</summary>
public record LedgerDefinition(long ReversalFieldId, List<long> Negate, List<List<long>> Swap)
{
    public LedgerDefinition() : this(0, [], []) { }

    /// <summary>餘額（s2g4 C-06）：這本分錄依維度加總的現有量；null 是沒有宣告。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LedgerBalance? Balance { get; init; }

    /// <summary>佔用（s2g4 C-06）：這本分錄對另一本分錄的餘額佔用；null 是沒有宣告。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LedgerAllocation? Allocation { get; init; }
}

/// <summary>
/// 餘額（s2g4 C-06）：QtyFieldId 是加總的數字欄位；Dims 是維度（參照欄位，依序，第一個是主維度）；
/// UnitFieldId 是主維度目標模組上的參照欄位，標題當數量單位顯示（選填）；Exclude 是排除條件（各自有啟用開關，屬業務政策）。
/// </summary>
public record LedgerBalance(long QtyFieldId, List<long> Dims, List<LedgerExclude> Exclude, long? UnitFieldId = null)
{
    /// <summary>依序建議（s2g5 C-06）：子表分配時，最後一個維度的候選依這些鍵排序；null 是不建議。結構類設定，由積木包宣告。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LedgerSuggest? Suggest { get; init; }
}

/// <summary>
/// 依序建議的排序鍵：ViaFieldId 是餘額的維度欄位，FieldId 是該維度指向模組的欄位；空值排最後，最後依維度記錄 Id。
/// OnlyIf 不成立的候選，這個鍵當成空值（例：品項沒有效期控管時不依效期排序）。
/// </summary>
public record LedgerSuggestKey(long ViaFieldId, long FieldId, bool Desc = false)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LedgerOnlyIf? OnlyIf { get; init; }
}

/// <summary>
/// 成立前提（s2g5 審查 R8）：維度指向的記錄，經它的參照欄位 RefFieldId 指到的記錄，欄位 FieldId 的值等於 EqualsValue 才成立
/// （例：批號 → 品項的效期控管為 true）。在查詢時以系統身分判斷，不存欄位。
/// </summary>
public record LedgerOnlyIf(long RefFieldId, long FieldId, System.Text.Json.JsonElement EqualsValue);

public record LedgerSuggest(List<LedgerSuggestKey> Order)
{
    /// <summary>存檔時自動分配（s2g5 §10.4）：子表沒有任何列時依建議填入；null 是不自動填。結構類設定，由積木包宣告。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<LedgerFill>? Fill { get; init; }
}

/// <summary>
/// 自動分配的對象（s2g5 §10.4）：DimFieldId、QtyFieldId 是子表（明細的明細）上的欄位，分別寫入建議的最後一個維度與數量；
/// NeedFieldId 是子表所屬明細列上的數字欄位（需要量）；Dims 是餘額前面維度的值來源（明細列或表頭上的參照欄位，依序）；
/// When 全部成立才填（明細列或表頭上的布林或選項欄位）；Negate 時需要量與寫入的數量都取相反數（例：盤虧的數量是負的）。
/// 子表在這次存檔沒送任何列、資料庫也沒有列時才填；建議只填得到的部分，不夠的交給之後的檢查。
/// </summary>
public record LedgerFill(long DimFieldId, long QtyFieldId, long NeedFieldId, List<long> Dims, List<LedgerFillWhen> When, bool Negate = false);

/// <summary>自動分配的成立條件：欄位 FieldId 的值等於 EqualsValue（布林，或選項 opt_&lt;Id&gt;）。</summary>
public record LedgerFillWhen(long FieldId, System.Text.Json.JsonElement EqualsValue);

/// <summary>
/// 排除條件：維度欄位 ViaFieldId 指向的記錄，欄位 FieldId 的值等於 EqualsValue 時，這筆記錄的數量不計入可用（仍計入現有量）。
/// Code 在這本分錄內唯一；Active 是設計器可改的開關。
/// </summary>
public record LedgerExclude(string Code, I18nText Name, bool Active, long ViaFieldId, long FieldId, System.Text.Json.JsonElement EqualsValue)
{
    /// <summary>
    /// s2g5：日期欄位的比較（目前只有 "today"）：欄位值早於營運時區今天的記錄不計入可用；有值時不看 EqualsValue。
    /// 在查詢時計算，不存欄位。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Before { get; init; }

    /// <summary>s2g5 審查 R8：成立前提不成立的記錄不排除（例：品項沒有效期控管時，過期批號照常可用）。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LedgerOnlyIf? OnlyIf { get; init; }

    /// <summary>
    /// s2g5 最終審查 F前2：只配 Before。目標記錄的日期剩餘天數不超過門檻（RefFieldId 指向記錄的數字欄位 FieldId）時標「快到期」；
    /// 早於今天標「已過期」。標示只供查詢呈現（記錄列表、子表列、建議），查詢時計算，不影響可用量。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public LedgerSoonDays? SoonDays { get; init; }

    public const string BeforeToday = "today";
}

/// <summary>快到期門檻：RefFieldId 是排除條件目標模組的參照欄位，FieldId 是它指向模組的數字欄位（剩餘天數不超過這個值就算快到期）。</summary>
public record LedgerSoonDays(long RefFieldId, long FieldId);

/// <summary>
/// 佔用（s2g4 C-06）：BalanceModuleId 是被佔用的餘額分錄模組；QtyFieldId 是佔用數量；Dims 依序對應餘額的維度，第一個必填、其餘空白＝只佔上層總量；
/// AltFieldId 是次數量（例：單據單位數量），佔用時依比例換算、釋放時依比例沖回。Guard 是寫入後守衛（設計器可改等級）。
/// </summary>
public record LedgerAllocation(long BalanceModuleId, long QtyFieldId, List<long> Dims, long? AltFieldId, LedgerGuard Guard);

/// <summary>Severity：warn（提示，帶確認才寫入）或 block（擋下）。</summary>
public record LedgerGuard(string Severity)
{
    public const string Warn = "warn", Block = "block";
}

/// <summary>沖銷關係；主鍵是原分錄，所以同一筆不可能被沖銷兩次。</summary>
public class LedgerReversal
{
    public long OriginalRecordId { get; set; }
    public long ReversalRecordId { get; set; }
    public DateTime CreatedTime { get; set; }
}

/// <summary>請求層冪等紀錄（設計 §3.2）；主鍵 (UserId, Key)。</summary>
public class OperationRecord
{
    public string UserId { get; set; } = "";
    public string Key { get; set; } = "";
    public string RequestHash { get; set; } = "";
    public int ResultKind { get; set; }
    public string ResultJson { get; set; } = "";
    public DateTime CreatedTime { get; set; }
}
