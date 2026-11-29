using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Domain.Reports;

/// <summary>
/// 報表定義（存進 Report.DefinitionJson，camelCase）。Source 是 main|child；Bucket 是 day|week|month|quarter|year；
/// Kind 是 sum|avg|median|min|max|countMain|countChild|countIf|ratio；Viz 是 table|indicator|line|bar|donut。
/// Filters 為 AND 清單，Op 沿用 FilterOperator 的 camelCase 名稱。
/// Dataset 見 <see cref="ReportDatasets"/>：null 是模組報表，序列化時不輸出，舊定義的 JSON 逐字不變（看板設計 §7.1）。
/// </summary>
public record ReportDefinition(
    int Version, string MainModuleKey, ReportChild? Child,
    List<ReportFieldRef> Columns, List<ReportGroup> Groups, List<ReportMeasure> Measures,
    List<ReportFilter> Filters, ReportFieldRef? PrimaryDateField, ReportDateRange? DateRange,
    List<ReportSort> Sort, string Viz,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Dataset = null)
{
    public const int CurrentVersion = 1;

    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);

    public static string Serialize(ReportDefinition definition) => JsonSerializer.Serialize(definition, Options);

    public static ReportDefinition Parse(string json) =>
        JsonSerializer.Deserialize<ReportDefinition>(json, Options) ?? throw new JsonException("報表定義不可為 null。");
}

public record ReportChild(string ModuleKey, long LinkFieldId);

public record ReportFieldRef(string Source, long FieldId, long? ViaFieldId);

public record ReportGroup(ReportFieldRef Field, string? Bucket);

/// <summary>
/// Label 是量值的自訂名稱（kr3，看板設計 §18 第 10 點）：有值時欄名依語系取它，否則用自動欄名；null 時不輸出，舊定義的 JSON 逐字不變。
/// 內建報表帶名稱，另存的副本照抄；設計器只保留不提供編輯，改了量值種類、欄位或條件就清掉（kr3 Q3）。
/// Decimals 是 avg、median 顯示的小數位數（#153）：只管畫面顯示，不改計算值；null 時不輸出，照預設顯示。積木包格式目前不帶它。
/// </summary>
public record ReportMeasure(string Id, string Kind, ReportFieldRef? Field, ReportFilter? Condition,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] I18nText? Label = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Decimals = null);

public record ReportFilter(ReportFieldRef Field, string Op, JsonElement? Value);

/// <summary>Kind 是 today|thisWeek|lastWeek|thisMonth|lastMonth|thisYear|lastYear|lastDays|lastWeeks|lastMonths；N 只用於 last* 系列。</summary>
public record ReportDateRange(string Kind, int? N)
{
    /// <summary>N 的上限（格式限制）；報表與任務看板的日期區間共用這一處。</summary>
    public const int MaxN = 3650;
}

public record ReportSort(string Key, bool Desc);
