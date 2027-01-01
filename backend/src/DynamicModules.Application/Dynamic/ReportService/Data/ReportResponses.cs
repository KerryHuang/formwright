using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ReportService.Data;

/// <summary>
/// Locale 為 null 時用 zh-TW。後面幾項是儀表板卡片選項（只有 <see cref="ReportRunner.RunCardAsync"/> 看）：
/// TopN 只留排序後前 N 組（總計不變、不併「其他」）；SortKey／SortDesc 取代報表的排序；Cumulative 加累計占比；
/// ComparePeriods 加與前 N 期平均的比較。Window 直接指定日期範圍（含頭含尾），取代 RangeOverride 與報表的區間，期間比較內部用。
/// ForExport 是匯出：每個模組的資料範圍同時要符合 PrintExport（共用主檔的範圍逐動作不同）。
/// DepartmentIds 是報表頁的暫時部門篩選（看板設計 §8.2）：只有任務資料來源看，不選（null 或空）就不篩，選了只留「負責人目前部門」
/// 在所選部門內的任務（IncludeSubDepartments 時含下層部門），未指派的排除；模組資料來源忽略。
/// Grants 是這次執行共用的授權（<see cref="ReportGrants"/>）：匯出由呼叫端給和載入檢查同一份，沒給就由 runner 自己建一份。
/// DetailRowLimit 是呼叫端之後截掉明細的上限（<see cref="ReportRules.CapDetail"/>／<see cref="ReportRules.TakeDetail"/>）：超過的列不必算金額位數。
/// </summary>
public record ReportRunOptions(
    ReportDateRange? RangeOverride, IReadOnlyList<string>? DrillGroupKeys, string? Locale = null,
    int? TopN = null, string? SortKey = null, bool SortDesc = false, bool Cumulative = false, int? ComparePeriods = null,
    (DateOnly From, DateOnly ToInclusive)? Window = null, bool ForExport = false,
    IReadOnlyList<long>? DepartmentIds = null, bool IncludeSubDepartments = true,
    string? DrillMeasureId = null, StatementDrill? DrillLine = null, int? DetailRowLimit = null,
    ReportGrants? Grants = null);

/// <summary>
/// 列結構報表的下鑽（s3b4 設計 §8.5）：LineId 是資料列代號；ColumnKey 是欄分組的鍵（null 是「合計」欄或沒有欄分組）；
/// ExpandKey 是展開子列的鍵（null 是資料列本身的合計）；MeasureId 是點的那一欄的量值（決定窗口）。
/// </summary>
public record StatementDrill(string LineId, string? ColumnKey, string? ExpandKey, string? MeasureId);

/// <summary>
/// 報表執行結果。State 是 ok|empty|restricted|fieldMissing|moduleDisabled|tooMany，HTTP 一律 200；ok、empty 以外不帶任何數字。
/// BasisDate 與後端的今天不同時 BasisIsFrozen 為 true（Demo 資料日期停在產生那天），前端據此標示資料基準日。
/// Cumulative 對齊 Groups，是第一個量值的累計占比（百分比）。IgnoresDateFilter 表示畫面送了日期篩選但這張卡片沒有採用（沒有主要日期欄位，或卡片有自己的區間）。
/// Engine 是 sql|memory（這次實際走的路徑），FallbackReasons 是走記憶體路徑的原因代碼（走 SQL 時為空），例如 fieldNotIndexed:12。
/// DetailRows 每列的順序對齊 Columns 中 Role 為 field 的欄。DetailTotal 是明細全部的列數；DetailTruncated 表示畫面上限截掉了部分列（<see cref="ReportRules.CapDetail"/>），Total 不受影響。
/// TaskIds 只有任務資料來源且有明細時有值，與 DetailRows 逐列對齊（taskEvents 同一任務的兩列對回同一個 Id）；模組報表為 null、不輸出（J12）。
/// 截斷明細一律走 <see cref="ReportRules.TakeDetail"/>，兩者才會一起截。
/// Subtotals 是各層小計（只有定義開了小計才有）、Others 是前 N 名併出的「其他」（只有開了才有），Groups 的 Rank 是前 N 名的名次；
/// 三者都可省略，舊前端忽略即可（s3b3 設計 §11、D-12）。
/// DetailDecimals 與 DetailRows 逐列逐欄對齊，是那一格金額補零的位數（#532，該筆記錄的位數來源）；沒有任何可補的時候不輸出。
/// </summary>
public record ReportResult(
    string State, string? Message, string RowMeaning, IReadOnlyList<ReportColumn> Columns,
    IReadOnlyList<ReportGroupResult>? Groups, IReadOnlyDictionary<string, decimal?>? Total,
    IReadOnlyList<IReadOnlyList<object?>>? DetailRows, bool DedupedNote, DateOnly BasisDate, ReportAppliedRange? AppliedRange, bool BasisIsFrozen = false,
    int? DetailTotal = null, bool DetailTruncated = false,
    IReadOnlyList<decimal?>? Cumulative = null, ReportCompare? Compare = null, bool IgnoresDateFilter = false,
    string? Engine = null, IReadOnlyList<string>? FallbackReasons = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<long>? TaskIds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ReportSubtotal>? Subtotals = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ReportOthers>? Others = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReportStatement? Statement = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<IReadOnlyList<int?>>? DetailDecimals = null);

