namespace DynamicModules.Domain.Reports;

/// <summary>
/// 量值的期間基準（s3b4 設計 §7.1）：From 是 rangeStart|fiscalYearStart|beginning，To 是 rangeEnd|beforeRangeStart。
/// null（不設）等於本期（rangeStart 到 rangeEnd）。合法組合與換算見 <see cref="ReportWindows"/>。
/// </summary>
public record ReportWindow(string From, string To);

/// <summary>列結構報表（s3b4 設計 §8.1）：Kind 目前只有 <see cref="Kinds.Statement"/>；Lines 依序是列。</summary>
public record ReportLayout(string Kind, ReportColumnGroup? ColumnGroup, List<ReportLine> Lines)
{
    public static class Kinds
    {
        public const string Statement = "statement";
    }
}

/// <summary>欄分組：依一個欄位（日期可分桶）分欄，另加「合計」欄。AgeBreaks 同 <see cref="ReportGroup.AgeBreaks"/>（帳齡分段，s3c K-06）。</summary>
public record ReportColumnGroup(ReportFieldRef Field, string? Bucket,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] List<int>? AgeBreaks = null);

/// <summary>
/// 列結構的一列：Type 是 heading|data|formula（<see cref="ReportLine.Types"/>）。
/// Filters 是資料列的條件（AND）；ValueField 讓該列改用另一個數值欄位；Expand 依一個欄位展開子列；Expression 是公式列的運算式，
/// 用 {列代號} 引用其他列。Negate 只有資料列；Indent 0–3；Format 是 number|percent；Decimals 空白照量值預設。
/// </summary>
public record ReportLine(
    string Id, string Type, DynamicModules.Domain.ValueObjects.I18nText Label, List<ReportFilter>? Filters, ReportFieldRef? ValueField,
    ReportExpand? Expand, string? Expression, bool Negate, int Indent, bool Bold, string Format, int? Decimals)
{
    public static class Types
    {
        public const string Heading = "heading", Data = "data", Formula = "formula";
    }

    public const int MaxIndent = 3, MaxDecimals = 6;
    public static readonly string[] Formats = ["number", "percent"];
}

/// <summary>資料列的展開：依 Field 的每個值列出子列，資料列本身是這些子列的合計；HideZero 隱藏每欄都為空或 0 的子列。</summary>
public record ReportExpand(ReportFieldRef Field, bool HideZero);

/// <summary>列結構引用的欄位（欄分組、列條件、改用的數值欄位、展開欄位）；權限、載入與刪除前的引用盤點都用它。</summary>
public static class ReportLayoutRefs
{
    public static IEnumerable<ReportFieldRef> Of(ReportLayout? layout)
    {
        if (layout is null) yield break;
        if (layout.ColumnGroup is { } col) yield return col.Field;
        foreach (var line in layout.Lines ?? [])
        {
            foreach (var f in line.Filters ?? []) yield return f.Field;
            if (line.ValueField is { } v) yield return v;
            if (line.Expand is { } e) yield return e.Field;
        }
    }
}
