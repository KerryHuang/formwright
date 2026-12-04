using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g1 共用核心的測試積木包（查表、位數來源、被引用鎖、每單位價格、唯讀追溯 derive、記錄來源；id 都不是內建的，不放進 backend/apps/）。
/// 主檔 test-lk：measure（code、name、places、active）、thing（name、baseMeasure、sellMeasure、price）、thing-alt（thing 的明細：measure、factor、active）。
/// 應用程式 test-lk-doc：doc＋明細 line、log（獨立）、out＋明細 out-line；事件 lk-doc-post、轉換 lk-doc-to-out。
/// 欄位標籤等於欄位代號、模組名稱等於模組代號，方便測試比對訊息。
/// </summary>
internal static class AppTestPackagesLookup
{
    public const string MasterId = "test-lk", DocId = "test-lk-doc", Conversion = "lk-doc-to-out", PostEvent = "lk-doc-post";
    public const string Measure = "master-lk-measure", Thing = "master-lk-thing", ThingAlt = "master-lk-thing-alt";
    public const string Doc = "lk-doc", Line = "lk-line", Log = "lk-log", Out = "lk-out", OutLine = "lk-out-line", Rate = "lk-rate";

    /// <summary>換算率的查表：依品項與單位查 thing-alt，品項的基準單位固定是 1。</summary>
    private static string FactorLookup => $$"""
        { "scale": 6, "lookup": { "module": "{{MasterId}}/thing-alt",
            "match": [ { "field": "{{MasterId}}/thing-alt.thing", "eq": "thing" }, { "field": "{{MasterId}}/thing-alt.measure", "eq": "measure" },
                       { "field": "{{MasterId}}/thing-alt.active", "const": true } ],
            "value": "{{MasterId}}/thing-alt.factor",
            "baseline": { "ref": "thing", "field": "{{MasterId}}/thing.baseMeasure", "value": 1, "on": "measure" } } }
        """;

