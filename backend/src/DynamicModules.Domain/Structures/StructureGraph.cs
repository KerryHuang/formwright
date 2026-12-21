namespace DynamicModules.Domain.Structures;

/// <summary>
/// 結構（s4p2 K-02）的純函式：節點是產出／元件的記錄 Id，邊是「產出 → 元件」。版本選擇、循環、層數、低階碼都在這裡，
/// 不認得任何業務詞。層數上限是技術限制（可寫死清單）。
/// </summary>
public static class StructureGraph
{
    /// <summary>結構最多幾層（邊數）；超過擋下。</summary>
    public const int MaxDepth = 20;

    /// <summary>
    /// 日期 <paramref name="date"/> 的生效版本：候選（已是生效狀態）中生效日 ≤ date、生效日最晚的一張；同日多張取 Id 最大（同日唯一由檢查擋，這裡只求結果確定）。
    /// 生效日空白的不算。沒有就回 null。
    /// </summary>
    public static long? PickVersion(IEnumerable<(long Id, DateOnly? From)> candidates, DateOnly date) =>
        candidates.Where(c => c.From is { } f && f <= date).OrderByDescending(c => c.From).ThenByDescending(c => c.Id)
            .Select(c => (long?)c.Id).FirstOrDefault();

    /// <summary>從 <paramref name="start"/> 出發回到自己的路徑（含頭尾，例 [A, B, A]）；沒有循環回 null。</summary>
    public static List<long>? FindCycle(IReadOnlyDictionary<long, IReadOnlyCollection<long>> edges, long start)
    {
        var path = new List<long> { start };
        var done = new HashSet<long>();
        return Walk(start);

        List<long>? Walk(long node)
        {
            foreach (var next in edges.GetValueOrDefault(node) ?? [])
            {
                if (next == start) return [.. path, start];
                if (done.Contains(next) || path.Contains(next)) continue;
                path.Add(next);
                if (Walk(next) is { } found) return found;
                path.RemoveAt(path.Count - 1);
                done.Add(next);
            }
            return null;
        }
    }

    /// <summary>從 <paramref name="node"/> 往下最長的邊數（沒有元件是 0）。圖要先確認無循環；遇到循環的邊略過。</summary>
    public static int Down(IReadOnlyDictionary<long, IReadOnlyCollection<long>> edges, long node) =>
        Longest(edges, node, new Dictionary<long, int>(), []);

    /// <summary>從 <paramref name="node"/> 往上（以它為元件的上層）最長的邊數。</summary>
    public static int Up(IReadOnlyDictionary<long, IReadOnlyCollection<long>> edges, long node) =>
        Longest(Reverse(edges), node, new Dictionary<long, int>(), []);

    /// <summary>
    /// 低階碼：每個節點出現在任何結構裡的最深層次（最上層 0）。給計畫展開依層處理（同一個元件等所有上層都算完）。
    /// </summary>
    public static Dictionary<long, int> LowLevelCodes(IReadOnlyDictionary<long, IReadOnlyCollection<long>> edges)
    {
        var reverse = Reverse(edges);
        var memo = new Dictionary<long, int>();
        var nodes = edges.Keys.Concat(edges.Values.SelectMany(v => v)).Distinct();
        return nodes.ToDictionary(n => n, n => Longest(reverse, n, memo, []));
    }

    private static int Longest(IReadOnlyDictionary<long, IReadOnlyCollection<long>> edges, long node, Dictionary<long, int> memo, HashSet<long> onPath)
    {
        if (memo.TryGetValue(node, out var known)) return known;
        onPath.Add(node);
        var best = 0;
        foreach (var next in edges.GetValueOrDefault(node) ?? [])
            if (!onPath.Contains(next)) best = Math.Max(best, 1 + Longest(edges, next, memo, onPath));
        onPath.Remove(node);
        memo[node] = best;
        return best;
    }

    private static Dictionary<long, IReadOnlyCollection<long>> Reverse(IReadOnlyDictionary<long, IReadOnlyCollection<long>> edges)
    {
        var result = new Dictionary<long, List<long>>();
        foreach (var (from, tos) in edges)
            foreach (var to in tos)
            {
                if (!result.TryGetValue(to, out var list)) result[to] = list = [];
                if (!list.Contains(from)) list.Add(from);
            }
        return result.ToDictionary(kv => kv.Key, kv => (IReadOnlyCollection<long>)kv.Value);
    }

    /// <summary>元件需求量＝上層數量 × 用量 ÷ 底數 ×（1＋損耗率 ÷ 100）；底數不是正數時回 null（宣告或資料錯誤，不猜）。</summary>
    public static decimal? Requirement(decimal parentQty, decimal qtyPerBase, decimal baseQty, decimal? scrapPercent) =>
        baseQty <= 0 ? null : parentQty * qtyPerBase / baseQty * (1 + (scrapPercent ?? 0) / 100);
}
