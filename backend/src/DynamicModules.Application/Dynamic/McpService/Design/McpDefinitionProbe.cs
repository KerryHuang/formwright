using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.TemplateService;
using DynamicModules.Application.Dynamic.TemplateService.Data;

namespace DynamicModules.Application.Dynamic.McpService.Design;

/// <summary>
/// 審查 r2 M1：找出實例化會忽略的欄位設定值（任何深度），不靠逐鍵白名單。
/// <para>
/// 做法：用實例化同一份轉換（<see cref="TemplateInstantiator.IdMap"/> 的 <c>Config</c>，所有代號配上假 id，照實例化的規則挑最後寫進欄位的那一輪）
/// 算出每個欄位最後的 <c>FieldConfig</c>，再逐一改動輸入設定的每個葉值（字串加後綴、數字換成 0 或 1、布林反轉、null 與空物件換成字串）重算；
/// 結果完全沒變，代表這個值不會進到欄位設定，也就是會被靜默丟掉的鍵，回它的完整路徑。
/// 改動後轉換拋例外也算「有作用」（值被讀了）。
/// </para>
/// <para>
/// 涵蓋範圍：轉換與重組（帶值、守衛、查表、位數來源…）丟掉的鍵、照抄後 <c>FieldConfig</c> 反序列化忽略的鍵，都會被找到，因為比的是實際結果。
/// 不涵蓋：欄位設定以外的部分。規則條件與檢視篩選由 <c>McpDefinitionArgs</c> 的條件形狀驗證處理（實例化會把 value.fieldRef 重建成只剩 fieldRef，審查 r3 M2）；
/// 檢視欄位與排序、模組與區塊屬性由型別的 Disallow 與既有驗證處理。
/// </para>
/// </summary>
public static class McpDefinitionProbe
{
    private const string Suffix = "__probe";

    /// <summary>
    /// 每個欄位（依模組、區塊、欄位的索引）會被忽略的設定路徑（相對 config）；基準轉換就失敗的欄位回 <c>""</c>（整個 config 有問題）。
    /// 只在範本驗證與設計上限都通過後呼叫（<c>McpDefinitionArgs.ParseAsync</c>）；每次轉換與複製設定之前檢查 <paramref name="ct"/>（#275）。
    /// </summary>
    public static IEnumerable<(int Module, int Block, int Field, string Path)> IgnoredConfigPaths(TemplatePackage p, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        var map = FakeMap(p);
        for (var i = 0; i < p.Modules.Count; i++)
        {
            var m = p.Modules[i];
            for (var j = 0; j < m.Blocks.Count; j++)
                for (var k = 0; k < m.Blocks[j].Fields.Count; k++)
                {
                    var f = m.Blocks[j].Fields[k];
                    if (f.Config.ValueKind != JsonValueKind.Object) continue;
                    ct.ThrowIfCancellationRequested();
                    if (Final(map, m.Code, f) is not { } baseline)
                    {
                        yield return (i, j, k, "");
                        continue;
                    }
                    ct.ThrowIfCancellationRequested();
                    var root = JsonNode.Parse(f.Config.GetRawText())!;
                    foreach (var (path, changed) in Perturbations(root, "", ct))
                    {
                        ct.ThrowIfCancellationRequested();
                        if (Final(map, m.Code, f with { Config = JsonSerializer.SerializeToElement(changed) }) == baseline)
                            yield return (i, j, k, path);
                    }
                }
        }
    }

    /// <summary>實例化最後寫進欄位的設定（序列化成字串比對）；轉換拋例外回 null。</summary>
    private static string? Final(TemplateInstantiator.IdMap map, string module, TemplateField f)
    {
        try
        {
            var config = map.Config(module, f, withDefaults: TemplateInstantiator.HasDefaults(f));
            return JsonSerializer.Serialize(config, TemplateJson.Options);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException
                                   or ArgumentException or NullReferenceException or IndexOutOfRangeException)
        {
            // 只是在記憶體裡試算（沒有 IO）；拋例外＝這個值會被讀到，不是被忽略
            return null;
        }
    }

