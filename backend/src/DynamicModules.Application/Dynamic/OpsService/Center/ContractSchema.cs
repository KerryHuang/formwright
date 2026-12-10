using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 推送契約的 JSON schema 子集直譯器（o3d §3.3、§14 O3D-I10、I14、I15）：逐行對照維運中心 <c>ops-center/src/shared/schema.ts</c> 的 <c>validate</c>，
/// 兩端回同一個「第一個不合格」的 JSON Pointer。JsonSchema.Net 的 <c>InstanceLocation</c> 在缺必填欄位時指向父物件、第一個錯誤也沒有固定順序，
/// 不能保證路徑一致，所以推送契約改用這份。檢查順序：const → enum → type → 字串長度與 pattern → 數字範圍 → 陣列件數與逐件 →
/// 物件必填（缺的鍵）→ 多出的鍵 → properties（鍵都照 JavaScript 的順序）。
/// <para>
/// 數字照原文判斷（O3D-I14），不轉 double：只有整數字面值 <c>-?(0|[1-9][0-9]*)</c> 算整數，範圍逐位比較；小數點、指數一律算非整數，不比範圍。
/// 維運中心解析時把非整數字面值換成 NaN（<c>parsePushBody</c>），兩端對同一份原文結果相同。
/// </para>
/// <para>
/// 只支援能和 JavaScript（<c>u</c> 旗標）對齊的形狀，其他在載入時丟錯（O3D-I15，fail closed）：關鍵字白名單同中心的 <c>assertSupported</c>；
/// type 不收 <c>number</c>（非整數不比範圍，界限會形同虛設）；const／enum 只收字串、布林、null；items、properties 的值必須是物件；數字界限是整數字面值且在 ±(2⁵³−1) 內；
/// pattern 限於 <c>^…$</c> 加 ASCII 字面、字元類與量詞的子集，結尾的 <c>$</c> 換成 <c>\z</c>（.NET 的 <c>$</c> 會匹配結尾換行之前），而且載入時就編譯一次，正則無效即丟錯。
/// </para>
/// </summary>
public static partial class ContractSchema
{
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$comment", "type", "const", "enum", "properties", "required", "additionalProperties", "items",
        "pattern", "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems",
    };

    private static readonly HashSet<string> Types = new(StringComparer.Ordinal) { "null", "boolean", "object", "array", "integer", "string" };

    /// <summary>JavaScript 能精確表示的最大整數（2⁵³−1）；數字界限超過它，兩端的比較就可能不同。</summary>
    private const string MaxSafeInteger = "9007199254740991";

    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);

    /// <summary>合格回 null，否則回第一個不合格的位置（JSON Pointer，根是空字串）。schema 必須經過 <see cref="Load"/>。</summary>
    public static string? Error(JsonObject schema, JsonNode? value, string path = "")
    {
        if (schema.TryGetPropertyValue("const", out var constant) && !JsonNode.DeepEquals(constant, value)) return path;
        if (schema["enum"] is JsonArray choices && !choices.Any(c => JsonNode.DeepEquals(c, value))) return path;
        if (schema["type"] is { } type)
        {
            var types = type is JsonArray list ? list.Select(t => t!.GetValue<string>()) : [type.GetValue<string>()];
            if (!types.Contains(TypeOf(value))) return path;
        }
        var kind = TypeOf(value);
        if (kind == "string")
        {
            var text = value!.GetValue<string>();
            var length = text.EnumerateRunes().Count();
            if (schema["minLength"] is { } min && length < Bound(min)) return path;
            if (schema["maxLength"] is { } max && length > Bound(max)) return path;
            if (schema["pattern"] is { } pattern && !Pattern(pattern.GetValue<string>()).IsMatch(text)) return path;
        }
        // 非整數字面值在維運中心是 NaN，和任何界限比較都不成立，所以只比整數
        if (kind == "integer")
        {
            var literal = value!.ToJsonString();
            if (schema["minimum"] is { } min && CompareIntegers(literal, min.ToJsonString()) < 0) return path;
            if (schema["maximum"] is { } max && CompareIntegers(literal, max.ToJsonString()) > 0) return path;
        }
        if (value is JsonArray array)
        {
            if (schema["minItems"] is { } min && array.Count < Bound(min)) return path;
            if (schema["maxItems"] is { } max && array.Count > Bound(max)) return path;
            if (schema["items"] is JsonObject items)
                for (var i = 0; i < array.Count; i++)
                    if (Error(items, array[i], $"{path}/{i}") is { } failed) return failed;
        }
        if (value is JsonObject obj)
        {
            var props = schema["properties"] as JsonObject ?? [];
            if (schema["required"] is JsonArray required)
                foreach (var key in required.Select(r => r!.GetValue<string>()))
                    if (!obj.ContainsKey(key)) return $"{path}/{Escape(key)}";
            if (schema.ContainsKey("additionalProperties"))
                foreach (var key in JsKeyOrder(obj))
                    if (!props.ContainsKey(key)) return $"{path}/{Escape(key)}";
            foreach (var key in JsKeyOrder(props))
                if (obj.TryGetPropertyValue(key, out var child) && Error(props[key]!.AsObject(), child, $"{path}/{Escape(key)}") is { } failed)
                    return failed;
        }
        return null;
    }

    /// <summary>
    /// 驗過契約的整數欄位讀值（語意層用，和 <see cref="Error"/> 同一種讀法）：整數字面值且在 long 範圍內才回值，其他回 null（呼叫端回欄位路徑，不拋例外）。
    /// </summary>
    public static long? Integer(JsonNode? value) =>
        TypeOf(value) == "integer" && long.TryParse(value!.ToJsonString(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var n) ? n : null;

    /// <summary>
    /// 讀契約：解析、展開全部節點（<see cref="JsonNode"/> 第一次列舉才建內部結構，不是執行緒安全；先展開，之後並行唯讀），
    /// 再檢查只用了支援的關鍵字與形狀（不支援就丟錯）。
    /// </summary>
    public static JsonObject Load(string json, string name)
    {
        var schema = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException($"契約不是物件（{name}）");
        Materialize(schema);
        AssertSupported(schema, name);
        return schema;
    }

    private static void Materialize(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var (_, child) in obj) Materialize(child);
        else if (node is JsonArray array) foreach (var child in array) Materialize(child);
    }

    private static void AssertSupported(JsonObject schema, string at)
    {
        InvalidOperationException Bad(string what) => new($"契約用了不支援的寫法：{what}（{at}）");
        foreach (var (key, _) in schema)
            if (!Supported.Contains(key)) throw Bad($"關鍵字 {key}");
        if (schema.TryGetPropertyValue("additionalProperties", out var extra) && !(extra is JsonValue v && v.GetValueKind() == JsonValueKind.False))
            throw Bad("additionalProperties 只支援 false");
        if (schema.TryGetPropertyValue("const", out var constant) && !IsPlainScalar(constant)) throw Bad("const 只收字串、布林、null");
        if (schema.TryGetPropertyValue("enum", out var choices) && !(choices is JsonArray list && list.All(IsPlainScalar)))
            throw Bad("enum 只收字串、布林、null 的陣列");
        if (schema.TryGetPropertyValue("type", out var type) && !(IsTypeName(type) || type is JsonArray names && names.Count > 0 && names.All(IsTypeName)))
            throw Bad("type");
        if (schema.TryGetPropertyValue("required", out var required) && !(required is JsonArray keys && keys.All(k => k?.GetValueKind() == JsonValueKind.String)))
            throw Bad("required 只收字串陣列");
        foreach (var name in new[] { "minLength", "maxLength", "minItems", "maxItems" })
            if (schema.TryGetPropertyValue(name, out var bound) && !(IsIntegerLiteral(bound) && !bound!.ToJsonString().StartsWith('-') && bound.ToJsonString().Length <= 9))
                throw Bad($"{name} 只收 0 到 999999999 的整數");
        foreach (var name in new[] { "minimum", "maximum" })
            if (schema.TryGetPropertyValue(name, out var bound) && !(IsIntegerLiteral(bound)
                    && CompareIntegers(bound!.ToJsonString(), MaxSafeInteger) <= 0 && CompareIntegers(bound.ToJsonString(), "-" + MaxSafeInteger) >= 0))
                throw Bad($"{name} 只收 ±(2⁵³−1) 內的整數");
        if (schema.TryGetPropertyValue("pattern", out var pattern)
            && !(pattern?.GetValueKind() == JsonValueKind.String && IsSupportedPattern(pattern.GetValue<string>())))
            throw Bad("pattern 超出子集（只收 ^…$、ASCII 字面、字元類與量詞）");
        if (pattern is not null)
        {
            // 子集只看形狀（^a{2,1}$、^[z-a]$ 也符合），用驗證時的同一個正則先編譯一次
            try { Pattern(pattern.GetValue<string>()); }
            catch (ArgumentException e) { throw new InvalidOperationException($"{Bad("pattern 不是有效的正則").Message}：{e.Message}", e); }
        }
        if (schema.TryGetPropertyValue("properties", out var props))
        {
            if (props is not JsonObject map) throw Bad("properties 必須是物件");
            foreach (var (key, sub) in map)
                AssertSupported(sub as JsonObject ?? throw Bad($"properties/{key} 必須是物件"), $"{at}/properties/{key}");
        }
        if (schema.TryGetPropertyValue("items", out var items))
            AssertSupported(items as JsonObject ?? throw Bad("items 必須是物件（不支援陣列形式）"), $"{at}/items");
    }

    private static bool IsPlainScalar(JsonNode? node) =>
        node is null || node.GetValueKind() is JsonValueKind.String or JsonValueKind.True or JsonValueKind.False;

    private static bool IsTypeName(JsonNode? node) => node?.GetValueKind() == JsonValueKind.String && Types.Contains(node.GetValue<string>());

    private static bool IsIntegerLiteral(JsonNode? node) =>
        node is JsonValue && node.GetValueKind() == JsonValueKind.Number && IntegerLiteral().IsMatch(node.ToJsonString());

    /// <summary>
    /// pattern 子集：<c>^</c> 開頭、未跳脫的 <c>$</c> 結尾，中間只有 ASCII 英數與少數標點的字面、<c>\</c> 跳脫的語法字元、
    /// 不含跳脫與開頭 <c>^</c> 的 ASCII 字元類，以及量詞 <c>?</c>、<c>*</c>、<c>+</c>、<c>{n}</c>、<c>{n,m}</c>。
    /// 群組、選擇（<c>|</c>）、<c>.</c>、<c>\d</c> 這類類別跳脫、中間的錨點都不收：它們在 .NET 與 JavaScript 的語意不同。
    /// </summary>
    private static bool IsSupportedPattern(string p) => SupportedPattern().IsMatch(p);

    private static double Bound(JsonNode node) => long.Parse(node.ToJsonString(), CultureInfo.InvariantCulture);

    /// <summary>兩個整數字面值逐位比較（不轉數字，任何長度都精確）。</summary>
    private static int CompareIntegers(string a, string b)
    {
        var (na, nb) = (a.StartsWith('-') && a != "-0", b.StartsWith('-') && b != "-0");
        if (na != nb) return na ? -1 : 1;
        var (ma, mb) = (a.TrimStart('-'), b.TrimStart('-'));
        var magnitude = ma.Length != mb.Length ? ma.Length.CompareTo(mb.Length) : string.CompareOrdinal(ma, mb);
        return na ? -magnitude : magnitude;
    }

    /// <summary>JavaScript 的型別判斷：數字只有整數字面值算 integer（O3D-I14）；其他數字寫法在維運中心是 NaN，算 number。</summary>
    private static string TypeOf(JsonNode? value) => value switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        _ => value.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => IntegerLiteral().IsMatch(value.ToJsonString()) ? "integer" : "number",
            _ => "null",
        },
    };

    /// <summary>子集已保證最後一個字元是唯一的結尾錨點 <c>$</c>，換成只匹配字串結尾的 <c>\z</c>。</summary>
    private static Regex Pattern(string pattern) =>
        Patterns.GetOrAdd(pattern, p => new Regex(p[..^1] + @"\z", RegexOptions.CultureInvariant));

    /// <summary>JavaScript Object.keys 的順序：陣列索引形式的鍵（0 到 2³²−2）由小到大排最前，其餘照插入順序。</summary>
    private static IEnumerable<string> JsKeyOrder(JsonObject obj)
    {
        var keys = obj.Select(p => p.Key).ToList();
        static bool IsIndex(string k, out uint n) =>
            uint.TryParse(k, NumberStyles.None, CultureInfo.InvariantCulture, out n) && n != uint.MaxValue && n.ToString(CultureInfo.InvariantCulture) == k;
        return keys.Where(k => IsIndex(k, out _)).OrderBy(k => { IsIndex(k, out var n); return n; })
            .Concat(keys.Where(k => !IsIndex(k, out _)));
    }

    private static string Escape(string key) => key.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);

    /// <summary>JSON 的整數字面值（沒有小數點與指數）。</summary>
    [GeneratedRegex(@"^-?(?:0|[1-9][0-9]*)\z")]
    private static partial Regex IntegerLiteral();

    /// <summary>pattern 子集的文法（見 <see cref="IsSupportedPattern"/>）。</summary>
    [GeneratedRegex(@"^\^(?:(?:[A-Za-z0-9_:@<>,=!#%&~ -]|\\[\^$\\.*+?()\[\]{}|/]|\[[A-Za-z0-9_.:{}/<>@|+,=!#%&~ -]+\])(?:[?*+]|\{[0-9]{1,3}(?:,[0-9]{1,3})?\})?)*\$\z")]
    private static partial Regex SupportedPattern();
}
