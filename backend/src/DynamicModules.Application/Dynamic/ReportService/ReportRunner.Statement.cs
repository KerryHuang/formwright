using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Reports;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 列結構報表（損益表式，s3b4 設計 §8）。授權、欄位綁定與資料範圍照一般報表只做一次，資料也只載入一次（同一份資料快照）：
/// 記憶體路徑對每個資料列用「報表條件加列條件」重新組列、對每欄呼叫 <see cref="ReportCalculator.Calculate"/>（有欄分組時以欄分組為唯一分組），
/// 展開列在篩過的列上依展開欄位分組；SQL 路徑每個窗口一條查詢（列條件是帶條件量值），每個展開列另一條（見 <c>ReportRunner.StatementSql</c>）。
/// 公式列最後在 C# 以 decimal 逐欄計算（<see cref="StatementFormulas"/>）。兩條路徑都產生 <see cref="StatementCalc"/>，由 <see cref="AssembleStatement"/> 組成同一種結果，
/// 所以逐格相同（T-ST7）。查詢數與資料列數無關。
/// </summary>
public partial class ReportRunner
{
    /// <summary>欄分組的「合計」欄的鍵。</summary>
    public const string TotalColumnKey = "__total";

    private static bool IsAdditiveEmpty(string kind) => kind is "countMain" or "countChild" or "countIf";

    private static ReportDefinition SubDefinition(ReportDefinition d, ReportLine? line, List<ReportGroup> groups)
    {
        var filters = line?.Filters is { Count: > 0 } extra ? [.. d.Filters, .. extra] : d.Filters;
        return d with { Layout = null, Groups = groups, Filters = filters, Measures = MeasuresOf(d.Measures, line), Sort = [], Subtotals = false, TopN = null, Viz = "table", Columns = [] };
    }

    /// <summary>資料列改用另一個數值欄位時，加總、平均、中位數、最小、最大與伴隨的來源筆數換成它；其餘量值照舊。</summary>
    private static List<ReportMeasure> MeasuresOf(IReadOnlyList<ReportMeasure> measures, ReportLine? line) =>
        line?.ValueField is { } valueField
            ? [.. measures.Select(m => m.Kind is "sum" or "avg" or "median" or "min" or "max" or ReportCalculator.SourceCountKind ? m with { Field = valueField } : m)]
            : [.. measures];

    /// <summary>
    /// 每個加總量值加一個伴隨量值（<see cref="ReportCalculator.SourceCountKind"/>，欄位與條件同加總），數加總實際會看的來源記錄筆數，
    /// 讓組裝分得出零筆來源（公式當 0）與有來源但數值全部缺漏（未知，公式空白）（s3c I-59）。伴隨量值的 Id 避開所有公開量值 Id，
    /// 記在 <see cref="ReportDefinition.SourceCounts"/>（不序列化），組裝只移除那裡列的量值。
    /// </summary>
    private static ReportDefinition WithSourceCounts(ReportDefinition d)
    {
        var used = d.Measures.Select(m => m.Id).ToHashSet(StringComparer.Ordinal);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var companions = new List<ReportMeasure>();
        foreach (var sum in d.Measures.Where(m => m.Kind == "sum"))
        {
            var id = $"__sourceCount:{sum.Id}";
            while (!used.Add(id)) id += "_";
            map[sum.Id] = id;
            companions.Add(sum with { Id = id, Kind = ReportCalculator.SourceCountKind });
        }
        return d with { Measures = [.. d.Measures, .. companions], SourceCounts = map };
    }

    /// <summary>組裝用：拿掉本次產生的伴隨量值，留下公開量值與「加總 Id → 伴隨 Id」。</summary>
    private static (ReportDefinition Public, IReadOnlyDictionary<string, string> SourceCounts) WithoutSourceCounts(ReportDefinition d)
    {
        var map = d.SourceCounts ?? new Dictionary<string, string>();
        var internalIds = map.Values.ToHashSet(StringComparer.Ordinal);
        return (d with { Measures = [.. d.Measures.Where(m => !internalIds.Contains(m.Id))], SourceCounts = null }, map);
    }

    private static ReportRunOptions SubOptions(ReportRunOptions o) => o with { DrillGroupKeys = null, DrillLine = null, DrillMeasureId = null, SortKey = null };