    /// <summary>範本代號全部配上不重複的假 id（模組代碼照定義），讓每個代號引用都解析得到，被改動的代號才會變成「找不到」。</summary>
    private static TemplateInstantiator.IdMap FakeMap(TemplatePackage p)
    {
        var map = new TemplateInstantiator.IdMap(p, null);
        long next = 1_000_000;
        foreach (var m in p.Modules)
        {
            map.Modules[m.Code] = (++next, m.Key);
            foreach (var b in m.Blocks)
            {
                map.Blocks[$"{m.Code}.{b.Code}"] = ++next;
                foreach (var f in b.Fields)
                {
                    var name = TemplateGraph.Qualify(m.Code, f.Code);
                    map.Fields[name] = ++next;
                    map.FieldKeys[name] = f.Code;
                    foreach (var o in f.Options) map.Options[$"{m.Code}.{o.Code}"] = ++next;
                }
            }
        }
        return map;
    }

    /// <summary>每個葉值各改一次，回（路徑, 改過的整份設定）。路徑用「a.b[0].c」。</summary>
    private static IEnumerable<(string Path, JsonNode Changed)> Perturbations(JsonNode root, string prefix, CancellationToken ct)
    {
        foreach (var path in Leaves(root, prefix))
        {
            ct.ThrowIfCancellationRequested();
            var copy = root.DeepClone();
            Replace(copy, path.Steps, Changed(Get(root, path.Steps)));
            yield return (path.Text, copy);
        }
    }

    private sealed record LeafPath(string Text, List<object> Steps);

    private static IEnumerable<LeafPath> Leaves(JsonNode? node, string text, List<object>? steps = null)
    {
        steps ??= [];
        switch (node)
        {
            case JsonObject obj when obj.Count > 0:
                foreach (var (key, child) in obj)
                    foreach (var leaf in Leaves(child, text.Length == 0 ? key : $"{text}.{key}", [.. steps, key]))
                        yield return leaf;
                break;
            case JsonArray arr when arr.Count > 0:
                for (var i = 0; i < arr.Count; i++)
                    foreach (var leaf in Leaves(arr[i], $"{text}[{i}]", [.. steps, i]))
                        yield return leaf;
                break;
            default:
                if (steps.Count > 0) yield return new LeafPath(text, steps);
                break;
        }
    }

    private static JsonNode? Get(JsonNode root, List<object> steps)
    {
        JsonNode? n = root;
        foreach (var s in steps) n = s is string key ? n![key] : n![(int)s];
        return n;
    }

    private static void Replace(JsonNode root, List<object> steps, JsonNode? value)
    {
        var parent = Get(root, steps[..^1])!;
        if (steps[^1] is string key) parent[key] = value;
        else parent[(int)steps[^1]] = value;
    }

    /// <summary>
    /// 葉值換成必然不同的值：字串加後綴、布林反轉；數字換成固定的 0（原值是 0 就換 1；不做算術，超出 decimal 範圍的數字也不會溢位，審查 r3 M1）；
    /// null、空物件、空陣列與其他情況換成字串。不拋例外。
    /// </summary>
    private static JsonNode Changed(JsonNode? leaf)
    {
        if (leaf is JsonValue v && v.TryGetValue<JsonElement>(out var el))
            switch (el.ValueKind)
            {
                case JsonValueKind.String: return JsonValue.Create(el.GetString() + Suffix);
                case JsonValueKind.True: return JsonValue.Create(false);
                case JsonValueKind.False: return JsonValue.Create(true);
                case JsonValueKind.Number:
                    // 讀不成 decimal 的（1e100、超出範圍）一定不是 0
                    return JsonValue.Create(el.TryGetDecimal(out var d) && d == 0 ? 1 : 0);
            }
        return JsonValue.Create(Suffix);
    }
}