/// <summary>列結構報表的結果（s3b4 設計 §8.4）：欄清單與列清單；有欄分組時最後一欄是「合計」。數字是顯示值（反號之後），百分比是小數（0.4＝40%）。</summary>
public record ReportStatement(IReadOnlyList<StatementColumn> Columns, IReadOnlyList<StatementLine> Lines);

/// <summary>Key：欄分組的鍵、量值 Id 或 <see cref="ReportRunner.TotalColumnKey"/>；MeasureId 是這一欄對應的量值（下鑽用）。</summary>
public record StatementColumn(string Key, string Label, string MeasureId, string ValueType, int? Decimals = null)
{
    /// <summary>整張金額的補零位數（#532），見 <see cref="ReportColumn.AmountDecimals"/>。</summary>
    public int? AmountDecimals { get; init; }
}

/// <summary>Values 對齊 Columns；標題列沒有數字（空陣列）。Children 是展開的子列（ExpandKey 是它們的鍵，供下鑽）。</summary>
public record StatementLine(
    string Id, string Type, string Label, int Indent, bool Bold, string Format, int? Decimals, IReadOnlyList<decimal?> Values,
    string? ExpandKey = null, IReadOnlyList<StatementLine>? Children = null);

/// <summary>與前幾期平均的比較：PreviousAverage 是前 N 期第一個量值的平均，DeltaPercent 是目前值相對它的百分比（平均為 0 時為 null）。</summary>
public record ReportCompare(decimal? PreviousAverage, decimal? DeltaPercent);

/// <summary>
/// Key：group、field 是 ReportCalculator.KeyOf，measure 是量值 Id；ReportSort.Key 用同一套鍵。Role 是 group|measure|field。
/// ValueType 是 text|number|percent|date|dateTime|ratio|dayNumber；dayNumber 是日期型 min/max，值為 DateOnly.DayNumber。
/// </summary>
public record ReportColumn(string Key, string Label, string Role, string ValueType, int? Decimals = null)
{
    /// <summary>金額量值的補零位數（#532）：位數來源在報表範圍內全部相同才有；只補零、不捨掉多的位數，和固定位數的 Decimals 不同。</summary>
    public int? AmountDecimals { get; init; }
}

/// <summary>實際套用的日期區間（含頭含尾）與它的來源設定。</summary>
public record ReportAppliedRange(DateOnly From, DateOnly To, string Kind, int? N);

/// <summary>
/// 報表清單一筆；SharedGroupIds 對非擁有者也照實回傳。內建報表（看板設計 §8.3）BuiltIn 為 true、BuiltInCode 是目錄代碼、
/// OwnerName 是空字串（「系統」由前端顯示）、Description 是目錄的四語說明；一般報表這三項為 false／null／null。
/// </summary>
public record ReportItem(long Id, I18nText Name, string OwnerName, bool IsOwner, List<long> SharedGroupIds, string MainModuleKey,
    bool BuiltIn = false, string? BuiltInCode = null, I18nText? Description = null);

/// <summary>分享對話框的群組選項。</summary>
public record ReportShareTarget(long Id, I18nText Name);

/// <summary>單張報表；Definition 是儲存的定義原樣（被分享者唯讀）。CanExport 與匯出同一套判斷：涉及的模組都有 PrintExport。</summary>
public record ReportDetail(
    long Id, I18nText Name, string OwnerName, bool IsOwner, List<long> SharedGroupIds, string MainModuleKey, JsonElement Definition,
    bool CanExport, bool BuiltIn = false, string? BuiltInCode = null, I18nText? Description = null);

/// <summary>下鑽結果：同 <see cref="ReportResult"/>，明細最多到下鑽上限（政策 report.drillLimit）列，超過時 Truncated 為 true。</summary>
public sealed record DrillResult : ReportResult
{
    public DrillResult(ReportResult result, bool truncated) : base(result) => Truncated = truncated;
    public bool Truncated { get; }
}

public static class ReportMapper
{
    public static ReportItem ToItem(this Report r, ReportViewer viewer, IReadOnlyDictionary<string, string> names) =>
        new(r.Id, r.NameI18n, r.OwnerUserId is null ? "" : names.GetValueOrDefault(r.OwnerUserId, r.OwnerUserId), r.OwnerUserId == viewer.UserId,
            r.Shares.Select(s => s.GroupId).Order().ToList(), MainKeyOf(r),
            r.BuiltInCode is not null, r.BuiltInCode, BuiltInReports.Find(r.BuiltInCode)?.Description);

    /// <param name="definition">依觀看者遮蔽後的定義（<see cref="ReportMasking.Mask"/>）。</param>
    public static ReportDetail ToDetail(this Report r, ReportViewer viewer, IReadOnlyDictionary<string, string> names, JsonElement definition, bool canExport)
    {
        var item = r.ToItem(viewer, names);
        return new(item.Id, item.Name, item.OwnerName, item.IsOwner, item.SharedGroupIds, item.MainModuleKey, definition, canExport,
            item.BuiltIn, item.BuiltInCode, item.Description);
    }

    private static string MainKeyOf(Report r)
    {
        try { return ReportDefinition.Parse(r.DefinitionJson).MainModuleKey ?? ""; }
        catch (JsonException) { return ""; }
    }
}
