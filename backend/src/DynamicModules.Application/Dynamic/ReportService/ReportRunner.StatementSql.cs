using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 列結構報表的資料庫端聚合（s3b4 設計 §8.3）。每個窗口一條主查詢：<c>GROUP BY</c> 欄分組鍵，每個「資料列 × 量值」是一個帶條件量值
/// （列條件是 <see cref="ReportSqlMeasure.Where"/>，與量值自己的條件併成 AND 清單）；每個展開列另一條查詢（有欄分組時再多一條依欄分組鍵與展開鍵的），
/// 列條件放在 <c>WHERE</c>。查詢數只看窗口數與展開列數，與資料列數無關。任何一處不能證明與記憶體路徑相同、或查詢太寬，就整張退回記憶體路徑。
/// </summary>
public partial class ReportRunner
{
    /// <summary>一條查詢最多的 SELECT 欄數（SQLite 預設上限 2000）；超過就退回記憶體路徑，不拆成隨列數增加的多條查詢。</summary>
    private const int MaxStatementSqlColumns = 1500;

    /// <summary>一條查詢最多的條件參數與謂詞估計量（SQLite 預設參數上限 32766，留餘裕）；超過退回記憶體路徑。</summary>
    private const int MaxStatementSqlComplexity = 12000;

    private static int SelectColumnsOf(ReportSqlMeasure m) => m.Kind switch
    {
        "sum" or "avg" => 3,
        "ratio" when m.HasWhere => 2,
        _ => 1,
    };

    /// <summary>量值用到的謂詞數與參數的粗估：帶條件的 sum、avg 謂詞用三次，其餘一次。</summary>
    private static int ComplexityOf(ReportSqlMeasure m)
    {
        static int Cost(ReportSqlCondition c) => 3 + c.Args.Count;
        var conditions = (m.Where ?? []).Select(Cost).Sum() + (m.Condition is { } cond ? Cost(cond) : 0);
        var uses = m.Kind is "sum" or "avg" ? 3 : m.Kind == "ratio" && m.HasWhere ? 2 : 1;
        return conditions * uses;
    }

