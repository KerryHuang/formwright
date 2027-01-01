using System.Text.Json;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ReportService;

/// <summary>
/// 報表的金額位數（#532）：明細一列一筆記錄，逐列依它的位數；加總類量值沒有「這一筆」，只有位數來源在報表範圍內全部相同時才補零。
/// 只用來補零（顯示端保留超過的位數），不改任何數字。
/// </summary>
public partial class ReportRunner
{
    private static readonly string[] AmountMeasureKinds = ["sum", "avg", "median", "min", "max"];

    /// <summary>加總類量值的位數探測。SQL 路徑另跑一次只准 SQL 的聚合；記憶體路徑在本來就載入的列上取值，寫進 Found。</summary>
    private sealed class DecimalsProbe
    {
        public IReadOnlyList<DecimalsTarget> Targets { get; init; } = [];

        public bool SqlOnly { get; init; }

        public IReadOnlyList<DecimalsFound>? Found { get; set; }
    }

    /// <summary>一個金額量值：它的位數來源欄位引用、量值的期間、金額欄位本身（位數夾在它的欄位位數內）。</summary>
    private sealed record DecimalsTarget(string MeasureId, ReportFieldRef Source, ReportWindow? Window, Field Amount);

    /// <summary>位數來源在量值範圍內的最小、最大值，與有沒有任何一筆空白。</summary>
    private sealed record DecimalsFound(decimal? Min, decimal? Max, bool Blank);

    /// <summary>
    /// 明細列逐列的金額位數，和 <paramref name="ordered"/> 同序、和 <paramref name="columns"/> 同欄。超過 <paramref name="limit"/>
    /// 的列之後會被截掉，不算。表頭與經參照的記錄整批讀（位數不是機密，以系統身分讀），查詢數不隨列數增加。
    /// </summary>
    private async Task<IReadOnlyList<IReadOnlyList<int?>>?> DetailDecimalsAsync(
        SourceRows source, IReadOnlyList<ReportRow> ordered, IReadOnlyList<Bound> columns, int? limit, CancellationToken ct)
    {
        var amounts = columns.Where(b => b.Via is null && b.Field.Config.ScaleFrom is not null && FieldDisplay.IsAmount(b.Field)).ToList();
        if (amounts.Count == 0) return null;
        var shownRows = limit is { } n ? ordered.Take(n).ToList() : ordered;
        var mains = source.MainRecords.ToDictionary(r => r.Id);
        var children = source.ChildRecords.ToDictionary(r => r.Id);
        var childOfMain = source.Child is { } c && ModuleRelations.ParentKeyOf(c.Module) == source.Main.Module.Key;
        long? IdOf(Side side, ReportRow row) => side == source.Child ? row.ChildId : row.MainId;

        var result = new Dictionary<(Side Side, long Id), Dictionary<string, int>?>();
        foreach (var group in amounts.GroupBy(b => b.Source))
        {
            var side = group.Key;
            var byId = side == source.Child ? children : mains;
            var picked = new List<long>();
            var rows = new List<ScaleFromResolver.AmountRow>();
            foreach (var row in shownRows)
            {
                if (IdOf(side, row) is not { } id || result.ContainsKey((side, id)) || !byId.TryGetValue(id, out var record)) continue;
                result[(side, id)] = null;
                var values = RecordValueProcessor.Parse(record.ValuesJson);
                var shown = group.Where(b => values.ContainsKey(b.Field.Key)).DistinctBy(b => b.Field.Key).ToDictionary(b => b.Field.Key, b => values[b.Field.Key]);
                var header = side == source.Child && childOfMain && mains.TryGetValue(row.MainId, out var parent)
                    ? RecordValueProcessor.Parse(parent.ValuesJson) : null;
                picked.Add(id);
                rows.Add(new ScaleFromResolver.AmountRow(values, header, shown));
            }
            var scales = await scaleFrom.AmountScalesAsync(side.Module, rows, ct);
            for (var i = 0; i < picked.Count; i++) result[(side, picked[i])] = scales[i];
        }
        if (result.Values.All(v => v is null)) return null;

        int? ScaleOf(Bound b, ReportRow row) =>
            IdOf(b.Source, row) is { } id && result.GetValueOrDefault((b.Source, id)) is { } byKey && byKey.TryGetValue(b.Field.Key, out var s)
            && amounts.Contains(b) ? s : null;
        return [.. ordered.Select((row, i) => (IReadOnlyList<int?>)[.. columns.Select(b => i < shownRows.Count ? ScaleOf(b, row) : null)])];
    }

