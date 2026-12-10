namespace DynamicModules.Domain.Reports;

/// <summary>
/// 一個欄位在一列中的值。State 是 ok|missing|restricted|empty：missing 是參照目標已刪除，restricted 是目標不在讀者範圍。
/// 值依欄位型別放在 Number、Text、Date 或 Multi（多選的選項鍵）。
/// </summary>
public record ReportCell(string State, decimal? Number, string? Text, DateOnly? Date, IReadOnlyList<string>? Multi);

/// <summary>報表的一列。ChildId 為 null 表示沒有合併子記錄；Cells 的 key 是 <see cref="ReportCalculator.KeyOf"/>。</summary>
public record ReportRow(long MainId, long? ChildId, IReadOnlyDictionary<string, ReportCell> Cells);

/// <summary>
/// 一個分組的結果。Values 的 key 是 ReportMeasure.Id；日期型的 min/max 以 DateOnly.DayNumber 回傳，由 runner 轉回日期。
/// Rank 只有定義了前 N 名時才有（競賽排名，並列同名次）；沒有時不輸出，舊前端忽略。
/// </summary>
public record ReportGroupResult(
    IReadOnlyList<string> GroupKeys, IReadOnlyList<string> GroupLabels, IReadOnlyDictionary<string, decimal?> Values,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? Rank = null);

/// <summary>小計：用前 Level 個分組重算的量值（不是下層相加），Keys、Labels 是前 Level 個分組的鍵與顯示字（s3b3 設計 §5.3）。</summary>
public record ReportSubtotal(int Level, IReadOnlyList<string> Keys, IReadOnlyList<string> Labels, IReadOnlyDictionary<string, decimal?> Values);

/// <summary>
/// 「其他」：前 N 名以外併成的一列。ParentKeys、ParentLabels 是所屬的上層分組（scope = all 時為空）；
/// Values 只有可相加的量值有值，其餘為 null（s3b3 設計 §6.3）。
/// </summary>
public record ReportOthers(IReadOnlyList<string> ParentKeys, IReadOnlyList<string> ParentLabels, IReadOnlyDictionary<string, decimal?> Values);

public record ReportCalcResult(
    IReadOnlyList<ReportGroupResult> Groups, IReadOnlyDictionary<string, decimal?> Total, bool DedupedNote, int RowCount);
