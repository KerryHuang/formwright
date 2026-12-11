using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c3 K-08 帶值鏈條件 when（s3c 設計 §10、T-K11）。會計（發票勾固定匯率改取訂單匯率）在 s3c4 才用，銷售外銷零稅率與庫存急件出貨倉在後續段，
/// 先以測試套件證明兩種條件：布林 eq（固定匯率）與下拉 in（類別），不成立時往下一層。
/// </summary>
public class CoreTwoChainTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-c2c";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public CoreTwoChainTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}", string options = "") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}}{{(options == "" ? "" : $", \"options\": [{options}]")}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "c2c-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    public static string Package(int formatVersion = 31) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心二帶值（測試）" } },
          "groups": [],
          "modules": [
            {{Module("ord", "no", Field("no", "text"), Field("rate", "decimal", """{ "scale": 4 }"""))}},
            {{Module("rates", "code", Field("code", "text"), Field("rate", "decimal", """{ "scale": 4 }"""))}},
            {{Module("inv", "no", Field("no", "text"),
                Field("order", "reference", """{ "refTarget": { "kind": "module", "key": "ord" } }"""),
                Field("src", "reference", """{ "refTarget": { "kind": "module", "key": "rates" } }"""),
                Field("fixed", "boolean"),
                Field("kind", "enum", "{}", """{ "code": "a", "label": { "zh-TW": "a" } }, { "code": "b", "label": { "zh-TW": "b" } }"""),
                Field("rate", "decimal", """{ "scale": 4, "defaultChain": [ { "ref": "order", "field": "ord.rate", "when": { "field": "fixed", "eq": true } }, { "ref": "src", "field": "rates.rate" } ] }"""),
                Field("kindRate", "decimal", """{ "scale": 4, "defaultChain": [ { "ref": "order", "field": "ord.rate", "when": { "field": "kind", "in": ["b"] } } ] }"""),
                Field("notFixedRate", "decimal", """{ "scale": 4, "defaultChain": [ { "ref": "order", "field": "ord.rate", "when": { "field": "fixed", "eq": false } }, { "ref": "src", "field": "rates.rate" } ] }"""))}}
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

    private readonly Dictionary<string, JsonElement> _schemas = [];

    private async Task<JsonElement> FieldOf(string module, string code)
    {
        if (!_schemas.TryGetValue(module, out var s)) _schemas[module] = s = await JsonOf(await _admin.GetAsync($"{Base}/modules/c2c-{module}"));
        return s.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == code);
    }

    private async Task<string> Key(string module, string code) => (await FieldOf(module, code)).GetProperty("key").GetString()!;

    private async Task<JsonElement> Create(string module, Dictionary<string, object> values)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c2c-{module}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static decimal? Num(JsonElement record, string key) =>
        record.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    [Fact]
    public async Task T_K11_Chain_when_picks_the_order_rate_only_when_the_condition_holds()
    {
        (await Import(Package())).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() })).StatusCode.Should().Be(HttpStatusCode.Created);
        var order = (await Create("ord", new() { [await Key("ord", "no")] = "O1", [await Key("ord", "rate")] = 31.5m })).GetProperty("id").GetInt64();
        var daily = (await Create("rates", new() { [await Key("rates", "code")] = "D", [await Key("rates", "rate")] = 32.1m })).GetProperty("id").GetInt64();
        var kindB = (await FieldOf("inv", "kind")).GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "b").GetProperty("value").GetString()!;
        var kindA = (await FieldOf("inv", "kind")).GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "a").GetProperty("value").GetString()!;
        var (rate, kindRate) = (await Key("inv", "rate"), await Key("inv", "kindRate"));

        async Task<JsonElement> Invoice(bool fixedRate, string kind) => await Create("inv", new()
        {
            [await Key("inv", "no")] = "I", [await Key("inv", "order")] = order, [await Key("inv", "src")] = daily,
            [await Key("inv", "fixed")] = fixedRate, [await Key("inv", "kind")] = kind,
        });

        var fixedOne = await Invoice(true, kindB);
        Num(fixedOne, rate).Should().Be(31.5m, "勾固定匯率：取訂單匯率");
        Num(fixedOne, kindRate).Should().Be(31.5m, "下拉值在 in 內");
        var floating = await Invoice(false, kindA);
        Num(floating, rate).Should().Be(32.1m, "不勾：這一層不成立，往下一層取匯率表");
        Num(floating, kindRate).Should().BeNull("下拉值不在 in 內，沒有下一層");

        // 更新時改條件欄位也重算（沒手改過的帶入值）
        var updated = await _admin.PutAsJsonAsync($"{Base}/records/{floating.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object> { [await Key("inv", "fixed")] = true }, rowVersion = floating.GetProperty("rowVersion").GetString()
        });
        updated.StatusCode.Should().Be(HttpStatusCode.OK, await updated.Content.ReadAsStringAsync());
        Num(await JsonOf(updated), rate).Should().Be(31.5m);

        // 匯出往返保留 when
        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        var chain = exported["modules"]!.AsArray().Single(m => (string?)m!["code"] == "inv")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "rate")!["config"]!["defaultChain"]!.AsArray();
        ((string?)chain[0]!["when"]!["field"], chain[0]!["when"]!["eq"]!.GetValue<bool>()).Should().Be(("fixed", true));
        chain[1]!["when"].Should().BeNull();
    }

    /// <summary>
    /// 修正輪必修 3：eq 只和明確的布林值比。條件欄位未填（缺值或 null）時 eq:false 也不成立，往下一層；明確填 false 才套用這一層。
    /// </summary>
    [Fact]
    public async Task Chain_when_eq_false_does_not_hold_for_an_unfilled_boolean()
    {
        (await Import(Package())).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() })).StatusCode.Should().Be(HttpStatusCode.Created);
        var order = (await Create("ord", new() { [await Key("ord", "no")] = "O1", [await Key("ord", "rate")] = 31.5m })).GetProperty("id").GetInt64();
        var daily = (await Create("rates", new() { [await Key("rates", "code")] = "D", [await Key("rates", "rate")] = 32.1m })).GetProperty("id").GetInt64();
        var notFixedRate = await Key("inv", "notFixedRate");
        async Task<JsonElement> Invoice(Action<Dictionary<string, object?>> fixedValue)
        {
            var values = new Dictionary<string, object?> { [await Key("inv", "no")] = "I", [await Key("inv", "order")] = order, [await Key("inv", "src")] = daily };
            fixedValue(values);
            var res = await _admin.PostAsJsonAsync($"{Base}/modules/c2c-inv/records", new { values });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            return await JsonOf(res);
        }
        var fixedKey = await Key("inv", "fixed");
        Num(await Invoice(v => { }), notFixedRate).Should().Be(32.1m, "沒填固定匯率：eq:false 不成立，往下一層");
        Num(await Invoice(v => v[fixedKey] = null), notFixedRate).Should().Be(32.1m, "明確送 null：同樣不成立");
        Num(await Invoice(v => v[fixedKey] = false), notFixedRate).Should().Be(31.5m, "明確不勾：eq:false 成立");
        Num(await Invoice(v => v[fixedKey] = true), notFixedRate).Should().Be(32.1m, "勾選：不成立，往下一層");
    }

    [Fact]
    public async Task Chain_when_needs_format_31_and_a_boolean_or_dropdown_field()
    {
        var old = await Import(Package(formatVersion: 30));
        old.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await old.Content.ReadAsStringAsync()).Should().Contain("31");

        var bad = await Import(Package().Replace("""{ "field": "fixed", "eq": true }""", """{ "field": "no", "eq": true }"""));
        if (bad.StatusCode == HttpStatusCode.Created)
        {
            var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
            opened.IsSuccessStatusCode.Should().BeFalse("when 指向文字欄位：建欄規則擋下");
        }
        else bad.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