    /// <summary>要探測位數的量值；沒有金額量值、下鑽、任務資料來源時回 null。</summary>
    private async Task<DecimalsProbe?> DecimalsProbeAsync(ReportDefinition d, ReportRunOptions o, CancellationToken ct)
    {
        if (o.DrillGroupKeys is not null || o.DrillLine is not null || !ReportDatasets.IsModule(d.Dataset)) return null;
        var statement = d.Layout is not null;
        // 列結構報表的資料列可以換數值欄位：全部量值與列欄位都是有位數來源的金額，才整張一起補
        var wanted = statement
            ? d.Measures.Select(m => (m.Id, m.Kind, m.Field, m.Window))
                .Concat((d.Layout!.Lines ?? []).Where(l => l.ValueField is not null)
                    .SelectMany(l => d.Measures.Select(m => (m.Id, m.Kind, Field: l.ValueField, m.Window)))).ToList()
            : d.Measures.Select(m => (m.Id, m.Kind, m.Field, m.Window)).ToList();

        var targets = new List<DecimalsTarget>();
        foreach (var (id, kind, field, window) in wanted)
        {
            var found = field is not null && AmountMeasureKinds.Contains(kind) ? await DecimalsSourceAsync(d, field, ct) : null;
            if (found is { } f) targets.Add(new DecimalsTarget(id, f.Source, window, f.Amount));
            else if (statement) return null;
        }
        return targets.Count == 0 ? null : new DecimalsProbe { Targets = targets };
    }

    /// <summary>記憶體路徑能讀的位數來源欄位（鍵是 <see cref="ReportCalculator.KeyOf"/>）；和報表欄位同一套授權，不能用的不列。</summary>
    private Dictionary<string, Bound> DecimalsSources(
        DecimalsProbe probe, IReadOnlyDictionary<string, Bound> bound, Side main, Side? child, IReadOnlyDictionary<ReportTargetKey, Side> targets,
        LocaleContext lc)
    {
        var usable = new Dictionary<string, Bound>();
        foreach (var target in probe.Targets)
        {
            var key = ReportCalculator.KeyOf(target.Source);
            var b = bound.TryGetValue(key, out var known) ? known : Bind(target.Source, key, main, child, targets, lc).Item1;
            if (b is not null && b.Target is not { Perms: null } && UnusableMessage(b, lc) is null) usable[key] = b;
        }
        return usable;
    }

    /// <summary>在已載入、套完報表條件的列上取位數來源的上下限；期間量值只看自己那個窗口的列。</summary>
    private static List<DecimalsFound> ScanDecimals(
        DecimalsProbe probe, IReadOnlyDictionary<string, Bound> sources, IReadOnlyList<ReportRow> rows, ReportDefinition d, WindowPlan? windows) =>
        [.. probe.Targets.Select(t =>
        {
            var key = ReportCalculator.KeyOf(t.Source);
            if (!sources.ContainsKey(key)) return new DecimalsFound(null, null, true);
            var scoped = rows.AsEnumerable();
            if (windows is not null)
            {
                var range = windows.Parts.First(p => p.Measures.Any(m => m.Id == t.MeasureId)).Range;
                var date = ReportCalculator.KeyOf(d.PrimaryDateField!);
                scoped = scoped.Where(r => ReportDates.Contains(range, r.Cells[date]));
            }
            // 位數在子記錄上時，沒有子記錄的列不算「空白的記錄」
            var cells = scoped.Where(r => t.Source.Source == "main" || r.ChildId is not null).Select(r => r.Cells[key].Number).ToList();
            return new DecimalsFound(cells.Min(), cells.Max(), cells.Any(n => n is null));
        })];

