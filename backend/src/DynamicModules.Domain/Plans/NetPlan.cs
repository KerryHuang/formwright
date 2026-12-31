using DynamicModules.Domain.Structures;

namespace DynamicModules.Domain.Plans;

/// <summary>一筆需求：Quantity 是 null 表示算不出數量；Due 是需求日，Origin 是這筆需求源自哪一筆記錄。</summary>
public sealed record NetDemand(decimal? Quantity, DateOnly? Due, long? Origin);

/// <summary>一個對象的供給合計；Incomplete 表示有列算不出數量。</summary>
public sealed record NetSupply(decimal Total, bool Incomplete);

/// <summary>生效的結構版本：每 Base 個產出用到的元件。</summary>
public sealed record NetStructure(decimal? Base, IReadOnlyList<NetComponent> Components);

public sealed record NetComponent(long Subject, decimal? Quantity, decimal? ScrapPercent);

/// <summary>
/// 一個對象套用計畫條件的結果。HasOutput：有產出的條件成立；Explodes：展開條件成立；Otherwise：沒有產出時的結果代碼；
/// Fixable：那個結果是對象自己的資料造成的（不是保底），改好後就可能展開，所以要提醒下層；Decimals 是基準單位的小數位。
/// </summary>
public sealed record NetRule(bool HasOutput, bool Explodes, string? Otherwise, bool Fixable, bool BaseUnitUsable, int Decimals);

/// <summary>一個對象的計算結果。Demand、Net 在需求或供給算不出來時是 null；Quantity 是基準單位、進位後的建議量，沒有建議時是 null。</summary>
public sealed record NetLine(long Subject, int Level, decimal? Demand, decimal? Net, decimal? Quantity, DateOnly? Due, long? Origin, string Result, IReadOnlyList<string> Notes);

/// <summary>淨需求逐層展開（s4p 設計 §10.3），純函式：依低階碼由小到大，每個對象等所有上層都算完才算。</summary>
public static class NetPlan
{
    /// <summary>除不盡的用量加總後只留到這一位，免得尾數讓進位多一個單位（技術限制）。</summary>
    private const int Precision = 12;

    private static Dictionary<long, IReadOnlyCollection<long>> Edges(IReadOnlyDictionary<long, NetStructure> structures) =>
        structures.ToDictionary(kv => kv.Key, kv => (IReadOnlyCollection<long>)kv.Value.Components.Select(c => c.Subject).Distinct().ToList());

    /// <summary>生效版本之間的循環（含頭尾）；沒有回 null。低階碼遇到循環只會略過，所以計算前要先查。</summary>
    public static List<long>? FindCycle(IReadOnlyDictionary<long, NetStructure> structures)
    {
        var edges = Edges(structures);
        return edges.Keys.Order().Select(start => StructureGraph.FindCycle(edges, start)).FirstOrDefault(c => c is not null);
    }

    /// <param name="rule">對象不在計畫範圍（對象條件不成立）時回 null：不列、不展開、不往下傳。</param>
    /// <exception cref="OverflowException">數量超出可計算的範圍。</exception>
    public static List<NetLine> Compute(
        IReadOnlyDictionary<long, List<NetDemand>> demands, IReadOnlyDictionary<long, NetSupply> supply, IReadOnlyDictionary<long, NetStructure> structures,
        Func<long, NetRule?> rule, DateOnly date)
    {
        var levels = StructureGraph.LowLevelCodes(Edges(structures));
        var pending = demands.ToDictionary(kv => kv.Key, kv => kv.Value.ToList());
        var marked = new HashSet<long>();
        var lines = new List<NetLine>();
        foreach (var subject in demands.Keys.Union(levels.Keys).OrderBy(id => levels.GetValueOrDefault(id)).ThenBy(id => id))
        {
            var all = pending.GetValueOrDefault(subject) ?? [];
            // 需求日、來源、往下傳遞都只看數量大於 0 的：已出完、已領完的列不能影響結果
            var effective = all.Where(d => d.Quantity > 0).ToList();
            var unknown = all.Any(d => d.Quantity is null);
            var mark = marked.Contains(subject);
            if (effective.Count == 0 && !unknown && !mark || rule(subject) is not { } r) continue;

            var stock = supply.GetValueOrDefault(subject) ?? new NetSupply(0, false);
            var demand = decimal.Round(effective.Sum(d => d.Quantity!.Value), Precision);
            var incomplete = unknown || stock.Incomplete;
            var net = Math.Max(0, demand - stock.Total);
            var result = PlanMath.Decide(incomplete, net > 0, r.HasOutput, r.Otherwise, r.BaseUnitUsable);
            var quantity = result == PlanResults.Suggested ? PlanMath.RoundUp(net, r.Decimals) : (decimal?)null;
            var due = effective.Min(d => d.Due);
            var origin = effective.Count > 0 && effective.All(d => d.Origin == effective[0].Origin) ? effective[0].Origin : null;
            var structure = structures.GetValueOrDefault(subject);

            var notes = new List<string>();
            if (quantity is not null && r.Explodes && structure is null) notes.Add(PlanResults.NoStructure);
            if (due < date) notes.Add(PlanResults.Overdue);
            if (!incomplete && net > 0 && due is null) notes.Add(PlanResults.NoDate);
            if (mark) notes.Add(PlanResults.UpstreamIncomplete);
            lines.Add(new NetLine(subject, levels.GetValueOrDefault(subject), unknown ? null : demand, incomplete ? null : net, quantity, due, origin, result, notes));
            if (structure is null) continue;

            if (quantity is { } made && r.Explodes)
                foreach (var c in structure.Components)
                    Add(c.Subject, new NetDemand(Requirement(made, structure, c), due, origin));
            // 缺了（或不知道缺不缺）卻沒展開：下層的需求可能少算。已經帶標記的不管自己缺不缺都繼續傳
            var unmet = result != PlanResults.Suggested && result != PlanResults.NotNeeded;
            if (mark || unmet && (r.Explodes || !r.HasOutput && r.Fixable)) marked.UnionWith(structure.Components.Select(c => c.Subject));
        }
        return lines;

        void Add(long subject, NetDemand demand)
        {
            if (!pending.TryGetValue(subject, out var list)) pending[subject] = list = [];
            list.Add(demand);
        }
    }

    private static decimal? Requirement(decimal made, NetStructure structure, NetComponent c) =>
        structure.Base is { } per && c.Quantity is { } qty ? StructureGraph.Requirement(made, qty, per, c.ScrapPercent) : null;
}
