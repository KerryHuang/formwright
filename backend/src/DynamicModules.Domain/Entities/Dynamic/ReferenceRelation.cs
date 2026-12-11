using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 參照欄位的關係：一般參照、明細（子記錄）、明細追溯（指向另一個明細模組的列，唯讀、只由轉換寫入，pb1 設計 D-17）、
/// 表頭追溯（指向同積木包的一般模組記錄，可由使用者挑選；算追溯關係，有下游時擋上游取消與刪除、可當履約來源，s3c 設計 §10.4 K-04）；
/// JSON 為 lookup、detail、lineTrace、headerTrace。
/// </summary>
[JsonConverter(typeof(ReferenceRelationConverter))]
public enum ReferenceRelation { Lookup, Detail, LineTrace, HeaderTrace }

/// <summary>追溯關係的共用判斷。</summary>
public static class ReferenceRelations
{
    /// <summary>明細追溯或表頭追溯（追溯守衛、履約來源都認這兩種）。</summary>
    public static bool IsTrace(ReferenceRelation? relation) => relation is ReferenceRelation.LineTrace or ReferenceRelation.HeaderTrace;
}

public sealed class ReferenceRelationConverter : JsonConverter<ReferenceRelation>
{
    public override ReferenceRelation Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        TryParse(reader.GetString(), out var value)
            ? value
            : throw new JsonException($"Unknown ReferenceRelation: {reader.GetString()}");

    /// <summary>
    /// 反序列化用的同一套解析（不分大小寫）；驗證 JSON 原文的地方也用它，大小寫不同的寫法才躲不過驗證。
    /// 只收已定義的名稱：<see cref="Enum.TryParse{TEnum}(string, bool, out TEnum)"/> 會把數字字串與「a, b」旗標組合解析成值（可能沒定義），這裡一律拒絕（審查 T6 建議 7）。
    /// </summary>
    public static bool TryParse(string? text, out ReferenceRelation value)
    {
        value = default;
        var name = Enum.GetNames<ReferenceRelation>().FirstOrDefault(n => string.Equals(n, text, StringComparison.OrdinalIgnoreCase));
        return name is not null && Enum.TryParse(name, out value);
    }

    public override void Write(Utf8JsonWriter writer, ReferenceRelation value, JsonSerializerOptions options) =>
        writer.WriteStringValue(JsonNamingPolicy.CamelCase.ConvertName(value.ToString()));
}