    private async Task<ReportResult?> TryStatementSqlAsync(
        ReportDefinition d, IReadOnlyDictionary<string, Bound> bound, Side mainSide, Side? childSide, RunContext ctx, DateOnly basis,
        (DateOnly, DateOnly)? resolved, bool frozen, ReportAppliedRange? applied, List<string> reasons, WindowPlan? windows, CancellationToken ct)
    {
        if (d.Child is not null)
        {
            reasons.Add("mergedNotSupported");
            return null;
        }
        var layout = d.Layout!;
        var colGroups = ColumnGroupsOf(layout);
        var parts = windows is null
            ? [(Window: (ReportWindow?)null, Measures: (IReadOnlyList<ReportMeasure>)d.Measures, Range: resolved)]
            : windows.Parts.Select(p => (p.Window, p.Measures, Range: (ValueTuple<DateOnly, DateOnly>?)p.Range)).ToList();
        var dataLines = layout.Lines.Select((line, i) => (Line: line, Index: i)).Where(x => x.Line.Type == ReportLine.Types.Data).ToList();

        var baseParts = new List<ReportCalcResult>();
        var lineParts = dataLines.ToDictionary(x => x.Index, _ => new List<ReportCalcResult>());
        var expandParts = new Dictionary<int, List<ReportCalcResult>>();
        var columnExpandParts = new Dictionary<int, List<ReportCalcResult>>();

        // null 表示退回（原因已記錄）；TooMany、Timeout 直接是最終結果
        async Task<(ReportSqlOutcome? Outcome, ReportSqlQuery? Query, ReportResult? Final)> Execute(ReportSqlQuery? query)
        {
            if (query is null) return (null, null, null);
            if (await IndexGateAsync(query.Stamps, ct) is { } gate)
            {
                reasons.Add(gate);
                return (null, null, null);
            }
            var outcome = await queries.AggregateAsync(query, ct);
            if (outcome.FallbackReason == ReportSqlOutcome.TimeoutReason) return (null, null, SqlTimeoutResult(ctx.Lc, basis, frozen));
            if (outcome.FallbackReason is { } reason)
            {
                reasons.Add(reason);
                return (null, null, null);
            }
            // 分組數上限沿用記憶體路徑的 MaxRows，訊息相同
            if (outcome.Groups.Count > options.MaxRows)
                return (null, null, new ReportResult(TooManyState, messages.Get(ctx.Lc, ReportText.TooMany), "", [], null, null, null, false, basis, null, frozen,
                    Engine: "sql", FallbackReasons: []));
            return (outcome, query, null);
        }

        foreach (var (window, measures, range) in parts)
        {
            // ---- 主查詢：每個資料列 × 量值一個帶條件量值 ----
            {
                var planner = new SqlPlanner(bound, basis, ctx.BusinessOffset);
                var query = PlanStatementQuery(d, planner, mainSide, colGroups, range,
                    dataLines.Select(x => (Key: x.Index.ToString(System.Globalization.CultureInfo.InvariantCulture), x.Line, Where: true)).ToList(), measures);
                if (query is null)
                {
                    reasons.AddRange(planner.Reasons);
                    return null;
                }
                var (outcome, q, final) = await Execute(query);
                if (final is not null) return final;
                if (outcome is null) return null;
                var all = ToGroupResults(outcome.Groups, q!.Groups, q.Measures);
                var allTotal = MeasureValues(outcome.Total!, q.Measures);
                baseParts.Add(new ReportCalcResult(all.Select(g => g with { Values = new Dictionary<string, decimal?>() }).ToList(), new Dictionary<string, decimal?>(), false, (int)outcome.Total!.RowCount));
                foreach (var (line, i) in dataLines)
                {
                    var prefix = $"{i}:";
                    Dictionary<string, decimal?> Pick(IReadOnlyDictionary<string, decimal?> v) => measures.ToDictionary(m => m.Id, m => v.GetValueOrDefault(prefix + m.Id));
                    lineParts[i].Add(new ReportCalcResult([.. all.Select(g => g with { Values = Pick(g.Values) })], Pick(allTotal), false, (int)outcome.Total.RowCount));
                }
            }

            // ---- 展開列：列條件放 WHERE，依展開欄位（與欄分組鍵）分組 ----
            foreach (var (line, i) in dataLines.Where(x => x.Line.Expand is not null))
            {
                var expandGroup = new ReportGroup(line.Expand!.Field, null);
                var variants = new List<List<ReportGroup>> { new() { expandGroup } };
                if (colGroups.Count > 0) variants.Add([colGroups[0], expandGroup]);
                foreach (var groups in variants)
                {
                    var planner = new SqlPlanner(bound, basis, ctx.BusinessOffset);
                    var lineQuery = PlanStatementQuery(d, planner, mainSide, groups, range, [("", line, false)], measures);
                    if (lineQuery is null)
                    {
                        reasons.AddRange(planner.Reasons);
                        return null;
                    }
                    var (outcome, q, final) = await Execute(lineQuery);
                    if (final is not null) return final;
                    if (outcome is null) return null;
                    var calc = new ReportCalcResult(ToGroupResults(outcome.Groups, q!.Groups, q.Measures), MeasureValues(outcome.Total!, q.Measures), false, (int)outcome.Total!.RowCount);
                    var target = groups.Count == 1 ? expandParts : columnExpandParts;
                    if (!target.TryGetValue(i, out var list)) target[i] = list = [];
                    list.Add(calc);
                }
            }
        }

        var partMeasures = parts.Select(p => p.Measures).ToList();
        ReportCalcResult Combine(List<ReportCalcResult> calcs, IReadOnlyList<ReportMeasure> all, bool partsHaveMeasures = true) =>
            calcs.Count == 1 && windows is null ? calcs[0] : ReportCalculator.Merge(calcs, partsHaveMeasures ? partMeasures : [.. calcs.Select(_ => (IReadOnlyList<ReportMeasure>)[])], all, false, null);

        var lineResults = new ReportCalcResult?[layout.Lines.Count];
        var byExpand = new Dictionary<int, ReportCalcResult>();
        var byColumnAndExpand = new Dictionary<int, ReportCalcResult>();
        foreach (var (line, i) in dataLines)
        {
            // 改用數值欄位的列：窗口量值的 Id 不變，合併只看 Id 與種類，所以用原本的量值清單
            lineResults[i] = Combine(lineParts[i], d.Measures);
            if (expandParts.TryGetValue(i, out var e)) byExpand[i] = Combine(e, d.Measures);
            if (columnExpandParts.TryGetValue(i, out var ce)) byColumnAndExpand[i] = Combine(ce, d.Measures);
        }
        var baseCalc = Combine(baseParts, [], partsHaveMeasures: false);
        var calcAll = new StatementCalc(baseCalc, lineResults, byExpand, byColumnAndExpand);
        return AssembleStatement(d, calcAll, bound, mainSide, childSide, mainSide.Module, ctx, basis, frozen, applied, "sql", reasons, baseCalc.RowCount);
    }

