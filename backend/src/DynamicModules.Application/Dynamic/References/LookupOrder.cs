using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.References;

/// <summary>
/// 查表帶值的求值順序（#502）。查表欄位 A 的條件引用了本模組另一個查表欄位 B（<see cref="LookupConfig.OwnFieldIds"/>）時，
/// B 要排在 A 之前，A 才讀得到 B 這次求值後的值。沒有相依的欄位維持原列舉順序（穩定排序）；
/// 欄位引用自己不算相依（讀的是保存值）。有循環時排不出順序，回 null，呼叫端退回原順序。
/// </summary>
public static class LookupOrder
{
    /// <summary>回傳 <paramref name="nodes"/> 的索引順序；有循環回 null。</summary>
    public static IReadOnlyList<int>? Sort(IReadOnlyList<(long Id, LookupConfig Lookup)> nodes) => SortByDeps(DepsOf(nodes));

    /// <summary>
    /// 依相依排序：<paramref name="deps"/>[i] 是節點 i 要排在它前面的節點（不含自己）。每次挑原順序最前面、且相依都已排好的一個；有循環回 null。
    /// </summary>
    public static IReadOnlyList<int>? SortByDeps(IReadOnlyList<IReadOnlyCollection<int>> deps)
    {
        var done = new bool[deps.Count];
        var order = new List<int>(deps.Count);
        while (order.Count < deps.Count)
        {
            var next = Enumerable.Range(0, deps.Count).FirstOrDefault(i => !done[i] && deps[i].All(d => done[d]), -1);
            if (next < 0) return null;
            done[next] = true;
            order.Add(next);
        }
        return order;
    }

    /// <summary>節點 <paramref name="id"/> 是否在某個循環裡（只算長度 2 以上的循環）。存檔時只擋「這次存的欄位」形成的循環，不因別的欄位的舊循環卡住。</summary>
    public static bool InCycle(IReadOnlyList<(long Id, LookupConfig Lookup)> nodes, long id)
    {
        var start = nodes.ToList().FindIndex(n => n.Id == id);
        if (start < 0) return false;
        var deps = DepsOf(nodes);
        var seen = new HashSet<int>();
        var stack = new Stack<int>(deps[start]);
        while (stack.Count > 0)
        {
            var current = stack.Pop();
            if (current == start) return true;
            if (!seen.Add(current)) continue;
            foreach (var d in deps[current]) stack.Push(d);
        }
        return false;
    }

    /// <summary>每個節點相依的節點索引（排除自己）。</summary>
    private static List<int>[] DepsOf(IReadOnlyList<(long Id, LookupConfig Lookup)> nodes)
    {
        var index = new Dictionary<long, int>();
        for (var i = 0; i < nodes.Count; i++) index.TryAdd(nodes[i].Id, i);
        return [.. nodes.Select((n, i) => n.Lookup.OwnFieldIds()
            .Where(index.ContainsKey).Select(id => index[id]).Where(d => d != i).Distinct().ToList())];
    }
}
