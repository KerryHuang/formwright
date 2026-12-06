using System.Text.Json;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>跨記錄驗證：同一模組內依組鍵加總或計數，結果必須滿足斷言（設計 §5）。</summary>
public class ModuleCheck : AuditableEntity
{
    public long Id { get; set; }
    public string Key { get; set; } = "";
    public I18nText NameI18n { get; set; } = new();
    public long ModuleId { get; set; }
    public bool Active { get; set; } = true;
    public CheckDefinition Definition { get; set; } = new();
}

/// <summary>Function：sum 或 count。Where 是列表篩選條件 JSON。</summary>
public record CheckDefinition(
    List<long> GroupBy, string Function, long? FieldId, JsonElement? Where, CheckAssert Assert, I18nText Message)
{
    public CheckDefinition() : this([], "sum", null, null, new CheckAssert("gte", new CheckLimit(0, null, null)), new I18nText()) { }

    public const string SeverityWarn = "warn", SeverityBlock = "block";

    /// <summary>等級（s2g4 C-07）：warn 是違規時提示、帶確認重送才寫入；null 或 block 是擋下。業務政策，設計器可改。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Severity { get; init; }

    [System.Text.Json.Serialization.JsonIgnore] public bool Warns => Severity == SeverityWarn;

    /// <summary>
    /// 進入狀態時才驗（s2g5 D-105）：檢查模組是明細或子表時，不在列寫入時評估，改在最上層表頭的狀態欄位進入 States 之一時，
    /// 把該表頭底下屬於本模組的列全部當成寫入項目評估一次。null 是一般的寫入時評估。
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public CheckOnEnter? OnEnter { get; init; }
}

/// <summary>
/// StatusFieldId：最上層表頭的流程狀態欄位；States：該欄位的選項 Id。
/// AsOfFieldId（可省略）：表頭的日期欄位，評估時條件與聚合的「今天」（beforeToday）改用它的值，空值時沿用業務日。
/// </summary>
public record CheckOnEnter(long StatusFieldId, List<long> States)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public long? AsOfFieldId { get; init; }

    /// <summary>表頭條件（可省略）：列表篩選格式、欄位是最上層表頭的欄位；不成立時這次進入不評估。</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? When { get; init; }
}

/// <summary>Op：gte、gt、lte、lt、eq。</summary>
public record CheckAssert(string Op, CheckLimit Limit);

/// <summary>三擇一：Const；Field（被寫入記錄自己的數字欄位）；Via＋Field（經參照欄位指向的記錄的數字欄位）。</summary>
public record CheckLimit(decimal? Const, long? Field, long? Via);