    private static string Field(string code, string type, string config = "{}", string? options = null) =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options is null ? "" : $", \"options\": {options}")}} }""";

    private static string Module(string code, string key, string titleField, string fields, string extra = "") => $$"""
        { "code": "{{code}}", "key": "{{key}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}"{{extra}},
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{fields}} ] } ] }
        """;

    private static string Ref(string key, string? app = null, string extra = "") =>
        $$"""{ "refTarget": { "kind": "module", "key": "{{key}}"{{(app is null ? "" : $", \"app\": \"{app}\"")}} }{{extra}} }""";

    private static string Options(params string[] codes) =>
        "[ " + string.Join(", ", codes.Select(c => $$"""{ "code": "{{c}}", "label": { "zh-TW": "{{c}}" }, "color": null }""")) + " ]";

    /// <summary>$self 查表：候選來自本品項自己的換算列。except 時改成「扣掉換算列的單位」。</summary>
    private static string SelfLookup(bool except) => $$"""
        { "module": "thing-alt",
          "match": [ { "field": "thing-alt.thing", "eq": "$self" }{{(except ? "" : """, { "field": "thing-alt.active", "const": true }""")}} ],
          "candidates": "thing-alt.measure", "activeField": "measure.active"{{(except ? ", \"except\": true" : ", \"baseline\": { \"field\": \"baseMeasure\" }")}} }
        """;

    private static string LineMeasure => $$"""
        { "refTarget": { "kind": "module", "key": "measure", "app": "{{MasterId}}" },
          "lookup": { "module": "{{MasterId}}/thing-alt",
            "match": [ { "field": "{{MasterId}}/thing-alt.thing", "eq": "thing" }, { "field": "{{MasterId}}/thing-alt.active", "const": true } ],
            "candidates": "{{MasterId}}/thing-alt.measure",
            "baseline": { "ref": "thing", "field": "{{MasterId}}/thing.baseMeasure" },
            "activeField": "{{MasterId}}/measure.active" },
          "defaultChain": [ { "ref": "thing", "field": "{{MasterId}}/thing.sellMeasure" }, { "ref": "thing", "field": "{{MasterId}}/thing.baseMeasure" } ] }
        """;

    private static string ViaMeasure(string extra = "") =>
        $$""" "scaleFrom": { "via": ["measure"], "field": "{{MasterId}}/measure.places"{{extra}} }""";

    public static string Master(int formatVersion = 19, string version = "1.0.0") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{MasterId}}", "kind": "master", "version": "{{version}}", "name": { "zh-TW": "查表主檔（測試）" } },
          "groups": [],
          "modules": [
            {{Module("measure", Measure, "name", string.Join(", ",
                Field("code", "text", """{ "required": true }"""),
                Field("name", "text", """{ "required": true }"""),
                Field("places", "integer", """{ "required": true, "defaultValue": 0, "lockWhenReferenced": true }"""),
                Field("parentMeasure", "reference", Ref("measure")),
                Field("active", "boolean", """{ "defaultValue": true }""")), ", \"extensible\": true")}},
            {{Module("thing", Thing, "name", string.Join(", ",
                Field("name", "text", """{ "required": true }"""),
                Field("baseMeasure", "reference", Ref("measure", extra: $$""", "required": true, "lockWhenReferenced": ["{{DocId}}/log.thing"], "lookup": {{SelfLookup(true)}}""")),
                Field("sellMeasure", "reference", Ref("measure", extra: $$""", "lookup": {{SelfLookup(false)}}""")),
                Field("price", "currency", """{ "scale": 0 }""")), ", \"extensible\": true")}},
            {{Module("thing-alt", ThingAlt, "note", string.Join(", ",
                Field("thing", "reference", Ref("thing", extra: """, "relation": "detail" """)),
                Field("measure", "reference", Ref("measure", extra: """, "required": true""")),
                Field("factor", "decimal", """{ "scale": 6, "required": true }"""),
                Field("active", "boolean", """{ "defaultValue": true }"""),
                Field("note", "text")))}}
          ],
          "checks": [
            { "code": "lk-measure-code-unique", "name": { "zh-TW": "代碼唯一" }, "active": true, "module": "measure",
              "groupBy": ["measure.code"], "function": "count", "assert": { "op": "lte", "limit": { "const": 1 } },
              "message": { "zh-TW": "代碼已經有了" } }
          ],
          "seedRecords": [
            { "module": "measure", "values": { "code": "A", "name": "甲", "places": 0, "active": true } },
            { "module": "measure", "values": { "code": "B", "name": "乙", "places": 3, "active": true } }
          ]
        }
        """;

    private static string M(string module) => Ref(module, MasterId);

    public static string DocApp(int formatVersion = 19, string version = "1.0.0")
    {
        var status = Field("status", "enum", """{ "defaultValue": "opt_draft", "required": true }""", Options("draft", "posted", "cancelled"));
        var doc = Module("doc", Doc, "no", string.Join(", ",
            Field("no", "text", """{ "required": true }"""),
            Field("docDate", "date"),
            status,
            Field("places", "integer"),
            Field("total", "rollup", """{ "rollup": { "sourceField": "line.doc", "function": "sum", "aggregateField": "line.amt" }, "scale": 1, "scaleFrom": { "field": "places" } }""")));
        var line = Module("line", Line, "note", string.Join(", ",
            Field("doc", "reference", Ref("doc", extra: """, "relation": "detail" """)),
            Field("thing", "reference", Ref("thing", MasterId,
                $$""", "fill": { "mode": "default", "map": [ { "from": "{{MasterId}}/thing.price", "to": "price" } ] }""")),
            Field("measure", "reference", LineMeasure),
            Field("factor", "decimal", FactorLookup.Replace("\"scale\": 6,", "\"scale\": 6, \"readOnly\": true,")),
            Field("qty", "decimal", $$"""{ "scale": 3, {{ViaMeasure()}} }"""),
            Field("baseQty", "formula", $$"""{ "formula": "ROUND({qty} * {factor}, 3)", "resultType": "number", "scale": 3, "scaleFrom": { "via": ["thing", "{{MasterId}}/thing.baseMeasure"], "field": "{{MasterId}}/measure.places", "reject": true } }"""),
            Field("half", "formula", $$"""{ "formula": "{qty} / 2", "resultType": "number", "scale": 3, {{ViaMeasure()}} }"""),
            Field("amt", "decimal", """{ "scale": 1 }"""),
            Field("price2", "currency", """{ "scale": 2, "scaleFrom": { "field": "$parent.places" } }"""),
            Field("price2x", "formula", """{ "formula": "{price2} * 1", "resultType": "number", "scale": 2, "scaleFrom": { "field": "$parent.places" } }"""),
            Field("price", "currency", """{ "scale": 0, "perUnitOf": "factor" }"""),
            Field("note", "text")));
        var log = Module("log", Log, "docNo", string.Join(", ",
            Field("thing", "reference", M("thing")),
            Field("measure", "reference", M("measure")),
            Field("qty", "decimal", """{ "scale": 3 }"""),
            Field("docNo", "text"),
            Field("docDate", "date"),
            Field("factor", "decimal", FactorLookup),
            Field("places2", "integer"),
            Field("qty2", "decimal", """{ "scale": 3, "scaleFrom": { "field": "places2" } }""")));
        var rate = Module("rate", Rate, "note", string.Join(", ",
            Field("thing", "reference", M("thing")),
            Field("from", "date"),
            Field("factor", "decimal", """{ "scale": 6 }"""),
            Field("note", "text")));
        var outDoc = Module("out", Out, "no", string.Join(", ",
            Field("no", "text"),
            Field("fromDoc", "reference", Ref("doc", extra: """, "readOnly": true""")),
            Field("status", "enum", """{ "defaultValue": "opt_draft", "required": true }""", Options("draft", "posted"))));
        var outLine = Module("out-line", OutLine, "note", string.Join(", ",
            Field("out", "reference", Ref("out", extra: """, "relation": "detail" """)),
            Field("sourceLine", "reference", Ref("line", extra: """, "readOnly": true, "relation": "lineTrace", "derive": [ { "from": "line.measure", "to": "out-line.measure" }, { "from": "line.factor", "to": "out-line.factor" } ] """)),
            Field("thing", "reference", M("thing")),
            Field("measure", "reference", M("measure")),
            Field("factor", "decimal", FactorLookup),
            Field("qty", "decimal", """{ "scale": 3 }"""),
            Field("note", "text")));
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{DocId}}", "version": "{{version}}", "name": { "zh-TW": "查表單據（測試）" },
            "requires": { "apps": [], "entities": [], "masters": [ { "id": "{{MasterId}}", "modules": ["measure", "thing", "thing-alt"] } ] } },
          "groups": [],
          "modules": [ {{doc}}, {{line}}, {{log}}, {{outDoc}}, {{outLine}}, {{rate}} ],
          "workflows": [
            { "module": "doc", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "posted" }, { "option": "cancelled", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "draft", "to": "posted", "groups": [] }, { "from": "posted", "to": "cancelled", "groups": [] } ] } ],
          "events": [
            { "code": "{{PostEvent}}", "name": { "zh-TW": "過帳" }, "active": true, "source": "doc",
              "trigger": { "on": "transition", "from": ["draft"], "to": "posted" },
              "effects": [ { "code": "post", "kind": "create", "target": "log", "each": "line", "set": [
                { "to": "log.thing", "from": { "side": "line", "field": "line.thing" } },
                { "to": "log.measure", "from": { "side": "line", "field": "line.measure" } },
                { "to": "log.qty", "from": { "side": "line", "field": "line.qty" } },
                { "to": "log.docNo", "from": { "side": "header", "field": "doc.no" } },
                { "to": "log.factor", "from": { "side": "line", "field": "line.qty" } } ] } ] } ],
          "conversions": [
            { "code": "{{Conversion}}", "name": { "zh-TW": "單據轉出單" }, "active": true,
              "source": "doc", "target": "out", "sourceStates": ["posted"],
              "header": { "sourceField": "out.fromDoc", "copy": [ { "from": "doc.no", "to": "out.no" } ] },
              "lines": { "sourceModule": "line", "targetModule": "out-line", "sourceLineField": "out-line.sourceLine",
                         "quantity": { "from": "line.qty", "to": "out-line.qty" },
                         "copy": [ { "from": "line.thing", "to": "out-line.thing" }, { "from": "line.measure", "to": "out-line.measure" }, { "from": "line.factor", "to": "out-line.factor" } ] } } ]
        }
        """;
    }

    /// <summary>以 JSON 節點改套件（造各種變體與壞套件）。</summary>
    public static JsonObject Node(string package) => JsonNode.Parse(package)!.AsObject();

    public static JsonObject FieldOf(JsonObject package, string module, string field) =>
        package["modules"]!.AsArray().Single(m => (string)m!["code"]! == module)!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string)f!["code"]! == field)!.AsObject();

    public static async Task<HttpResponseMessage> ImportAsync(HttpClient admin, string json) =>
        await admin.PostAsync($"{Base}/apps/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    public static async Task ImportOkAsync(HttpClient admin, string json)
    {
        var res = await ImportAsync(admin, json);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    public static async Task<HttpResponseMessage> OpenAsync(HttpClient admin, string id) =>
        await System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(admin, $"{Base}/apps/packages/{id}/open",
            new { groupMap = new Dictionary<string, object>() });

    /// <summary>匯入並開啟兩份（主檔隨應用程式自動開啟）。</summary>
    public static async Task ImportBothAsync(HttpClient admin, string? master = null, string? doc = null)
    {
        await ImportOkAsync(admin, master ?? Master());
        await ImportOkAsync(admin, doc ?? DocApp());
        var res = await OpenAsync(admin, DocId);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }
}
