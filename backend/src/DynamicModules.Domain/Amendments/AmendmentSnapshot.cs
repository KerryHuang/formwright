using System.Text.Json;

namespace DynamicModules.Domain.Amendments;

/// <summary>
/// 進入變更狀態當下的單據快照（s2f 設計 §4.6）：表頭值與各明細模組的未刪除列。明細鍵是明細模組的 Module.Key，列依 Id 遞增。
/// 再確認時以同樣形狀組「變更後快照」算差異。
/// </summary>
public sealed record AmendmentSnapshot(Dictionary<string, JsonElement?> Header, Dictionary<string, List<AmendmentRow>> Details)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static string Serialize(AmendmentSnapshot snapshot) => JsonSerializer.Serialize(Normalize(snapshot), Json);

    /// <summary>解析失敗丟例外（fail closed：快照壞了不能當成「沒有變更前的值」）。</summary>
    public static AmendmentSnapshot Parse(string json) =>
        Normalize(JsonSerializer.Deserialize<AmendmentSnapshot>(json, Json) ?? throw new JsonException("變更快照是 null"));

    private static AmendmentSnapshot Normalize(AmendmentSnapshot s) => new(
        s.Header ?? throw new JsonException("變更快照缺表頭"),
        (s.Details ?? throw new JsonException("變更快照缺明細")).ToDictionary(kv => kv.Key, kv => kv.Value.OrderBy(r => r.Id).ToList()));
}

public sealed record AmendmentRow(long Id, Dictionary<string, JsonElement?> Values);
