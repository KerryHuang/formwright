using System.Text.Json;

namespace DynamicModules.Domain.FieldTypes;

/// <summary>
/// 欄位值依內容比、不比 JSON 原文（#561）：保存的 JSON 會跳脫非 ASCII 與 HTML 敏感字元，請求原文不跳脫。
/// 只看內容、不驗格式；重複的屬性名稱是壞掉的輸入，一律算不同、不丟例外，交給後面的欄位驗證回格式錯誤。
/// </summary>
public static class JsonContent
{
    /// <summary>
    /// 陣列欄位值：全是字串的（多選）不看順序與重複——保存端依選項順序排序、去重，請求端照送出的順序。
    /// 其他（附件的物件陣列）順序有意義，逐一比內容，物件的屬性順序不影響。
    /// </summary>
    public static bool SameArray(JsonElement a, JsonElement b)
    {
        static bool Strings(JsonElement x) => x.EnumerateArray().All(i => i.ValueKind == JsonValueKind.String);
        if (Strings(a) && Strings(b))
            return a.EnumerateArray().Select(i => i.GetString()).ToHashSet(StringComparer.Ordinal).SetEquals(b.EnumerateArray().Select(i => i.GetString()));
        return Same(a, b);
    }

    private static bool Same(JsonElement a, JsonElement b) => (a.ValueKind, b.ValueKind) switch
    {
        (JsonValueKind.String, JsonValueKind.String) => a.GetString() == b.GetString(),
        (JsonValueKind.Number, JsonValueKind.Number) => a.TryGetDecimal(out var x) && b.TryGetDecimal(out var y) ? x == y : a.GetRawText() == b.GetRawText(),
        (JsonValueKind.Array, JsonValueKind.Array) => a.GetArrayLength() == b.GetArrayLength() && a.EnumerateArray().Zip(b.EnumerateArray()).All(p => Same(p.First, p.Second)),
        (JsonValueKind.Object, JsonValueKind.Object) => SameObject(a, b),
        _ => a.ValueKind == b.ValueKind
    };

    private static bool SameObject(JsonElement a, JsonElement b)
    {
        var (left, right) = (a.EnumerateObject().ToList(), b.EnumerateObject().ToList());
        var names = left.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        return left.Count == right.Count && names.Count == left.Count && names.SetEquals(right.Select(p => p.Name))
            && left.All(p => Same(p.Value, b.GetProperty(p.Name)));
    }
}
