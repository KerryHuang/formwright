using DynamicModules.Domain.ValueObjects;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 列結構報表（損益表式，s3b4 設計 §8）。每個資料列（與展開列）改寫成一份一般的聚合報表定義（列條件併進報表條件、欄分組與展開欄位當分組）交給 <see cref="RunAsync"/>，
/// 所以授權、欄位綁定、窗口、SQL 與記憶體兩條路徑、去重與權限遮蔽全部沿用同一套，兩條路徑的結果一定逐格相同（T-ST7）；
/// 公式列最後在 C# 以 decimal 逐欄計算（<see cref="StatementFormulas"/>）。任何一個子執行不是 ok／empty（無權限、欄位已不存在…）整張原樣回傳，不回部分結果。
/// 代價：查詢數＝資料列數與展開列數的總和（設計 §8.3 預期的是一個窗口一條查詢），壓測見 Benchmark。
/// </summary>
public partial class ReportRunner
{
    /// <summary>欄分組的「合計」欄的鍵。</summary>
    public const string TotalColumnKey = "__total";

    private static bool IsAdditiveEmpty(string kind) => kind is "countMain" or "countChild" or "countIf";

    private static ReportDefinition SubDefinition(ReportDefinition d, ReportLine? line, List<ReportGroup> groups)
    {
        var filters = line?.Filters is { Count: > 0 } extra ? [.. d.Filters, .. extra] : d.Filters;
        var valueField = line?.ValueField;
        var measures = valueField is null ? d.Measures
            : [.. d.Measures.Select(m => m.Kind is "sum" or "avg" or "median" or "min" or "max" ? m with { Field = valueField } : m)];
        return d with { Layout = null, Groups = groups, Filters = filters, Measures = measures, Sort = [], Subtotals = false, TopN = null, Viz = "table", Columns = [] };
    }

    private static ReportRunOptions SubOptions(ReportRunOptions o) => o with { DrillGroupKeys = null, DrillLine = null, DrillMeasureId = null, SortKey = null };

    private static bool Usable(ReportResult r) => r.State is "ok" or "empty";

    private async Task<ReportResult> RunStatementAsync(
        ReportDefinition d, ReportRunOptions o, DateOnly basis, bool frozen, LocaleContext lc, CancellationToken ct)
    {
        var layout = d.Layout!;
        if (o.DrillLine is { } drill) return await DrillStatementAsync(d, o, drill, ct);
        if (layout.Kind != ReportLayout.Kinds.Statement || d.Measures.Count == 0 || d.Groups.Count > 0)
            return FailResult(FieldMissingState, messages.Get(lc, ReportText.FieldGone), basis, frozen);

        var colGroup = layout.ColumnGroup;
        List<ReportGroup> colGroups = colGroup is null ? [] : [new ReportGroup(colGroup.Field, colGroup.Bucket)];
        var sub = SubOptions(o);
        var runs = new List<ReportResult>();
        async Task<ReportResult> Run(ReportLine? line, List<ReportGroup> groups)
        {
            var run = await RunAsync(SubDefinition(d, line, groups), sub, ct);
            runs.Add(run);
            return run;
        }

        // 基準執行：欄清單、欄名與整張的狀態
        var baseRun = await Run(null, colGroups);
        if (!Usable(baseRun)) return baseRun;
        var measureColumns = baseRun.Columns.Where(c => c.Role == "measure").ToDictionary(c => c.Key);
        List<StatementColumn> columns;
        if (colGroup is null)
            columns = [.. d.Measures.Select(m => new StatementColumn(m.Id, measureColumns[m.Id].Label, m.Id, measureColumns[m.Id].ValueType, measureColumns[m.Id].Decimals))];
        else
        {
            var m0 = d.Measures[0];
            var type = measureColumns[m0.Id];
            columns = [.. baseRun.Groups!.Select(g => new StatementColumn(g.GroupKeys[0], g.GroupLabels[0], m0.Id, type.ValueType, type.Decimals)),
                new StatementColumn(TotalColumnKey, messages.Get(lc, ReportText.ExportTotalColumn), m0.Id, type.ValueType, type.Decimals)];
        }
        var width = columns.Count;
        var colIndex = columns.Select((c, i) => (c.Key, i)).ToDictionary(x => x.Key, x => x.i);

        decimal?[] Blank() => [.. columns.Select(c => (decimal?)(IsAdditiveEmpty(d.Measures.First(m => m.Id == c.MeasureId).Kind) ? 0 : null))];
        decimal?[] Negated(decimal?[] v, bool negate) => negate ? [.. v.Select(x => x is { } n ? -n : (decimal?)null)] : v;

        var data = new decimal?[layout.Lines.Count][];
        var expandChildren = new Dictionary<int, List<(string Key, string Label, decimal?[] Values)>>();
        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var line = layout.Lines[i];
            if (line.Type != ReportLine.Types.Data) continue;
            var negate = line.Negate;

            // 資料列本身：欄分組時依欄分組的各組加「合計」欄（Total），否則每個量值一欄（Total）
            var run = await Run(line, colGroups);
            if (!Usable(run)) return run;
            decimal?[] values;
            if (colGroup is null) values = [.. d.Measures.Select(m => run.Total!.GetValueOrDefault(m.Id))];
            else
            {
                values = Blank();
                foreach (var g in run.Groups!)
                    if (colIndex.TryGetValue(g.GroupKeys[0], out var ci)) values[ci] = g.Values.GetValueOrDefault(columns[ci].MeasureId);
                values[width - 1] = run.Total!.GetValueOrDefault(d.Measures[0].Id);
            }
            data[i] = Negated(values, negate);

            if (line.Expand is not { } expand) continue;
            var expandGroup = new ReportGroup(expand.Field, null);
            var byExpand = await Run(line, [expandGroup]);
            if (!Usable(byExpand)) return byExpand;
            var byColumnAndExpand = colGroup is null ? null : await Run(line, [colGroups[0], expandGroup]);
            if (byColumnAndExpand is not null && !Usable(byColumnAndExpand)) return byColumnAndExpand;

            var children = new List<(string, string, decimal?[])>();
            foreach (var g in byExpand.Groups!)
            {
                decimal?[] child;
                if (colGroup is null) child = [.. d.Measures.Select(m => g.Values.GetValueOrDefault(m.Id))];
                else
                {
                    child = Blank();
                    foreach (var cg in byColumnAndExpand!.Groups!.Where(x => x.GroupKeys[1] == g.GroupKeys[0]))
                        if (colIndex.TryGetValue(cg.GroupKeys[0], out var ci)) child[ci] = cg.Values.GetValueOrDefault(columns[ci].MeasureId);
                    child[width - 1] = g.Values.GetValueOrDefault(d.Measures[0].Id);
                }
                child = Negated(child, negate);
                if (expand.HideZero && child.All(v => v is null or 0)) continue;
                children.Add((g.GroupKeys[0], g.GroupLabels[0], child));
            }
            expandChildren[i] = children;
        }

