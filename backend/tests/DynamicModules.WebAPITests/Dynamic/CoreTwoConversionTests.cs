using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c3 K-11 轉換明細條件 anyOf＋onEmpty（s3c 設計 §10、T-K12）。會計的訂單轉發票在 s3c4、生產的訂單轉工令與庫存的採購轉進貨在後續段，
/// 先以測試套件證明：訂單 4 列（依訂購量、依出貨量實物、服務、無品項）→ 轉發票只帶 3 列（依出貨量那列不帶）。
/// </summary>
public class CoreTwoConversionTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-c2v";
    private const string Code = "c2v-so-to-bill";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public CoreTwoConversionTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}", string options = "") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options == "" ? "" : $", \"options\": [{options}]")}} }""";

    private static string Options(params string[] codes) => string.Join(", ", codes.Select(c => $$"""{ "code": "{{c}}", "label": { "zh-TW": "{{c}}" } }"""));

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "c2v-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    private const string DefaultAnyOf = """
        [ { "field": "soline.policy", "in": ["by_order"] },
          { "via": "soline.item", "field": "item.kind", "in": ["service"], "onEmpty": "match" } ]
        """;

    public static string Package(int formatVersion = 32, string anyOf = DefaultAnyOf) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心二轉換（測試）" } },
          "groups": [],
          "modules": [
            {{Module("item", "name", Field("name", "text"), Field("kind", "enum", "{}", Options("goods", "service")))}},
            {{Module("so", "no", Field("no", "text"), Field("status", "enum", """{ "required": true, "defaultValue": "opt_open" }""", Options("open", "closed")))}},
            {{Module("soline", "memo", Field("so", "reference", """{ "refTarget": { "kind": "module", "key": "so" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("item", "reference", """{ "refTarget": { "kind": "module", "key": "item" } }"""),
                Field("policy", "enum", "{}", Options("by_order", "by_ship")), Field("qty", "decimal", """{ "scale": 2 }"""))}},
            {{Module("bill", "no", Field("no", "text"), Field("so", "reference", """{ "refTarget": { "kind": "module", "key": "so" }, "readOnly": true }"""))}},
            {{Module("billine", "memo", Field("bill", "reference", """{ "refTarget": { "kind": "module", "key": "bill" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("src", "reference", """{ "refTarget": { "kind": "module", "key": "soline" }, "relation": "lineTrace", "readOnly": true }"""),
                Field("qty", "decimal", """{ "scale": 2 }"""))}}
          ],
          "workflows": [
            { "module": "so", "statusField": "status", "initial": "open",
              "states": [ { "option": "open" }, { "option": "closed", "readOnly": true } ],
              "transitions": [ { "from": "open", "to": "closed", "groups": [] } ] }
          ],
          "conversions": [
            { "code": "{{Code}}", "name": { "zh-TW": "訂單轉帳單" }, "active": true, "source": "so", "target": "bill", "sourceStates": ["open"],
              "header": { "sourceField": "bill.so", "copy": [] },
              "lines": { "sourceModule": "soline", "targetModule": "billine", "sourceLineField": "billine.src",
                "quantity": { "from": "soline.qty", "to": "billine.qty" }, "copy": [ { "from": "soline.memo", "to": "billine.memo" } ],
                "anyOf": {{anyOf}} } }
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private readonly Dictionary<string, JsonElement> _schemas = [];

    private async Task<JsonElement> FieldOf(string module, string code)
    {
        if (!_schemas.TryGetValue(module, out var s)) _schemas[module] = s = await JsonOf(await _admin.GetAsync($"{Base}/modules/c2v-{module}"));
        return s.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == code);
    }

    private async Task<string> Key(string module, string code) => (await FieldOf(module, code)).GetProperty("key").GetString()!;

    private async Task<string> Opt(string module, string field, string option) =>
        (await FieldOf(module, field)).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == option).GetProperty("value").GetString()!;

    private async Task<long> Create(string module, Dictionary<string, object> values, params Dictionary<string, object>[] lines)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c2v-{module}/records", new
        {
            values,
            details = lines.Length == 0 ? null : new Dictionary<string, object[]> { ["c2v-soline"] = lines.Select(l => (object)new { values = l }).ToArray() }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    [Fact]
    public async Task T_K12_AnyOf_with_onEmpty_match_converts_three_of_four_lines()
    {
        var imported = await Import(Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var goods = await Create("item", new() { [await Key("item", "name")] = "螺絲", [await Key("item", "kind")] = await Opt("item", "kind", "goods") });
        var service = await Create("item", new() { [await Key("item", "name")] = "安裝", [await Key("item", "kind")] = await Opt("item", "kind", "service") });
        var (memo, item, policy, qty) = (await Key("soline", "memo"), await Key("soline", "item"), await Key("soline", "policy"), await Key("soline", "qty"));
        var by_order = await Opt("soline", "policy", "by_order");
        var by_ship = await Opt("soline", "policy", "by_ship");
        var so = await Create("so", new() { [await Key("so", "no")] = "SO1" },
            new() { [memo] = "依訂購量", [item] = goods, [policy] = by_order, [qty] = 2 },
            new() { [memo] = "依出貨量", [item] = goods, [policy] = by_ship, [qty] = 3 },
            new() { [memo] = "服務", [item] = service, [policy] = by_ship, [qty] = 1 },
            new() { [memo] = "無品項", [qty] = 4 });

        var conversions = await JsonOf(await _admin.GetAsync($"{Base}/records/{so}/conversions"));
        var lines = conversions.EnumerateArray().Single(c => c.GetProperty("key").GetString() == Code).GetProperty("lines").EnumerateArray().ToList();
        lines.Should().HaveCount(3, "依出貨量的實物列不帶");

        var convertible = lines.Select(l => new { sourceLineId = l.GetProperty("lineId").GetInt64(), quantity = l.GetProperty("remaining").GetDecimal() }).ToArray();
        var res = await _admin.PostAsJsonAsync($"{Base}/records/{so}/conversions/{Code}/convert", new { lines = convertible });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());

        // 不符合的那列硬送 → 400
        var all = await JsonOf(await _admin.GetAsync($"{Base}/records/{so}"));
        var excluded = all.GetProperty("details").GetProperty("c2v-soline").EnumerateArray().Select(r => r.GetProperty("id").GetInt64())
            .Except(convertible.Select(c => c.sourceLineId)).Single();
        var bad = await _admin.PostAsJsonAsync($"{Base}/records/{so}/conversions/{Code}/convert", new { lines = new[] { new { sourceLineId = excluded, quantity = 1m } } });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, await bad.Content.ReadAsStringAsync());

        // 匯出往返保留 anyOf 與 onEmpty
        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        var anyOf = exported["conversions"]!.AsArray().Single(c => (string?)c!["code"] == Code)!["lines"]!["anyOf"]!.AsArray();
        anyOf.Should().HaveCount(2);
        ((string?)anyOf[1]!["onEmpty"]).Should().Be("match");
        anyOf[0]!["onEmpty"].Should().BeNull();

        // 設計器存檔不帶 anyOf（編輯器沒有這個畫面）：保留原值
        var saved = JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/conversions/{Code}"))).GetRawText())!.AsObject();
        var kept = saved["definition"]!["lines"]!["anyOf"]!.ToJsonString();
        saved.Remove("id");
        saved["definition"]!["lines"]!.AsObject().Remove("anyOf");
        var put = await _admin.PutAsJsonAsync($"{Base}/conversions/{Code}", saved);
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/conversions/{Code}"))).GetRawText())!["definition"]!["lines"]!["anyOf"]!
            .ToJsonString().Should().Be(kept);
    }

    /// <summary>修正輪必修 2：明確送出的 anyOf 至少一條；空陣列不能被當成未設定而放行所有列。套件匯入與設計器存檔都拒絕。</summary>
    [Fact]
    public async Task Empty_anyOf_is_rejected_by_package_and_designer()
    {
        var rejected = await Import(Package(anyOf: "[]"));
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await rejected.Content.ReadAsStringAsync()).Should().Contain("lines.anyOf");

        (await Import(Package())).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var saved = JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/conversions/{Code}"))).GetRawText())!.AsObject();
        saved.Remove("id");
        saved["definition"]!["lines"]!["anyOf"] = new JsonArray();
        var put = await _admin.PutAsJsonAsync($"{Base}/conversions/{Code}", saved);
        put.StatusCode.Should().Be(HttpStatusCode.BadRequest, await put.Content.ReadAsStringAsync());
        (await put.Content.ReadAsStringAsync()).Should().Contain("definition.lines.anyOf");
    }

    [Fact]
    public async Task AnyOf_and_onEmpty_need_format_32()
    {
        var res = await Import(Package(formatVersion: 31));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("32");
    }
}
