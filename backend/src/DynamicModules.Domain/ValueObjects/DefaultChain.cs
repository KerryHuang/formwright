using System.Text.Json;

namespace DynamicModules.Domain.ValueObjects;

/// <summary>帶值鏈（s2f 設計 §8.1）：依序取第一個有值的來源；null、沒有值、空字串都算空。前後端共用 shared/default-chain-cases.json。</summary>
public static class DefaultChain
{
    /// <summary>帶值來源與本欄位型別相容：同型別，或自動編號帶到文字（編號是文字值，例：完工批號預設帶工令單號，s2g5 T-G50）。</summary>
    public static bool Compatible(Entities.Dynamic.FieldType source, Entities.Dynamic.FieldType own) =>
        source == own || source == Entities.Dynamic.FieldType.AutoNumber && own == Entities.Dynamic.FieldType.Text;

    public static JsonElement? Resolve(IReadOnlyList<JsonElement?> candidates) =>
        candidates.FirstOrDefault(c => !IsEmpty(c));

    public static bool IsEmpty(JsonElement? v) => v is not { } e
        || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || e.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(e.GetString());
}
