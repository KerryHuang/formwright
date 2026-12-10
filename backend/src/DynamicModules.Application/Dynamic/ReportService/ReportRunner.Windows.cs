using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 量值的期間基準（s3b4 設計 §7）：依「不同的窗口」各算一次再依分組鍵合併（D-14）。
/// SQL 路徑每個窗口一條聚合查詢（含前綴查詢），記憶體路徑載入一次、每個窗口各自篩列後計算；兩條路徑共用 <see cref="ReportCalculator.Merge"/>。
/// </summary>
public partial class ReportRunner
{
    /// <summary>窗口的執行計畫：Parts 是每個窗口與它的量值、換算後的日期範圍；Base 是報表自己的區間；Union 是載入與篩列用、涵蓋所有窗口的範圍。</summary>
    private sealed record WindowPlan(
        IReadOnlyList<(ReportWindow? Window, IReadOnlyList<ReportMeasure> Measures, (DateOnly From, DateOnly To) Range)> Parts,
        (DateOnly From, DateOnly To) Base, (DateOnly From, DateOnly To) Union);

    /// <summary>
    /// 量值有非本期的窗口時的前置：換出基準區間與計畫。下鑽改成固定窗口的一般執行（點哪個量值就用它的窗口，沒指定用本期）。
    /// 沒有主要日期欄位或日期區間時回 null（呼叫端回「需要日期區間」）。
    /// </summary>
    private async Task<(ReportDefinition D, ReportRunOptions O, WindowPlan? Plan)?> PlanWindowsAsync(
        ReportDefinition d, ReportRunOptions o, DateOnly basis, CancellationToken ct)
    {
        var (_, resolved, _) = await ResolveRangeAsync(d, o, basis, ct);
        if (resolved is not { } baseRange) return null;
        var fiscal = await FiscalStartMonthAsync(ct);

        if (o.DrillGroupKeys is not null)
        {
            var window = d.Measures.FirstOrDefault(m => m.Id == o.DrillMeasureId)?.Window;
            return (d with { Measures = [.. d.Measures.Select(m => m with { Window = null })] },
                o with { Window = ReportWindows.Resolve(window, baseRange, fiscal), DrillMeasureId = null }, null);
        }

        var parts = ReportWindows.Plan(d.Measures)!
            .Select(p => (p.Window, p.Measures, Range: ReportWindows.Resolve(p.Window, baseRange, fiscal))).ToList();
        var union = (From: parts.Min(p => p.Range.From), To: parts.Max(p => p.Range.ToInclusive));
        // 窗口用 Window 為 null 的量值算（本期）；計算時各量值的窗口已由 parts 決定，不再看量值上的設定
        return (d, o, new WindowPlan(parts, baseRange, union));
    }

    /// <summary>記憶體路徑：每個窗口篩出自己的列各算一次，再合併。</summary>
    private static ReportCalcResult CalculateWindowed(
        IReadOnlyList<ReportRow> rows, IReadOnlyList<ReportGroup> groups, ReportDefinition d, WindowPlan plan,
        Func<ReportFilter, ReportCell, bool> matches, bool multiGroup)
    {
        var dateKey = ReportCalculator.KeyOf(d.PrimaryDateField!);
        var parts = plan.Parts.Select(p =>
        {
            var inWindow = rows.Where(r => ReportDates.Contains(p.Range, r.Cells[dateKey])).ToList();
            return ReportCalculator.Calculate(inWindow, groups, p.Measures, d.Child is not null, matches, multiGroup);
        }).ToList();
        return ReportCalculator.Merge(parts, [.. plan.Parts.Select(p => p.Measures)], d.Measures,
            ReportCalculator.NeedsDedupedNote(d.Measures, d.Child is not null, multiGroup), matches);
    }
}
