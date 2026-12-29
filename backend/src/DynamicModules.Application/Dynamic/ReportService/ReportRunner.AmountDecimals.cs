using System.Text.Json;
using DynamicModules.Application.Dynamic.Display;
using DynamicModules.Application.Dynamic.RecordService;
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

    /// <summary>明細列的位數：(記錄 Id, 欄位鍵) → 位數。帶出欄位（經參照）的值不屬於這一列的記錄，不處理。沒有可補的回 null。</summary>
    private async Task<IReadOnlyDictionary<(long RecordId, string Key), int>?> DetailDecimalsAsync(
        ReportDefinition d, ReportRunOptions o, IReadOnlyDictionary<string, Bound> bound, IReadOnlyList<ReportRow> rows,
        Side main, Side? child, IReadOnlyList<Record> mainRecords, IReadOnlyList<Record> childRecords, CancellationToken ct)
    {
        var columns = FieldColumnsFor(d, o.DrillGroupKeys is not null).Select(r => bound[ReportCalculator.KeyOf(r)])
            .Where(b => b.Via is null && b.Field.Config.ScaleFrom is not null && FieldDisplay.IsAmount(b.Field)).ToList();
        if (columns.Count == 0) return null;

        var result = new Dictionary<(long, string), int>();
        var mains = mainRecords.ToDictionary(r => r.Id);
        var children = childRecords.ToDictionary(r => r.Id);
        // 子模組是主模組的明細時，它的表頭就是主記錄
        var childOfMain = child is not null && ModuleRelations.ParentKeyOf(child.Module) == main.Module.Key;

        async Task AddAsync(Side side, Record record, Record? header)
        {
            var mine = columns.Where(b => b.Source == side).ToList();
            if (mine.Count == 0) return;
            var values = RecordValueProcessor.Parse(record.ValuesJson);
            var shown = mine.Select(b => b.Field.Key).Distinct().ToDictionary(k => k, k => values.GetValueOrDefault(k));
            var scales = await scaleFrom.AmountScalesAsync(
                side.Module, values, header is null ? null : RecordValueProcessor.Parse(header.ValuesJson), shown, ct);
            foreach (var b in mine)
                if (scales is not null && scales.TryGetValue(b.Field.Key, out var scale)) result[(record.Id, b.Key)] = scale;
        }

        foreach (var id in rows.Select(r => r.MainId).Distinct())
            await AddAsync(main, mains[id], null);
        if (child is not null)
            foreach (var row in rows.Where(r => r.ChildId is not null).DistinctBy(r => r.ChildId))
                await AddAsync(child, children[row.ChildId!.Value], childOfMain ? mains[row.MainId] : null);
        return result.Count == 0 ? null : result;
    }

    /// <summary>
    /// 加總類量值補上金額位數：用同一份條件另跑一次，取位數來源欄位的最小與最大值，相同才補。走同一套授權與載入，
    /// 看不到位數欄位、超過列數上限等情況拿不到值就維持原狀。
    /// </summary>
    private async Task<ReportResult> WithAmountDecimalsAsync(ReportDefinition d, ReportRunOptions o, ReportResult result, CancellationToken ct)
    {
        if (result.State != Ok || o.DrillGroupKeys is not null || !ReportDatasets.IsModule(d.Dataset)) return result;
        var statement = result.Statement is not null;
        // 列結構報表的資料列可以換數值欄位：全部量值與列欄位都是有位數來源的金額，才整張一起補
        var targets = statement
            ? d.Measures.Select(m => (m.Id, m.Kind, m.Field, m.Window))
                .Concat((d.Layout?.Lines ?? []).Where(l => l.ValueField is not null)
                    .SelectMany(l => d.Measures.Select(m => (m.Id, m.Kind, Field: l.ValueField, m.Window)))).ToList()
            : d.Measures.Select(m => (m.Id, m.Kind, m.Field, m.Window)).ToList();

        var probes = new List<(string MeasureId, ReportFieldRef Source, ReportWindow? Window)>();
        foreach (var (id, kind, field, window) in targets)
        {
            var source = field is not null && AmountMeasureKinds.Contains(kind) ? await DecimalsSourceAsync(d, field, ct) : null;
            if (source is not null) probes.Add((id, source, window));
            else if (statement) return result;
        }
        if (probes.Count == 0) return result;

        var measures = probes.SelectMany((p, i) => new[]
        {
            new ReportMeasure($"n{i}", "min", p.Source, null, Window: p.Window),
            new ReportMeasure($"x{i}", "max", p.Source, null, Window: p.Window),
        }).ToList();
        var probe = await RunCoreAsync(
            d with { Columns = [], Groups = [], Measures = measures, Sort = [], Subtotals = false, TopN = null, Layout = null, Viz = "table" },
            o with { SortKey = null, TopN = null, Cumulative = false, ComparePeriods = null }, ct);
        if (probe.Total is not { } total) return result;

        int? Uniform(int i) => total.GetValueOrDefault($"n{i}") is { } min && total.GetValueOrDefault($"x{i}") == min ? (int)min : null;
        if (statement)
        {
            var all = Enumerable.Range(0, probes.Count).Select(Uniform).Distinct().ToList();
            return all is [{ } one]
                ? result with { Statement = result.Statement! with { Columns = [.. result.Statement.Columns.Select(c => c with { AmountDecimals = one })] } }
                : result;
        }
        var byMeasure = probes.Select((p, i) => (p.MeasureId, Decimals: Uniform(i))).ToDictionary(x => x.MeasureId, x => x.Decimals);
        return result with
        {
            Columns = [.. result.Columns.Select(c => c.Role == "measure" && byMeasure.GetValueOrDefault(c.Key) is { } pad ? c with { AmountDecimals = pad } : c)],
        };
    }

    /// <summary>
    /// 金額欄位的位數來源在報表定義裡的欄位引用；不是有位數來源的金額、或來源經參照（依單位之類）時回 null。
    /// 來源在表頭時只認「明細掛在主模組下」這種情形。
    /// </summary>
    private async Task<ReportFieldRef?> DecimalsSourceAsync(ReportDefinition d, ReportFieldRef r, CancellationToken ct)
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
        if (!from.Parent) return r with { FieldId = from.FieldId };
        return r is { Source: "child", ViaFieldId: null } && ModuleRelations.ParentKeyOf(module) == d.MainModuleKey
            ? new ReportFieldRef("main", from.FieldId, null)
            : null;
    }
}
