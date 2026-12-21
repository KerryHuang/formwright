using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace DynamicModules.Application.Dynamic.AppService.Data;

/// <summary>
/// 套件效果的 each 物件形（格式 37，s4p2 K-05）：檔案的 <c>each: { via, lines }</c> 對到 <see cref="AppEffect.EachVia"/>，
/// 字串形照舊是 <see cref="AppEffect.Each"/>。檔案裡直接寫 eachVia 視同不認得的鍵。掛在 <see cref="TemplateService.TemplateJson.Options"/>。
/// </summary>
public sealed class AppEffectJsonConverter : JsonConverter<AppEffect>
{
    private const string EachVia = "eachVia";
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<JsonSerializerOptions, JsonSerializerOptions> Inner = new();

    private static JsonSerializerOptions InnerOf(JsonSerializerOptions options) => Inner.GetValue(options, o =>
    {
        var copy = new JsonSerializerOptions(o);
        foreach (var c in copy.Converters.OfType<AppEffectJsonConverter>().ToList()) copy.Converters.Remove(c);
        return copy;
    });

    public override AppEffect? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (JsonNode.Parse(ref reader) is not JsonObject obj) throw new JsonException("效果要是物件");
        if (obj.ContainsKey(EachVia)) throw new JsonException($"效果不認得 \"{EachVia}\"");
        if (obj["each"] is JsonObject each)
        {
            if (each.Any(kv => kv.Key is not ("via" or "lines")) || each["via"] is not JsonValue || each["lines"] is not JsonValue)
                throw new JsonException("each 物件要寫 { via, lines }");
            obj.Remove("each");
            obj[EachVia] = each.DeepClone();
        }
        return obj.Deserialize<AppEffect>(InnerOf(options));
    }

    public override void Write(Utf8JsonWriter writer, AppEffect value, JsonSerializerOptions options)
    {
        var node = JsonSerializer.SerializeToNode(value, InnerOf(options))!.AsObject();
        if (node[EachVia] is JsonNode via)
        {
            node.Remove(EachVia);
            node["each"] = via.DeepClone();
        }
        node.WriteTo(writer, options);
    }
}
