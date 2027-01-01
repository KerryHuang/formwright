using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.ReportService;

public partial class ReportRunner
{
    private static readonly IReadOnlyList<string> AdditiveKinds = ReportRanking.AdditiveKinds;

    /// <summary>
    /// 儀表板卡片的執行：<see cref="RunAsync"/> 加上卡片選項（spec §4）。前 N 名與累計占比靠排序後的分組，期間比較每期各跑一次，
    /// 所以每期都走相同的去重與權限。非 ok 的結果（無權限、欄位失效…）原樣回傳，不帶選項。
    /// 卡片的 TopN 覆寫報表自己的 topN（s3b3 §6.4、D-20）：範圍是全部分組、不併「其他」、並列一起列出，排名用 <see cref="ReportRanking"/> 與報表層同一套。
    /// 報表開了小計時前 N 名與累計占比都不適用（兩者假設扁平清單），卡片的這兩個選項略過。
    /// </summary>
    public async Task<ReportResult> RunCardAsync(ReportDefinition d, ReportRunOptions o, CancellationToken ct)
    {
        o = Granted(o);
        var first = d.Measures.FirstOrDefault();
        if (d.Subtotals) o = o with { TopN = null, Cumulative = false };
        // 卡片的前 N 名取代報表的前 N 名：報表層先不截斷，下面用卡片的 N 重排
        if (o.TopN is not null && d.TopN is not null) d = d with { TopN = null };
        var options = o;
        // 累計占比要依數值由大到小；只設前 N 名又沒有任何排序時，也以第一個量值由大到小，否則「前 N 名」沒有意義
        if (first is not null && (o.Cumulative || (o.TopN is not null && o.SortKey is null && d.Sort.Count == 0)))
            options = o with { SortKey = first.Id, SortDesc = true };

        var result = await RunAsync(d, options, ct);
        if (result.State is not ("ok" or "empty")) return result;

        if (result.Groups is { } groups && first is not null)
        {
            // 累計占比的分母是全部分組（不是前 N 名的），所以要在截斷前算
            var all = groups.Sum(g => g.Values.GetValueOrDefault(first.Id) ?? 0);
            // 報表自己設了前 N 名而卡片沒設：結果已被截掉，分母要改用不截斷的全部分組合計（手冊：分母不受前 N 名影響）
            if (o.Cumulative && o.TopN is null && d.TopN is not null && AdditiveKinds.Contains(first.Kind)
                && await RunCoreAsync(d with { TopN = null }, options, ct) is { State: "ok", Groups: { } fullGroups })
                all = fullGroups.Sum(g => g.Values.GetValueOrDefault(first.Id) ?? 0);
            if (o.TopN is { } top)
            {
                var (by, desc) = CardRankBy(d, options, first);
                var ranks = ReportRanking.TopRanks([.. groups.Select(g => g.Values.GetValueOrDefault(by.Id))], top, desc);
                groups = [.. groups.Select((g, i) => (Group: g, Rank: ranks[i])).Where(x => x.Rank is not null).Select(x => x.Group with { Rank = x.Rank })];
                result = result with { Groups = groups };
            }
            if (o.Cumulative && AdditiveKinds.Contains(first.Kind))
                result = result with { Cumulative = ReportCardMath.CumulativePercent([.. groups.Select(g => g.Values.GetValueOrDefault(first.Id))], all) };
        }

        if (o.ComparePeriods is { } periods && first is not null && d.PrimaryDateField is not null
            && (o.RangeOverride ?? d.DateRange) is { } range && result.Total is { } total)
            result = result with { Compare = await CompareAsync(d, o, first, range, periods, result.BasisDate, total, ct) };
        return result;
    }

    /// <summary>卡片前 N 名依哪個量值、哪個方向排：卡片排序鍵是量值就用它，否則報表第一個排序鍵是量值就用它，再沒有就第一個量值由大到小。</summary>
    private static (ReportMeasure By, bool Desc) CardRankBy(ReportDefinition d, ReportRunOptions options, ReportMeasure first)
    {
        if (options.SortKey is { } key && d.Measures.FirstOrDefault(m => m.Id == key) is { } picked) return (picked, options.SortDesc);
        if (options.SortKey is null && d.Sort.FirstOrDefault() is { } sort && d.Measures.FirstOrDefault(m => m.Id == sort.Key) is { } reportPicked)
            return (reportPicked, sort.Desc);
        return (first, true);
    }

    private async Task<ReportCompare?> CompareAsync(
        ReportDefinition d, ReportRunOptions o, ReportMeasure measure, ReportDateRange range, int periods, DateOnly basis,
        IReadOnlyDictionary<string, decimal?> total, CancellationToken ct)
    {
        var additive = AdditiveKinds.Contains(measure.Kind);
        decimal? Value(IReadOnlyDictionary<string, decimal?>? t) => t?.GetValueOrDefault(measure.Id) ?? (additive ? 0 : null);
        if (Value(total) is not { } current) return null;

        var previous = new List<decimal>();
        var weekStart = PolicyCatalog.WeekStartOf(await policies.ChoiceAsync(PolicyCatalog.CalendarWeekStart, null, ct));
        foreach (var window in ReportCardMath.PreviousWindows(range, basis, periods, weekStart, await FiscalStartMonthAsync(ct)))
        {
            var run = await RunCoreAsync(d, new ReportRunOptions(null, null, o.Locale, Window: window, ForExport: o.ForExport, Grants: o.Grants), ct);
            if (run.State is not ("ok" or "empty")) return null;
            if (Value(run.Total) is { } value) previous.Add(value);
        }
        var (average, delta) = ReportCardMath.Compare(current, previous);
        return new ReportCompare(average, delta);
    }
}