    /// <summary>兩條路徑算完交給組裝的資料：欄清單來源（Base）、每個資料列（依欄分組，沒有欄分組時只有 Total）、展開列。</summary>
    /// <param name="Base">依欄分組、不帶列條件的分組結果（只用分組鍵與列數；欄的順序與標籤由它決定）。</param>
    /// <param name="Lines">依列的位置；標題列與公式列為 null。</param>
    /// <param name="ByExpand">依列的位置：只依展開欄位分組。</param>
    /// <param name="ByColumnAndExpand">依列的位置：依欄分組鍵與展開欄位（鍵順序是欄在前）；沒有欄分組時為空。</param>
    private sealed record StatementCalc(
        ReportCalcResult Base, IReadOnlyList<ReportCalcResult?> Lines,
        IReadOnlyDictionary<int, ReportCalcResult> ByExpand, IReadOnlyDictionary<int, ReportCalcResult> ByColumnAndExpand);

    private static List<ReportGroup> ColumnGroupsOf(ReportLayout layout) =>
        layout.ColumnGroup is { } colGroup ? [new ReportGroup(colGroup.Field, colGroup.Bucket, AgeBreaks: colGroup.AgeBreaks)] : [];

    private async Task<ReportResult> RunStatementAsync(
        ReportDefinition d, ReportRunOptions o, DateOnly basis, bool frozen, LocaleContext lc, CancellationToken ct, DecimalsProbe? probe)
    {
        var layout = d.Layout!;
        if (o.DrillLine is { } drill) return await DrillStatementAsync(d, o, drill, ct);
        if (layout.Kind != ReportLayout.Kinds.Statement || d.Measures.Count == 0 || d.Groups.Count > 0 || !ReportDatasets.IsModule(d.Dataset))
            return FailResult(FieldMissingState, messages.Get(lc, ReportText.FieldGone), basis, frozen);

        d = WithSourceCounts(d);
        var sub = SubOptions(o);
        WindowPlan? windows = null;
        if (d.Measures.Any(m => !ReportWindows.IsThisPeriod(m.Window)))
        {
            var planned = await PlanWindowsAsync(d, sub, basis, ct);
            if (planned is null) return FailResult(FieldMissingState, messages.Get(lc, MessageText.ReportWindowNeedsRange), basis, frozen);
            (_, sub, windows) = planned.Value;
        }

        var load = await LoadModuleAsync(d, sub, basis, frozen, lc, systemPolicy.BusinessOffset, windows, ct, probe);
        if (load.Done is { } done) return done;
        var source = load.Rows!;
        var calc = CalculateStatement(d, source, windows, basis);
        return AssembleStatement(d, calc, source.Bound, source.Main, source.Child, source.RowModule, source.Ctx, basis, frozen, source.Applied,
            "memory", source.FallbackReasons, source.Rows.Count);
    }