        var all = StatementFormulas.Evaluate(layout.Lines, data, width);
        var lines = new List<StatementLine>();
        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var line = layout.Lines[i];
            var values = line.Type == ReportLine.Types.Heading ? [] : (IReadOnlyList<decimal?>)all[i]!;
            var children = expandChildren.TryGetValue(i, out var c)
                ? c.Select(x => new StatementLine(line.Id, ReportLine.Types.Data, x.Label, Math.Min(line.Indent + 1, ReportLine.MaxIndent), false,
                    line.Format ?? "number", line.Decimals, x.Values, x.Key)).ToList()
                : null;
            lines.Add(new StatementLine(line.Id, line.Type, line.Label.Resolve(lc), line.Indent, line.Bold, line.Format ?? "number", line.Decimals, values,
                Children: children));
        }

        var engines = runs.Select(r => r.Engine).Distinct().ToList();
        return baseRun with
        {
            Groups = null, Total = null, Columns = [], Cumulative = null, Compare = null, DetailRows = null, DetailTotal = null, DedupedNote = false,
            Engine = engines is ["sql"] ? "sql" : "memory",
            FallbackReasons = [.. runs.SelectMany(r => r.FallbackReasons ?? []).Distinct()],
            Statement = new ReportStatement(columns, lines), Subtotals = null, Others = null,
        };
    }

    /// <summary>下鑽一格：符合「報表條件 ∧ 列條件 ∧ 欄分組鍵 ∧ 展開鍵 ∧ 量值窗口」的記錄（設計 §8.5）；標題列、公式列沒有下鑽。</summary>
    private async Task<ReportResult> DrillStatementAsync(ReportDefinition d, ReportRunOptions o, StatementDrill drill, CancellationToken ct)
    {
        var layout = d.Layout!;
        var line = layout.Lines.FirstOrDefault(l => l.Id == drill.LineId && l.Type == ReportLine.Types.Data);
        var groups = new List<ReportGroup>();
        var keys = new List<string>();
        if (layout.ColumnGroup is { } col && drill.ColumnKey is { } colKey && colKey != TotalColumnKey)
        {
            groups.Add(new ReportGroup(col.Field, col.Bucket));
            keys.Add(colKey);
        }
        if (line?.Expand is { } expand && drill.ExpandKey is { } expandKey)
        {
            groups.Add(new ReportGroup(expand.Field, null));
            keys.Add(expandKey);
        }
        var definition = SubDefinition(d, line, groups);
        // 沒有自訂明細欄時，帶出主要日期、列條件用到的欄位、改用的數值欄位與量值欄位
        var columns = d.Columns.Count > 0 ? d.Columns : [.. new[] { d.PrimaryDateField }.Concat(line?.Filters?.Select(f => f.Field) ?? [])
            .Append(line?.ValueField).Concat(definition.Measures.Select(m => m.Field)).Where(r => r is not null).Select(r => r!).DistinctBy(ReportCalculator.KeyOf)];
        var result = await RunAsync(definition with { Columns = columns }, SubOptions(o) with { DrillGroupKeys = line is null ? [""] : keys, DrillMeasureId = drill.MeasureId }, ct);
        return result;
    }
}