    /// <summary>
    /// 加總類量值補上金額位數：位數來源欄位在範圍內全部相同（各自夾在欄位位數內比較）、沒有空白才補。走同一套授權，
    /// 看不到位數欄位、超過列數上限、SQL 路徑的報表探測不能走 SQL 時維持原狀。
    /// </summary>
    private async Task<ReportResult> WithAmountDecimalsAsync(
        ReportDefinition d, ReportRunOptions o, ReportResult result, DecimalsProbe probe, CancellationToken ct)
    {
        if (result.State != Ok) return result;
        var found = result.Engine == "sql" ? await SqlDecimalsAsync(d, o, probe.Targets, ct) : probe.Found;
        if (found is null) return result;

        int? Uniform(int i)
        {
            var (min, max, blank) = found[i];
            if (blank || min is not { } low || max is not { } high) return null;
            var pad = ScaleFromResolver.Clamp(probe.Targets[i].Amount, low);
            return pad == ScaleFromResolver.Clamp(probe.Targets[i].Amount, high) ? pad : null;
        }
        if (result.Statement is not null)
        {
            var all = Enumerable.Range(0, probe.Targets.Count).Select(Uniform).Distinct().ToList();
            return all is [{ } one]
                ? result with { Statement = result.Statement with { Columns = [.. result.Statement.Columns.Select(c => c with { AmountDecimals = one })] } }
                : result;
        }
        var byMeasure = probe.Targets.Select((t, i) => (t.MeasureId, Decimals: Uniform(i))).ToDictionary(x => x.MeasureId, x => x.Decimals);
        return result with
        {
            Columns = [.. result.Columns.Select(c => c.Role == "measure" && byMeasure.GetValueOrDefault(c.Key) is { } pad ? c with { AmountDecimals = pad } : c)],
        };
    }

    /// <summary>SQL 路徑的探測：同一份條件取最小、最大值與空白筆數，只准走 SQL（走不了回 null）。</summary>
    private async Task<IReadOnlyList<DecimalsFound>?> SqlDecimalsAsync(
        ReportDefinition d, ReportRunOptions o, IReadOnlyList<DecimalsTarget> targets, CancellationToken ct)
    {
        var measures = targets.SelectMany((t, i) => new[]
        {
            new ReportMeasure($"n{i}", "min", t.Source, null, Window: t.Window),
            new ReportMeasure($"x{i}", "max", t.Source, null, Window: t.Window),
            new ReportMeasure($"b{i}", "countIf", null, new ReportFilter(t.Source, "isEmpty", null), Window: t.Window),
        }).ToList();
        var run = await RunCoreAsync(
            d with { Columns = [], Groups = [], Measures = measures, Sort = [], Subtotals = false, TopN = null, Layout = null, Viz = "table" },
            o with { SortKey = null, TopN = null, Cumulative = false, ComparePeriods = null }, ct, new DecimalsProbe { SqlOnly = true });
        if (run.State != Ok || run.Total is not { } total) return null;
        return [.. targets.Select((_, i) => new DecimalsFound(
            total.GetValueOrDefault($"n{i}"), total.GetValueOrDefault($"x{i}"), total.GetValueOrDefault($"b{i}") is not 0m))];
    }

    /// <summary>
    /// 金額欄位的位數來源在報表定義裡的欄位引用，連同金額欄位；不是有位數來源的金額、或來源經參照（依單位之類）時回 null。
    /// 來源在表頭時只認「明細掛在主模組下」這種情形。
    /// </summary>
    private async Task<(ReportFieldRef Source, Field Amount)?> DecimalsSourceAsync(ReportDefinition d, ReportFieldRef r, CancellationToken ct)
    {
        var key = r.Source == "main" ? d.MainModuleKey : d.Child?.ModuleKey;
        if (key is null || await ActiveModuleAsync(key, ct) is not { } module) return null;
        Field? Find(Module m, long? id) => m.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == id && f.Status == FieldStatus.Active);
        var holder = module;
        if (r.ViaFieldId is not null)
        {
            if (Find(module, r.ViaFieldId)?.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind } target
                || await ActiveModuleAsync(target.Key, ct) is not { } referenced) return null;
            holder = referenced;
        }
        if (Find(holder, r.FieldId) is not { } field || !FieldDisplay.IsAmount(field)
            || field.Config.ScaleFrom is not { Via: not { Count: > 0 } } from) return null;
        if (!from.Parent) return (r with { FieldId = from.FieldId }, field);
        return r is { Source: "child", ViaFieldId: null } && ModuleRelations.ParentKeyOf(module) == d.MainModuleKey
            ? (new ReportFieldRef("main", from.FieldId, null), field)
            : null;
    }
}
