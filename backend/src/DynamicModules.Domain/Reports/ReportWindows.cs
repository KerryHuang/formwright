namespace DynamicModules.Domain.Reports;

/// <summary>
/// 量值的期間基準換算：純函式，不碰資料庫（s3b4 設計 §7）。窗口＝（起、迄），起為 <see cref="DateOnly.MinValue"/> 表示沒有下界（期初累計的 beginning）。
/// 會計年度起點取「區間開始日所在的會計年度」，起始月來自政策 calendar.fiscalYearStartMonth。
/// </summary>
public static class ReportWindows
{
    public const string RangeStart = "rangeStart", FiscalYearStart = "fiscalYearStart", Beginning = "beginning",
        RangeEnd = "rangeEnd", BeforeRangeStart = "beforeRangeStart";

    /// <summary>合法組合與設計器上的名稱：本期、期初累計、期末累計、本年累計、年初至期初。</summary>
    public static readonly IReadOnlyList<ReportWindow> Allowed =
    [
        new(RangeStart, RangeEnd), new(Beginning, BeforeRangeStart), new(Beginning, RangeEnd),
        new(FiscalYearStart, RangeEnd), new(FiscalYearStart, BeforeRangeStart),
    ];

    public static bool IsValid(ReportWindow w) => Allowed.Any(a => a.From == w.From && a.To == w.To);

    /// <summary>沒設或等於本期。</summary>
    public static bool IsThisPeriod(ReportWindow? w) => w is null || (w.From == RangeStart && w.To == RangeEnd);

    /// <summary>依基準區間換算窗口；迄日早於起日（例如區間開始日就是會計年度第一天的「年初至期初」）時窗口為空。</summary>
    public static (DateOnly From, DateOnly ToInclusive) Resolve(ReportWindow? w, (DateOnly From, DateOnly ToInclusive) range, int fiscalYearStartMonth)
    {
        if (IsThisPeriod(w)) return range;
        var from = w!.From switch
        {
            Beginning => DateOnly.MinValue,
            FiscalYearStart => ReportDates.FiscalYearStart(range.From, fiscalYearStartMonth),
            _ => range.From,
        };
        var to = w.To == BeforeRangeStart ? range.From.AddDays(-1) : range.ToInclusive;
        return (from, to);
    }

    /// <summary>
    /// 一張報表所有量值的窗口分組：同一個窗口的量值一組，依第一次出現的順序，本期固定在最前面（沒有本期量值就沒有這一組）。
    /// 只有本期時回 null（不需要拆開計算）。
    /// </summary>
    public static IReadOnlyList<(ReportWindow? Window, IReadOnlyList<ReportMeasure> Measures)>? Plan(IReadOnlyList<ReportMeasure> measures)
    {
        if (measures.All(m => IsThisPeriod(m.Window))) return null;
        return measures.GroupBy(m => IsThisPeriod(m.Window) ? null : m.Window, WindowComparer.Instance)
            .OrderBy(g => g.Key is null ? 0 : 1)
            .Select(g => (g.Key, (IReadOnlyList<ReportMeasure>)g.ToList())).ToList();
    }

    private sealed class WindowComparer : IEqualityComparer<ReportWindow?>
    {
        public static readonly WindowComparer Instance = new();
        public bool Equals(ReportWindow? x, ReportWindow? y) => x?.From == y?.From && x?.To == y?.To;
        public int GetHashCode(ReportWindow? w) => HashCode.Combine(w?.From, w?.To);
    }
}
