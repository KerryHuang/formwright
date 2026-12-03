using System.Text.Json;

namespace DynamicModules.Domain.ValueObjects;

/// <summary>帶值鏈（s2f 設計 §8.1）：依序取第一個有值的來源；null、沒有值、空字串都算空。前後端共用 shared/default-chain-cases.json。</summary>
public static class DefaultChain
{
    public static JsonElement? Resolve(IReadOnlyList<JsonElement?> candidates) =>
        candidates.FirstOrDefault(c => !IsEmpty(c));

    public static bool IsEmpty(JsonElement? v) => v is not { } e
        || e.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined
        || e.ValueKind == JsonValueKind.String && string.IsNullOrEmpty(e.GetString());
}
