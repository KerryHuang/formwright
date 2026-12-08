namespace DynamicModules.TestSupport;

/// <summary>
/// 外部資料來源（s2ha，tx1a §8.8）的測試積木包：幣別 ccy、匯率種類 rtype、匯率 rate，來源 test-rates 用 bot-fx。
/// 欄位標籤等於欄位代號。內建 currency 主檔套件是 txh 段的事，這裡只用測試套件。
/// </summary>
public static class FeedTestPackages
{
    public const string AppId = "test-fx", FeedKey = "test-rates";
    public const string Currency = "fx-ccy", RateType = "fx-rtype", Rate = "fx-rate";

    public const string DefaultFeeds = """
        [ { "code": "test-rates", "provider": "bot-fx", "module": "rate", "key": ["currency", "rateType", "date"],
            "map": { "currency": { "lookup": "test-fx/ccy.code" }, "rateType": { "lookup": "rtype.code" }, "date": "date",
                     "rate": { "value": "rate", "multiply": "ccy.rateUnit" } },
            "base": { "flagged": "ccy.isBase", "value": "ccy.code" } } ]
        """;

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string key, string title, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "{{key}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{title}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    /// <param name="feeds">feeds 陣列的 JSON；null 表示不帶 feeds。</param>
    public static string App(int formatVersion = 23, string? feeds = DefaultFeeds) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "匯率（測試）" } },
          "groups": [],
          "modules": [
            {{Module("ccy", Currency, "code",
                Field("code", "text", """{ "required": true }"""), Field("name", "text"),
                Field("rateUnit", "integer", """{ "defaultValue": 1 }"""), Field("isBase", "boolean"),
                Field("active", "boolean", """{ "defaultValue": true }"""))}},
            {{Module("rtype", RateType, "code", Field("code", "text", """{ "required": true }"""), Field("name", "text"))}},
            {{Module("rate", Rate, "note",
                Field("currency", "reference", """{ "required": true, "refTarget": { "kind": "module", "key": "ccy" } }"""),
                Field("rateType", "reference", """{ "required": true, "refTarget": { "kind": "module", "key": "rtype" } }"""),
                Field("date", "date", """{ "required": true }"""),
                Field("rate", "decimal", """{ "required": true, "scale": 6 }"""),
                Field("note", "text"))}}
          ]{{(feeds is null ? "" : $",\n  \"feeds\": {feeds}")}}
        }
        """;
}
