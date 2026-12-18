using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Reports;

/// <summary>
/// 報表定義（存進 Report.DefinitionJson，camelCase）。Source 是 main|child；Bucket 是 day|week|month|quarter|year|age（age 見 ReportAging）；
/// Kind 是 sum|avg|median|min|max|countMain|countChild|countIf|ratio；Viz 是 table|indicator|line|bar|donut。
/// Filters 為 AND 清單，Op 沿用 FilterOperator 的 camelCase 名稱。
/// Dataset 見 <see cref="ReportDatasets"/>：null 是模組報表，序列化時不輸出，舊定義的 JSON 逐字不變（看板設計 §7.1）。
/// Layout：列結構（損益表式，s3b4 設計 §8），null 是一般的分組版面；量值的 Window 是期間基準（§7）。兩者預設不輸出，舊定義的 JSON 逐字不變。
/// Subtotals：有兩個以上分組時顯示除最後一層以外每一層的小計；TopN：只留前 N 名。兩者預設不輸出，舊定義的 JSON 逐字不變（s3b3 設計 §5、§6）。
/// </summary>
public record ReportDefinition(
    int Version, string MainModuleKey, ReportChild? Child,
    List<ReportFieldRef> Columns, List<ReportGroup> Groups, List<ReportMeasure> Measures,
    List<ReportFilter> Filters, ReportFieldRef? PrimaryDateField, ReportDateRange? DateRange,
    List<ReportSort> Sort, string Viz,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Dataset = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Subtotals = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReportTopN? TopN = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReportLayout? Layout = null)
{
    public const int CurrentVersion = 1;

    /// <summary>
    /// 結構報表執行時內部產生的伴隨量值：加總量值 Id → 它的來源筆數量值 Id（s3c I-59）。不序列化、API 帶不進來；
    /// 產生時避開所有公開量值 Id，組裝時只移除這裡列的量值，所以公開 Id 長什麼樣都不會被當成內部量值。
    /// </summary>
    [JsonIgnore]
    public IReadOnlyDictionary<string, string>? SourceCounts { get; init; }

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize(ReportDefinition definition) => JsonSerializer.Serialize(definition, Options);

    public static ReportDefinition Parse(string json) =>
        JsonSerializer.Deserialize<ReportDefinition>(json, Options) ?? throw new JsonException("報表定義不可為 null。");
}

public record ReportChild(string ModuleKey, long LinkFieldId);

public record ReportFieldRef(string Source, long FieldId, long? ViaFieldId);

/// <summary>
/// BlankLabel：這個分組空值的顯示字（例：批號空白顯示「期初未分批」），null 時照預設顯示「（空白）」。
/// DueSoonDays：日期分組依執行基準日標示到期狀態——早於基準日標「已過期」，剩餘天數不超過這個數字欄位的值標「快到期」；
/// 門檻逐列取值（例：品項的提醒天數），只在記憶體路徑計算。兩者 null 時不輸出，舊定義的 JSON 逐字不變（s2g5 §10.5）。
/// AgeBreaks：Bucket 是 age（依日期距基準日分段，s3c K-06）時的分段界線天數，見 <see cref="ReportAging"/>；null 時不輸出。
/// </summary>
public record ReportGroup(ReportFieldRef Field, string? Bucket,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] I18nText? BlankLabel = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReportFieldRef? DueSoonDays = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] List<int>? AgeBreaks = null);

/// <summary>
/// Label 是量值的自訂名稱（kr3，看板設計 §18 第 10 點）：有值時欄名依語系取它，否則用自動欄名；null 時不輸出，舊定義的 JSON 逐字不變。
/// 內建報表帶名稱，另存的副本照抄；設計器只保留不提供編輯，改了量值種類、欄位或條件就清掉（kr3 Q3）。
/// Decimals 是 avg、median 顯示的小數位數（#153）：只管畫面顯示，不改計算值；null 時不輸出，照預設顯示。積木包格式目前不帶它。
/// </summary>
public record ReportMeasure(string Id, string Kind, ReportFieldRef? Field, ReportFilter? Condition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] I18nText? Label = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Decimals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReportWindow? Window = null);

public record ReportFilter(ReportFieldRef Field, string Op, JsonElement? Value);

/// <summary>Kind 是 today|thisWeek|lastWeek|thisMonth|lastMonth|thisYear|lastYear|lastDays|lastWeeks|lastMonths；N 只用於 last* 系列。</summary>
public record ReportDateRange(string Kind, int? N)
{
    /// <summary>N 的上限（格式限制）；報表與任務看板的日期區間共用這一處。</summary>
    public const int MaxN = 3650;
}

public record ReportSort(string Key, bool Desc);

/// <summary>
/// 前 N 名（s3b3 設計 §6.1）：By 是量值 Id；Desc 為 true 由大到小；Scope 是 <see cref="Scopes.All"/>（全部分組一起排）或
/// <see cref="Scopes.PerParent"/>（最後一層在各自的上層分組內排）；Others 為真時其餘併成一列「其他」（只限可相加的量值）。
/// </summary>
public record ReportTopN(int N, string By, bool Desc, string Scope, bool Others)
{
    public static class Scopes
    {
        public const string All = "all", PerParent = "perParent";
    }
}
