using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 整合的調和順序（#518）：宣告引用了別的整合新增的欄位，就排在那個整合後面；沒有相依的維持傳入順序。
/// 引用一律從宣告裡的字串比對欄位符號（擁有者 &lt;模組&gt;.&lt;欄位&gt;、夥伴 &lt;積木包 id&gt;/&lt;模組&gt;.&lt;欄位&gt;），不逐一列舉
/// derivedFrom、derive、defaultChain、事件、轉換等鍵，之後加新的引用方式不必改這裡。
/// 循環相依排不出先後：每個整合仍各出現一次、順序不保證，由調和照常判定 Blocked。
/// </summary>
public static class IntegrationOrder
{
    public sealed record Node(string AppKey, AppIntegrationDecl? Decl);

    /// <returns>傳入清單的索引，依調和順序排列。</returns>
    public static List<int> Sort(IReadOnlyList<Node> nodes)
    {
        // 同一個欄位符號可能由多個整合宣告（代碼衝突由套件檢查處理），全部都算來源
        var providers = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
            foreach (var f in nodes[i].Decl?.Fields ?? [])
            {
                var symbol = $"{nodes[i].AppKey}/{f.Module}.{f.Code}";
                if (!providers.TryGetValue(symbol, out var list)) providers[symbol] = list = [];
                list.Add(i);
            }

        var result = new List<int>(nodes.Count);
        var state = new int[nodes.Count];   // 0 未處理、1 處理中、2 完成
        for (var i = 0; i < nodes.Count; i++) Visit(i);
        return result;

        void Visit(int i)
        {
            if (state[i] != 0) return;
            state[i] = 1;
            foreach (var dependency in DependenciesOf(i)) Visit(dependency);
            state[i] = 2;
            result.Add(i);
        }

        IEnumerable<int> DependenciesOf(int i)
        {
            if (nodes[i].Decl is not { } decl) return [];
            var found = new SortedSet<int>();
            foreach (var text in Strings(JsonSerializer.SerializeToElement(decl, AppJson.StrictOptions)))
                if (providers.TryGetValue(text.Contains('/') ? text : $"{nodes[i].AppKey}/{text}", out var list))
                    found.UnionWith(list);
            found.Remove(i);
            return found;
        }
    }

    private static IEnumerable<string> Strings(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => [e.GetString()!],
        JsonValueKind.Array => e.EnumerateArray().SelectMany(Strings),
        JsonValueKind.Object => e.EnumerateObject().SelectMany(p => Strings(p.Value)),
        _ => []
    };
}
