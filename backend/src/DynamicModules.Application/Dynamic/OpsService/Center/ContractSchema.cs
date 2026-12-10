using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace DynamicModules.Application.Dynamic.OpsService.Center;

/// <summary>
/// 推送契約的 JSON schema 子集直譯器（o3d §3.3、§14 O3D-I10）：逐行對照維運中心 <c>ops-center/src/shared/schema.ts</c> 的 <c>validate</c>，
/// 兩端回同一個「第一個不合格」的 JSON Pointer。JsonSchema.Net 的 <c>InstanceLocation</c> 在缺必填欄位時指向父物件、第一個錯誤也沒有固定順序，
/// 不能保證路徑一致，所以推送契約改用這份。檢查順序：const → enum → type → 字串長度與 pattern → 數字範圍 → 陣列件數與逐件 →
/// 物件必填（缺的鍵）→ 多出的鍵（照 JavaScript 的鍵順序）→ 依 schema 的 properties 順序逐欄。
/// pattern 照 JavaScript（<c>u</c> 旗標）語意：結尾的 <c>$</c> 只匹配字串結尾（.NET 的 <c>$</c> 會匹配結尾換行之前，r2 必修 1），換成 <c>\z</c>。
/// 只支援契約用到的關鍵字；遇到其他關鍵字丟錯（中心的 <c>assertSupported</c> 同一份清單）。
/// </summary>
internal static class ContractSchema
{
    private static readonly HashSet<string> Supported = new(StringComparer.Ordinal)
    {
        "$schema", "$id", "$comment", "type", "const", "enum", "properties", "required", "additionalProperties", "items",
        "pattern", "minLength", "maxLength", "minimum", "maximum", "minItems", "maxItems",
    };

    private static readonly ConcurrentDictionary<string, Regex> Patterns = new(StringComparer.Ordinal);

    /// <summary>合格回 null，否則回第一個不合格的位置（JSON Pointer，根是空字串）。</summary>
    public static string? Error(JsonObject schema, JsonNode? value, string path = "")
    {
        if (schema.TryGetPropertyValue("const", out var constant) && !JsonNode.DeepEquals(constant, value)) return path;
        if (schema["enum"] is JsonArray choices && !choices.Any(c => JsonNode.DeepEquals(c, value))) return path;
        if (schema["type"] is { } type)
        {
            var types = type is JsonArray list ? list.Select(t => t!.GetValue<string>()) : [type.GetValue<string>()];
            if (!types.Any(t => TypeMatches(t, value))) return path;
        }
        var kind = TypeOf(value);
        if (kind == "string")
        {
            var text = value!.GetValue<string>();
            var length = text.EnumerateRunes().Count();
            if (schema["minLength"] is JsonValue min && length < min.GetValue<double>()) return path;
            if (schema["maxLength"] is JsonValue max && length > max.GetValue<double>()) return path;
            if (schema["pattern"] is JsonValue pattern && !Pattern(pattern.GetValue<string>()).IsMatch(text)) return path;
        }
        if (kind is "integer" or "number")
        {
            var number = Number(value!);
            if (schema["minimum"] is JsonValue min && number < min.GetValue<double>()) return path;
            if (schema["maximum"] is JsonValue max && number > max.GetValue<double>()) return path;
        }
        if (value is JsonArray array)
        {
            if (schema["minItems"] is JsonValue min && array.Count < min.GetValue<double>()) return path;
            if (schema["maxItems"] is JsonValue max && array.Count > max.GetValue<double>()) return path;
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
            if (schema["additionalProperties"] is JsonValue extra && extra.GetValue<bool>() == false)
                foreach (var key in JsKeyOrder(obj))
                    if (!props.ContainsKey(key)) return $"{path}/{Escape(key)}";
            foreach (var (key, sub) in props)
                if (obj.TryGetPropertyValue(key, out var child) && Error(sub!.AsObject(), child, $"{path}/{Escape(key)}") is { } failed) return failed;
        }
        return null;
    }

    /// <summary>
    /// 讀契約：解析、展開全部節點（<see cref="JsonNode"/> 第一次列舉才建內部結構，不是執行緒安全；先展開，之後並行唯讀），
    /// 再檢查只用了支援的關鍵字。
    /// </summary>
    public static JsonObject Load(string json, string name)
    {
        var schema = JsonNode.Parse(json)!.AsObject();
        Materialize(schema);
        AssertSupported(schema, name);
        return schema;
    }

    private static void Materialize(JsonNode? node)
    {
        if (node is JsonObject obj) foreach (var (_, child) in obj) Materialize(child);
        else if (node is JsonArray array) foreach (var child in array) Materialize(child);
    }

    /// <summary>schema 只用直譯器支援的關鍵字；additionalProperties 只收 false（同中心的 assertSupported）。</summary>
    public static void AssertSupported(JsonObject schema, string at = "#")
    {
        foreach (var (key, _) in schema)
            if (!Supported.Contains(key)) throw new InvalidOperationException($"契約用了不支援的關鍵字 {key}（{at}）");
        if (schema.TryGetPropertyValue("additionalProperties", out var extra) && !(extra is JsonValue v && v.GetValueKind() == JsonValueKind.False))
            throw new InvalidOperationException($"additionalProperties 只支援 false（{at}）");
        if (schema["properties"] is JsonObject props)
            foreach (var (key, sub) in props) AssertSupported(sub!.AsObject(), $"{at}/properties/{key}");
        if (schema["items"] is JsonObject items) AssertSupported(items, $"{at}/items");
    }

    /// <summary>JavaScript 的型別判斷：整數是沒有小數部分的數字（1.0 也算），和 Number.isInteger 一致。</summary>
    private static string TypeOf(JsonNode? value) => value switch
    {
        null => "null",
        JsonArray => "array",
        JsonObject => "object",
        _ => value.GetValueKind() switch
        {
            JsonValueKind.String => "string",
            JsonValueKind.True or JsonValueKind.False => "boolean",
            JsonValueKind.Number => Number(value) is var d && double.IsFinite(d) && Math.Floor(d) == d ? "integer" : "number",
            _ => "null",
        },
    };

    private static bool TypeMatches(string want, JsonNode? value)
    {
        var got = TypeOf(value);
        return want == got || (want == "number" && got == "integer");
    }

    /// <summary>JSON 數字照 JavaScript 解析成 double（超出範圍的整數也一樣近似）。</summary>
    private static double Number(JsonNode value) =>
        double.Parse(value.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture);

    private static Regex Pattern(string pattern) => Patterns.GetOrAdd(pattern, p =>
        new Regex(p.EndsWith('$') && !p.EndsWith(@"\$", StringComparison.Ordinal) ? p[..^1] + @"\z" : p, RegexOptions.CultureInvariant));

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
}
