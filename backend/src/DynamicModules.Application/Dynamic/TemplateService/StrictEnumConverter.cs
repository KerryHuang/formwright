using System.Text.Json;
using System.Text.Json.Serialization;

namespace DynamicModules.Application.Dynamic.TemplateService;

/// <summary>
/// 範本與積木包檔的列舉只收契約寫法：camelCase 字串、大小寫完全一致（hr1b 審查 r1 必修 5）。
/// 內建的 JsonStringEnumConverter 讀取時不分大小寫、也收整數與數字字串，舊格式能藉此把新列舉值（例如本部門範圍）帶進來。
/// 寫出時同 camelCase。屬可寫死清單（格式技術限制）。
/// </summary>
public sealed class StrictEnumConverter : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => typeToConvert.IsEnum;

    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(typeof(Converter<>).MakeGenericType(typeToConvert))!;

    private sealed class Converter<T> : JsonConverter<T> where T : struct, Enum
    {
        private static readonly Dictionary<string, T> ByName =
            Enum.GetValues<T>().ToDictionary(v => JsonNamingPolicy.CamelCase.ConvertName(v.ToString()), StringComparer.Ordinal);
        private static readonly Dictionary<T, string> NameOf = ByName.ToDictionary(x => x.Value, x => x.Key);

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.String && reader.GetString() is { } text && ByName.TryGetValue(text, out var value))
                return value;
            // 不帶訊息：System.Text.Json 會補上「轉不成 T」與 JSON 路徑（和內建轉換器的錯誤一樣，呼叫端靠路徑指出哪一列）
            throw new JsonException();
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WriteStringValue(NameOf.TryGetValue(value, out var name) ? name : throw new JsonException($"{typeof(T).Name} 沒有 {value} 這個值"));

        public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            reader.GetString() is { } text && ByName.TryGetValue(text, out var value)
                ? value : throw new JsonException();

        public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options) =>
            writer.WritePropertyName(NameOf[value]);
    }
}
