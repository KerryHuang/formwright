using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Formulas;

namespace DynamicModules.Application.Dynamic.AppService.Integrations;

/// <summary>
/// 整合的調和順序（#518）：宣告引用了別的整合新增的欄位，就排在那個整合後面；沒有相依的維持傳入順序。
/// 引用一律從宣告裡的字串比對欄位符號（擁有者 &lt;模組&gt;.&lt;欄位&gt;、夥伴 &lt;積木包 id&gt;/&lt;模組&gt;.&lt;欄位&gt;，整個字串或公式的 {…}），不逐一列舉
/// derivedFrom、derive、defaultChain、事件、轉換等鍵。只寫欄位代號、模組由上下文決定的寫法要在 <see cref="References"/> 個別補上模組。
/// 循環相依排不出先後：每個整合仍各出現一次、順序不保證，由調和照常判定 Blocked。
/// </summary>
public static class IntegrationOrder
{
    public sealed record Node(string AppKey, AppIntegrationDecl? Decl);

    /// <returns>傳入清單的索引，依調和順序排列。</returns>
    public static List<int> Sort(IReadOnlyList<Node> nodes)
    {
        var dependencies = Dependencies(nodes);
        return DependenciesFirst(nodes.Count, i => dependencies[i]);
    }

    /// <summary>
    /// 依項目自己列的相依排（升級套用用預覽算好的 dependsOn，#552）：相依排前面、其餘維持傳入順序；不在清單裡的相依略過。
    /// </summary>
    public static List<T> Arrange<T>(IReadOnlyList<T> items, Func<T, string> idOf, Func<T, IEnumerable<string>> dependsOn)
    {
        var index = items.Select((item, i) => (Id: idOf(item), i)).ToDictionary(x => x.Id, x => x.i, StringComparer.Ordinal);
        return [.. DependenciesFirst(items.Count, i => dependsOn(items[i]).Where(index.ContainsKey).Select(id => index[id])).Select(i => items[i])];
    }

    private static List<int> DependenciesFirst(int count, Func<int, IEnumerable<int>> dependencies)
    {
        var result = new List<int>(count);
        var state = new int[count];   // 0 未處理、1 處理中、2 完成
        for (var i = 0; i < count; i++) Visit(i);
        return result;

        void Visit(int i)
        {
            if (state[i] != 0) return;
            state[i] = 1;
            foreach (var dependency in dependencies(i)) Visit(dependency);
            state[i] = 2;
            result.Add(i);
        }
    }

    /// <summary>欄位符號：&lt;積木包 id&gt;/&lt;模組&gt;.&lt;欄位&gt;。</summary>
    public static string SymbolOf(string appKey, AppIntegrationField field) => $"{appKey}/{field.Module}.{field.Code}";

    /// <summary>每個整合引用了哪些別的整合宣告的欄位；和傳入清單同順序，內容是傳入清單的索引。</summary>
    public static List<SortedSet<int>> Dependencies(IReadOnlyList<Node> nodes) =>
        [.. BorrowedFields(nodes).Select(fields => new SortedSet<int>(fields.SelectMany(f => f.Providers)))];

    /// <summary>
    /// 每個整合引用的「別的整合宣告的欄位」與宣告它的整合（傳入清單的索引）；和傳入清單同順序。
    /// 同一個欄位符號可能由多個整合宣告（套件檢查不擋跨整合重複），全部都算來源；自己也宣告時指的是自己的，不列。
    /// </summary>
    public static List<List<(string Symbol, IReadOnlyList<int> Providers)>> BorrowedFields(IReadOnlyList<Node> nodes)
    {
        var providers = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var i = 0; i < nodes.Count; i++)
            foreach (var f in nodes[i].Decl?.Fields ?? [])
            {
                var symbol = SymbolOf(nodes[i].AppKey, f);
                if (!providers.TryGetValue(symbol, out var list)) providers[symbol] = list = [];
                list.Add(i);
            }

        return [.. Enumerable.Range(0, nodes.Count).Select(BorrowedOf)];

        List<(string, IReadOnlyList<int>)> BorrowedOf(int i)
        {
            if (nodes[i].Decl is not { } decl) return [];
            var found = new List<(string, IReadOnlyList<int>)>();
            foreach (var symbol in References(decl).Select(s => s.Contains('/') ? s : $"{nodes[i].AppKey}/{s}").Distinct(StringComparer.Ordinal))
                if (providers.TryGetValue(symbol, out var list) && !list.Contains(i)) found.Add((symbol, list));
            return found;
        }
    }

    /// <summary>宣告裡可能是欄位符號的字串；不是符號的（標籤、代號）比不到來源，沒有影響。</summary>
    private static IEnumerable<string> References(AppIntegrationDecl decl)
    {
        foreach (var text in Strings(JsonSerializer.SerializeToElement(decl, AppJson.StrictOptions)))
        {
            yield return text;
            foreach (var token in FormulaReferences.Tokens(text)) yield return token.Trim();
        }
        foreach (var field in decl.Fields)
        {
            // 欄位公式只寫代號：同一模組的欄位
            foreach (var token in Strings(field.Config).SelectMany(FormulaReferences.Tokens)) yield return $"{field.Module}.{token.Trim()}";
            // 挑選清單的欄位只寫代號：參照目標模組的欄位
            if (field.Config.ValueKind != JsonValueKind.Object || !field.Config.TryGetProperty("linePick", out var pick) || pick.ValueKind != JsonValueKind.Object
                || !pick.TryGetProperty("pickerFields", out var pickers) || !field.Config.TryGetProperty("refTarget", out var target) || target.ValueKind != JsonValueKind.Object
                || !target.TryGetProperty("key", out var key)) continue;
            var module = target.TryGetProperty("app", out var app) && app.ValueKind == JsonValueKind.String ? $"{app}/{key}" : $"{key}";
            foreach (var code in Strings(pickers)) yield return $"{module}.{code}";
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
