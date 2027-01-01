using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.TraceService;

/// <summary>
/// 轉換剩餘量扣基準量（s2e 設計 §4.5 fulfills）：來源列的佔量多算「履約欄位的基準量＋該欄位其他來源的合計」。
/// 「其他來源」排除經本轉換的那一條（來源模組＝轉換目標明細模組、追溯欄位＝轉換的來源明細欄位），避免同一筆目標算兩次。
/// 寫入中（轉換數量階段）向 <see cref="TraceTotalSnapshot"/> 取前後值；讀取路徑（剩餘量、轉換預填）用目前值。
/// </summary>
public sealed class FulfillsOffset(ITraceTotalRepository repo, IModuleRepository modules, TraceTotalCalculator calculator, TraceTotalSnapshot snapshot)
{
    /// <summary>沒有 fulfills 的轉換回 null。依賴失效時回失效的地方（呼叫端回 409 TraceTotalDependencyBroken）。</summary>
    public async Task<(Dictionary<long, decimal>? Offsets, TraceBroken? Broken)> CurrentAsync(Conversion c, IReadOnlyCollection<long> lineIds, CancellationToken ct)
    {
        if (c.Definition.Lines is not { FulfillsFieldId: { } fieldId } lines) return (null, null);
        var result = lineIds.Distinct().ToDictionary(id => id, _ => 0m);
        if (result.Count == 0) return (result, null);
        foreach (var b in await repo.ListBaselinesAsync(result.Keys.ToList(), [fieldId], ct)) result[b.RecordId] += b.Qty;
        foreach (var row in await OtherSourcesAsync(c, ct))
        {
            var (source, broken) = await calculator.ResolveAsync(row, ct);
            if (source is null) return (null, broken);
            var (_, after) = await calculator.SumsAsync(source, result.Keys.ToList(), null, ct);
            foreach (var (id, qty) in after) result[id] += qty;
        }
        return (result, null);
    }

    /// <summary>計入佔量的其他履約來源（不含經本轉換的那一條）；沒有 fulfills 的轉換沒有。</summary>
    public async Task<IReadOnlyList<TraceTotalSource>> OtherSourcesAsync(Conversion c, CancellationToken ct)
    {
        if (c.Definition.Lines is not { FulfillsFieldId: { } fieldId } lines) return [];
        var throughModule = await ThroughModuleAsync(lines, ct);
        return (await repo.ListSourcesAsync(ct)).Where(s => s.TargetFieldId == fieldId && !Through(s, lines, throughModule)).ToList();
    }

    /// <summary>寫入前後的偏移（向快照取）：快照沒涵蓋的列前後相同、取目前值。</summary>
    public async Task<(Dictionary<long, (decimal Before, decimal After)>? Offsets, TraceBroken? Broken)> ChangeAsync(
        Conversion c, IReadOnlyCollection<long> lineIds, CancellationToken ct)
    {
        if (c.Definition.Lines is not { FulfillsFieldId: { } fieldId } lines) return (null, null);
        var view = await snapshot.GetAsync(ct);
        var throughModule = await ThroughModuleAsync(lines, ct);
        var through = view.Sources.Where(s => Through(s.Row, lines, throughModule)).Select(s => s.Row.Id).ToHashSet();
        var result = new Dictionary<long, (decimal, decimal)>();
        var rest = new List<long>();
        foreach (var id in lineIds.Distinct())
            if (view.Rows.FirstOrDefault(r => r.RowId == id && r.Field.Id == fieldId) is { } row)
                result[id] = (row.BaseBefore + row.SumsBefore.Where(x => !through.Contains(x.Key)).Sum(x => x.Value),
                    row.BaseAfter + row.SumsAfter.Where(x => !through.Contains(x.Key)).Sum(x => x.Value));
            else rest.Add(id);
        var (current, broken) = await CurrentAsync(c, rest, ct);
        if (broken is not null) return (null, broken);
        foreach (var (id, qty) in current ?? []) result[id] = (qty, qty);
        return (result, null);
    }

    /// <summary>快照裡履約值（扣掉經本轉換的來源）變大的來源列：轉換數量階段多檢查這些列（§4.5「觸發多兩種」）。</summary>
    public async Task<IEnumerable<long>> GrownAsync(Conversion c, long sourceLineModuleId, CancellationToken ct)
    {
        if (c.Definition.Lines is not { FulfillsFieldId: { } fieldId } lines) return [];
        var view = await snapshot.GetAsync(ct);
        var throughModule = await ThroughModuleAsync(lines, ct);
        var through = view.Sources.Where(s => Through(s.Row, lines, throughModule)).Select(s => s.Row.Id).ToHashSet();
        return view.Rows.Where(r => r.Field.Id == fieldId && r.Module.Id == sourceLineModuleId
                && r.BaseAfter + r.SumsAfter.Where(x => !through.Contains(x.Key)).Sum(x => x.Value)
                 > r.BaseBefore + r.SumsBefore.Where(x => !through.Contains(x.Key)).Sum(x => x.Value))
            .Select(r => r.RowId);
    }

    private async Task<long?> ThroughModuleAsync(ConversionLines lines, CancellationToken ct) =>
        (await modules.GetByKeyAsync(lines.TargetModuleKey, includeChildren: false, ct))?.Id;

    private static bool Through(TraceTotalSource s, ConversionLines lines, long? targetLineModuleId) =>
        s.SourceModuleId == targetLineModuleId && s.TraceFieldId == lines.SourceLineFieldId;
}
