using System.Text.Json;
using System.Text.Json.Serialization;
using DynamicModules.Application.Dynamic.TemplateService;

namespace DynamicModules.Application.Dynamic.AppService;

// 清單裡的 null 項目（#512）：引用層與轉換程式都假設清單沒有 null，漏一個就拋例外變 500。
// 不逐一列舉清單，整份走訪一次，之後新增的清單自動涵蓋。
public static partial class AppPackageValidator
{
    /// <summary>最多回報幾個含 null 的清單（技術限制：路徑含檔案裡的鍵名，不讓錯誤量跟著檔案放大）。</summary>
    private const int MaxNullListErrors = 20;

    private static readonly JsonSerializerOptions NullScanOptions = new(TemplateJson.Options)
    {
        Converters = { new MissingElementAsNullConverter() }
    };

    /// <summary>含 null 的清單，每個清單報第一個。條件的比較值（鍵名 value）不管：null 在那裡是值，不是項目。</summary>
    private static List<string> NullsInLists<T>(T root, string path)
    {
        var errors = new List<string>();
        var at = new List<string> { path };
        // 用 JsonElement 走訪，不用 JsonNode：JsonObject 遇到只差大小寫的鍵（欄位代號可以這樣取）會拋例外
        Walk(JsonSerializer.SerializeToElement(root, NullScanOptions));
        return errors;

        void Walk(JsonElement node)
        {
            if (errors.Count >= MaxNullListErrors) return;
            if (node.ValueKind == JsonValueKind.Array)
            {
                var items = node.EnumerateArray().ToList();
                if (items.FindIndex(x => x.ValueKind == JsonValueKind.Null) is >= 0 and var first)
                    errors.Add($"{string.Concat(at).TrimStart('.')}[{first}]: 不能是 null");
                for (var i = 0; i < items.Count; i++) Into($"[{i}]", items[i]);
            }
            else if (node.ValueKind == JsonValueKind.Object)
                foreach (var p in node.EnumerateObject())
                    if (p.Name != "value" || p.Value.ValueKind != JsonValueKind.Array) Into($".{p.Name}", p.Value);
        }

        void Into(string segment, JsonElement node)
        {
            if (node.ValueKind is not (JsonValueKind.Array or JsonValueKind.Object)) return;
            at.Add(segment);
            Walk(node);
            at.RemoveAt(at.Count - 1);
        }
    }

    /// <summary>檔案沒寫的 JsonElement 欄位是 Undefined，預設的寫法會拋例外；走訪時當成 null。</summary>
    private sealed class MissingElementAsNullConverter : JsonConverter<JsonElement>
    {
        public override JsonElement Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            JsonElement.ParseValue(ref reader);

        public override void Write(Utf8JsonWriter writer, JsonElement value, JsonSerializerOptions options)
        {
            if (value.ValueKind == JsonValueKind.Undefined) writer.WriteNullValue();
            else value.WriteTo(writer);
        }
    }
}
