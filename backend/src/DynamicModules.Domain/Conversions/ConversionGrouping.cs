using System.Globalization;
using System.Text.Json;

namespace DynamicModules.Domain.Conversions;

/// <summary>一組：Key 是正規化後的分組鍵，Rows 是依原順序歸到這組的列。</summary>
public sealed record ConversionGroup<T>(string Key, IReadOnlyList<T> Rows);

/// <summary>
/// 分組拆單（K-01）的純函式：依分組值第一次出現的順序分組、分組值正規化、同組各列取最小或最大值。
/// 上限是技術限制（可寫死清單）：分組欄位最多 <see cref="MaxKeys"/> 個、一次最多產生 <see cref="MaxTargets"/> 張。
/// </summary>
public static class ConversionGrouping
{
    public const int MaxKeys = 3;
    public const int MaxTargets = 50;

    /// <summary>每列的鍵由 <paramref name="keyOf"/> 給；同鍵的列依原順序放同一組，組的順序是鍵第一次出現的順序。</summary>
    public static IReadOnlyList<ConversionGroup<T>> Group<T>(IEnumerable<T> rows, Func<T, string> keyOf)
    {
        var order = new List<string>();
        var byKey = new Dictionary<string, List<T>>(StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var key = keyOf(row);
            if (!byKey.TryGetValue(key, out var list))
            {
                byKey[key] = list = [];
                order.Add(key);
            }
            list.Add(row);
        }
        return order.Select(k => new ConversionGroup<T>(k, byKey[k])).ToList();
    }

    /// <summary>
    /// 一個分組值的正規形式；空白回 null（null、空字串或只有空白、空陣列）。數字去尾零，參照存成數字或字串都一樣。
    /// </summary>
    public static string? ValueKey(JsonElement? value) => value is not { } v ? null : v.ValueKind switch
    {
        JsonValueKind.Null or JsonValueKind.Undefined => null,
        JsonValueKind.String => string.IsNullOrWhiteSpace(v.GetString()) ? null : v.GetString(),
        JsonValueKind.Number => v.TryGetDecimal(out var d) ? d.ToString("G29", CultureInfo.InvariantCulture) : v.GetRawText(),
        JsonValueKind.True => "true",
        JsonValueKind.False => "false",
        JsonValueKind.Array => v.GetArrayLength() == 0 ? null : v.GetRawText(),
        _ => v.GetRawText(),
    };

    /// <summary>
    /// 多個分組值組成一個鍵；任一個空白回 null。單一值就是值本身；多個值序列化成 JSON 陣列，
    /// 值裡含任何字元（含分隔字元、引號）都不會讓不同的值組撞成同一個鍵。
    /// </summary>
    public static string? CompositeKey(IEnumerable<string?> parts)
    {
        var list = parts.ToList();
        if (list.Any(p => p is null)) return null;
        return list.Count == 1 ? list[0] : JsonSerializer.Serialize(list);
    }

    /// <summary>
    /// 一串可含空白（null）的值組成一個鍵，永遠序列化成 JSON 陣列（單一值也是），空白與空字串、不同長度都不會撞。
    /// 給佔用帳等以維度值為鍵的分組用；<see cref="CompositeKey"/> 遇空白回 null、單一值回值本身，不能直接拿來當分組鍵。
    /// </summary>
    public static string TupleKey(IEnumerable<string?> parts) => JsonSerializer.Serialize(parts.ToList());

    public const string Min = "min", Max = "max";

    /// <summary>
    /// 同組各列取最小（min）或最大（max）：數字比大小，文字（ISO 日期）依序數比；空白的列略過，全部空白回 null。
    /// 數字與文字混在一起時只比數字（設定驗證已保證來源是同一個日期或數字欄位）。
    /// </summary>
    public static JsonElement? Aggregate(string fn, IEnumerable<JsonElement?> values)
    {
        var present = values.Where(v => ValueKey(v) is not null).Select(v => v!.Value).ToList();
        var numbers = present.Where(v => v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out _)).ToList();
        if (numbers.Count > 0)
            return fn == Max ? numbers.MaxBy(v => v.GetDecimal()) : numbers.MinBy(v => v.GetDecimal());
        var texts = present.Where(v => v.ValueKind == JsonValueKind.String).ToList();
        if (texts.Count == 0) return null;
        var ordered = texts.OrderBy(v => v.GetString(), StringComparer.Ordinal).ToList();
        return fn == Max ? ordered[^1] : ordered[0];
    }
}