    /// <summary>
    /// 規劃一條列結構查詢。<paramref name="lines"/>：主查詢是每個資料列各一組量值（Where 為真時列條件進量值的 Where）；展開查詢是單一列（Where 為假，列條件進查詢的 Filters）。
    /// 不能規劃（欄位、條件、量值種類不支援，或太寬）時回 null，原因在 planner.Reasons。
    /// </summary>
    private ReportSqlQuery? PlanStatementQuery(
        ReportDefinition d, SqlPlanner planner, Side mainSide, IReadOnlyList<ReportGroup> groups, (DateOnly From, DateOnly ToInclusive)? range,
        IReadOnlyList<(string Key, ReportLine Line, bool Where)> lines, IReadOnlyList<ReportMeasure> measures)
    {
        var reasons = planner.Reasons;
        var sqlGroups = new List<ReportSqlField>();
        foreach (var g in groups)
            if (planner.Field(g.Field, g.Bucket) is { } sf) sqlGroups.Add(sf);

        var sqlMeasures = new List<ReportSqlMeasure>();
        var filters = new List<ReportSqlCondition>();
        foreach (var (key, line, asWhere) in lines)
        {
            var lineConditions = new List<ReportSqlCondition>();
            foreach (var f in line.Filters ?? [])
                if (planner.Condition(f) is { } c) lineConditions.Add(c);
            if (!asWhere) filters.AddRange(lineConditions);
            foreach (var lineMeasure in MeasuresOf(measures, line))
            {
                // 來源筆數：SQL 路徑只有主模組（合併報表整張退回），加總的範圍就是符合條件的主記錄，換成既有的筆數量值
                var m = lineMeasure.Kind == ReportCalculator.SourceCountKind
                    ? lineMeasure with { Kind = lineMeasure.Condition is null ? "countMain" : "countIf", Field = null }
                    : lineMeasure;
                // median 要排序全部值，不是 SQL 能精確聚合的形狀，退回記憶體路徑
                if (m.Kind == "median") { reasons.Add("measureNotSupported:median"); continue; }
                ReportSqlField? mf = null;
                ReportSqlCondition? cond = null;
                var conditioned = m.Kind is "ratio" or "countIf" || (m.Kind is "sum" or "avg" && m.Condition is not null);
                if (conditioned) cond = planner.Condition(m.Condition!);
                var usesField = m.Kind is not ("ratio" or "countIf") && m.Field is not null;   // ratio、countIf 只看條件，帶了欄位也忽略
                if (usesField) mf = planner.Field(m.Field!, checkText: false);
                if ((conditioned && cond is null) || (usesField && mf is null)) continue;
                sqlMeasures.Add(new ReportSqlMeasure(key.Length == 0 ? m.Id : $"{key}:{m.Id}", m.Kind, mf, cond, asWhere && lineConditions.Count > 0 ? lineConditions : null));
            }
        }

        foreach (var f in d.Filters)
            if (planner.Condition(f) is { } c) filters.Add(c);
        if (range is { } w && d.PrimaryDateField is not null && planner.Field(d.PrimaryDateField, checkText: false) is { } df)
            filters.Add(new(df, ReportSqlOp.Range, [w.From.ToDateTime(TimeOnly.MinValue), w.ToInclusive.AddDays(1).ToDateTime(TimeOnly.MinValue)]));

        if (reasons.Count > 0) return null;
        if (sqlMeasures.Sum(SelectColumnsOf) > MaxStatementSqlColumns || sqlMeasures.Sum(ComplexityOf) > MaxStatementSqlComplexity)
        {
            reasons.Add("statementTooWide");
            return null;
        }
        return new ReportSqlQuery(new ReportSqlScope(mainSide.Module.Id, mainSide.Perms!.RowsScope(mainSide.Module)), sqlGroups, sqlMeasures, filters,
            [.. planner.Checks], [.. planner.Stamps], options.MaxRows);
    }
}