    /// <summary>記憶體路徑：同一份資料，每個資料列各自篩列後計算；有窗口時每個窗口各算一次再合併（沿用 <see cref="CalculateWindowed"/>）。</summary>
    private StatementCalc CalculateStatement(ReportDefinition d, SourceRows source, WindowPlan? windows, DateOnly basis)
    {
        var layout = d.Layout!;
        var colGroups = ColumnGroupsOf(layout);
        Func<ReportFilter, ReportCell, bool> matches = (f, c) => Matches(f, c, basis, source.Ctx.BusinessOffset);

        ReportCalcResult Calc(List<ReportRow> rows, ReportLine? line, List<ReportGroup> groups)
        {
            var definition = SubDefinition(d, line, groups);
            var multiGroup = groups.Any(g => source.Bound[ReportCalculator.KeyOf(g.Field)].Field.Type == FieldType.MultiEnum);
            if (windows is null) return ReportCalculator.Calculate(rows, groups, definition.Measures, d.Child is not null, matches, multiGroup);
            var plan = windows with { Parts = [.. windows.Parts.Select(p => (p.Window, (IReadOnlyList<ReportMeasure>)MeasuresOf(p.Measures, line), p.Range))] };
            return CalculateWindowed(rows, groups, definition, plan, matches, multiGroup);
        }

        var baseCalc = Calc(source.Rows, null, colGroups);
        var lines = new ReportCalcResult?[layout.Lines.Count];
        var byExpand = new Dictionary<int, ReportCalcResult>();
        var byColumnAndExpand = new Dictionary<int, ReportCalcResult>();
        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var line = layout.Lines[i];
            if (line.Type != ReportLine.Types.Data) continue;
            var rows = line.Filters is { Count: > 0 } ? source.RowsFor!([.. d.Filters, .. line.Filters]) : source.Rows;
            lines[i] = Calc(rows, line, colGroups);
            if (line.Expand is not { } expand) continue;
            var expandGroup = new ReportGroup(expand.Field, null);
            byExpand[i] = Calc(rows, line, [expandGroup]);
            if (colGroups.Count > 0) byColumnAndExpand[i] = Calc(rows, line, [colGroups[0], expandGroup]);
        }
        return new StatementCalc(baseCalc, lines, byExpand, byColumnAndExpand);
    }

    /// <summary>兩條路徑共用：欄清單與順序、每列每欄的值（反號、空白補齊）、展開子列、公式列，組成結果。</summary>
    private ReportResult AssembleStatement(
        ReportDefinition d, StatementCalc calc, IReadOnlyDictionary<string, Bound> bound, Side mainSide, Side? childSide, Module rowModule,
        RunContext ctx, DateOnly basis, bool frozen, ReportAppliedRange? applied, string engine, List<string> fallbackReasons, int rowCount)
    {
        // 伴隨的來源筆數只用來判斷公式運算元，不成為欄
        (d, var sourceIds) = WithoutSourceCounts(d);
        decimal SourcesOf(IReadOnlyDictionary<string, decimal?> values, string measureId) =>
            sourceIds.TryGetValue(measureId, out var sid) ? values.GetValueOrDefault(sid) ?? 0 : 0;
        var layout = d.Layout!;
        var lc = ctx.Lc;
        var colGroup = layout.ColumnGroup;
        var colGroups = ColumnGroupsOf(layout);

        // 欄清單：欄名來自量值，欄分組時各組依一般分組的排序與標籤，最後一欄是合計
        var measureColumns = d.Measures.ToDictionary(m => m.Id, m => MeasureColumn(m, bound, mainSide, childSide, ctx.Display));
        List<StatementColumn> columns;
        if (colGroup is null)
            columns = [.. d.Measures.Select(m => new StatementColumn(m.Id, measureColumns[m.Id].Label, m.Id, measureColumns[m.Id].ValueType, measureColumns[m.Id].Decimals))];
        else
        {
            var m0 = d.Measures[0];
            var type = measureColumns[m0.Id];
            var baseGroups = Structure(SubDefinition(d, null, colGroups), calc.Base.Groups, null, calc.Base.Total, false, bound, ctx).Groups;
            columns = [.. baseGroups.Select(g => new StatementColumn(g.GroupKeys[0], g.GroupLabels[0], m0.Id, type.ValueType, type.Decimals)),
                new StatementColumn(TotalColumnKey, messages.Get(lc, ReportText.ExportTotalColumn), m0.Id, type.ValueType, type.Decimals)];
        }
        var width = columns.Count;
        var colIndex = columns.Select((c, i) => (c.Key, i)).ToDictionary(x => x.Key, x => x.i);

        decimal?[] Blank() => [.. columns.Select(c => (decimal?)(IsAdditiveEmpty(d.Measures.First(m => m.Id == c.MeasureId).Kind) ? 0 : null))];
        decimal?[] Negated(decimal?[] v, bool negate) => negate ? [.. v.Select(x => x is { } n ? -n : (decimal?)null)] : v;

        var data = new decimal?[layout.Lines.Count][];
        var dataSources = new decimal[layout.Lines.Count][];
        var expandChildren = new Dictionary<int, List<(string Key, string Label, decimal?[] Values)>>();
        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var line = layout.Lines[i];
            if (line.Type != ReportLine.Types.Data) continue;
            var negate = line.Negate;

            // 資料列本身：欄分組時依欄分組的各組加「合計」欄（Total），否則每個量值一欄（Total）
            var run = calc.Lines[i]!;
            decimal?[] values;
            var sources = new decimal[width];   // 加總欄的來源筆數；沒有這一組的欄是零筆
            if (colGroup is null)
            {
                values = [.. d.Measures.Select(m => run.Total.GetValueOrDefault(m.Id))];
                sources = [.. d.Measures.Select(m => SourcesOf(run.Total, m.Id))];
            }
            else
            {
                values = Blank();
                foreach (var g in run.Groups)
                    if (colIndex.TryGetValue(g.GroupKeys[0], out var ci))
                    {
                        values[ci] = g.Values.GetValueOrDefault(columns[ci].MeasureId);
                        sources[ci] = SourcesOf(g.Values, columns[ci].MeasureId);
                    }
                values[width - 1] = run.Total.GetValueOrDefault(d.Measures[0].Id);
                sources[width - 1] = SourcesOf(run.Total, d.Measures[0].Id);
            }
            data[i] = Negated(values, negate);
            dataSources[i] = sources;

            if (line.Expand is not { } expand) continue;
            var expandGroup = new ReportGroup(expand.Field, null);
            var byExpand = calc.ByExpand[i];
            var expandGroups = Structure(SubDefinition(d, line, [expandGroup]), byExpand.Groups, null, byExpand.Total, false, bound, ctx).Groups;
            var byColumnAndExpand = colGroup is null ? null : calc.ByColumnAndExpand[i];

            var children = new List<(string, string, decimal?[])>();
            foreach (var g in expandGroups)
            {
                decimal?[] child;
                if (colGroup is null) child = [.. d.Measures.Select(m => g.Values.GetValueOrDefault(m.Id))];
                else
                {
                    child = Blank();
                    foreach (var cg in byColumnAndExpand!.Groups.Where(x => x.GroupKeys[1] == g.GroupKeys[0]))
                        if (colIndex.TryGetValue(cg.GroupKeys[0], out var ci)) child[ci] = cg.Values.GetValueOrDefault(columns[ci].MeasureId);
                    child[width - 1] = g.Values.GetValueOrDefault(d.Measures[0].Id);
                }
                child = Negated(child, negate);
                if (expand.HideZero && child.All(v => v is null or 0)) continue;
                children.Add((g.GroupKeys[0], g.GroupLabels[0], child));
            }
            expandChildren[i] = children;
        }

        // 公式引用資料列時，加總量值零筆來源（空集合的和）當 0，公式照算（s3c I-59：某一列本期沒有資料，引用它的公式不跟著空白）；
        // 有來源記錄但數值全部未填或不可計算是未知，公式仍空白，不把未知當 0。資料列本身照常顯示空白。
        // 平均、中位數、最小、最大沒有資料就沒有值，仍是空白
        var sumColumn = columns.Select(c => d.Measures.First(m => m.Id == c.MeasureId).Kind == "sum").ToArray();
        var operands = data.Select((row, i) => row is null ? null
            : row.Select((v, c) => v ?? (sumColumn[c] && dataSources[i]![c] == 0 ? 0m : null)).ToArray()).ToArray();
        var all = StatementFormulas.Evaluate(layout.Lines, operands, width);
        var lines = new List<StatementLine>();
        for (var i = 0; i < layout.Lines.Count; i++)
        {
            var line = layout.Lines[i];
            var values = line.Type == ReportLine.Types.Heading ? [] : (IReadOnlyList<decimal?>)(line.Type == ReportLine.Types.Data ? data[i] : all[i])!;
            var children = expandChildren.TryGetValue(i, out var c)
                ? c.Select(x => new StatementLine(line.Id, ReportLine.Types.Data, x.Label, Math.Min(line.Indent + 1, ReportLine.MaxIndent), false,
                    line.Format ?? "number", line.Decimals, x.Values, x.Key)).ToList()
                : null;
            lines.Add(new StatementLine(line.Id, line.Type, line.Label.Resolve(lc), line.Indent, line.Bold, line.Format ?? "number", line.Decimals, values,
                Children: children));
        }

        return new ReportResult(rowCount == 0 ? Empty : Ok, null, messages.Get(lc, ReportText.RowMeaning, rowModule.NameI18n.Resolve(lc)), [],
            null, null, null, false, basis, applied, frozen, Engine: engine, FallbackReasons: [.. fallbackReasons.Distinct()],
            Statement: new ReportStatement(columns, lines));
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
            groups.Add(new ReportGroup(col.Field, col.Bucket, AgeBreaks: col.AgeBreaks));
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
