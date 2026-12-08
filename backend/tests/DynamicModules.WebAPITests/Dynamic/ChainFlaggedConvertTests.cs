using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// tx1a §8.3、§8.5：帶值鏈的 flagged 與 onCreateOnly、帶出的參照照常觸發 fill、fill.map[].convert 換算。
/// 虛構情境：計量單位（是否基準單位、換算係數）與訂購單（參照單位，帶出基準單位，快照係數並換算）。
/// </summary>
[Trait("Category", "Postgres")]
public class ChainFlaggedConvertTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public ChainFlaggedConvertTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(string chain = """[ { "flagged": "unit.base" } ]""", int formatVersion = 23,
        string convert = """{ "multiply": "qty", "divide": "rate" }""") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "chain-conv", "version": "1.0.0", "name": { "zh-TW": "鏈與換算測試" } },
          "modules": [
            { "code": "unit", "key": "cc-unit", "name": { "zh-TW": "單位" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "base", "type": "boolean", "label": { "zh-TW": "base" }, "config": {} },
                { "code": "factor", "type": "decimal", "label": { "zh-TW": "factor" }, "config": { "scale": 4 } } ] } ] },
            { "code": "order", "key": "cc-order", "name": { "zh-TW": "訂購" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "rate" }, "config": { "scale": 2 } },
                { "code": "unit", "type": "reference", "label": { "zh-TW": "unit" },
                  "config": { "refTarget": { "kind": "module", "key": "unit" }, "defaultChain": {{chain}},
                    "fill": { "mode": "default", "map": [
                      { "from": "unit.factor", "to": "factor" },
                      { "from": "unit.factor", "to": "conv", "convert": {{convert}} } ] } } },
                { "code": "factor", "type": "decimal", "label": { "zh-TW": "factor" }, "config": { "scale": 4 } },
                { "code": "conv", "type": "decimal", "label": { "zh-TW": "conv" }, "config": { "scale": 2 } } ] } ] }
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task Open(string? package = null)
    {
        var imported = await Import(package ?? Package());
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/chain-conv/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private async Task<Dictionary<string, string>> Keys(string module)
    {
        var fields = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray());
        return fields.ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
    }

    private async Task<long> Unit(string name, bool? @base, decimal factor)
    {
        var k = await Keys("cc-unit");
        var values = new Dictionary<string, object?> { [k["name"]] = name, [k["factor"]] = factor };
        if (@base is { } b) values[k["base"]] = b;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/cc-unit/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> Order(long? unit, decimal? qty, decimal? rate)
    {
        var k = await Keys("cc-order");
        var values = new Dictionary<string, object?> { [k["name"]] = "o", [k["qty"]] = qty, [k["rate"]] = rate };
        if (unit is { } u) values[k["unit"]] = u;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/cc-order/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var id = (await JsonOf(res)).GetProperty("id").GetInt64();
        return (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
    }

    private async Task<decimal?> Num(JsonElement values, string label) =>
        values.TryGetProperty((await Keys("cc-order"))[label], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;

    private async Task<long?> Ref(JsonElement values, string label) =>
        values.TryGetProperty((await Keys("cc-order"))[label], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    // ---- 套件驗證 ----

    [Theory]
    [InlineData("""[ { "flagged": "unit.name" } ]""", "必須是布林欄位")]
    [InlineData("""[ { "flagged": "unit.base", "ref": "unit", "field": "unit.factor" } ]""", "只能寫 flagged")]
    [InlineData("""[ { "flagged": "" } ]""", "要寫目標模組的布林欄位")]
    [InlineData("""[ { "flagged": "unit.base", "onCreateOnly": "yes" } ]""", "onCreateOnly 要是布林")]
    public async Task Package_BadFlaggedChain_IsRejected(string chain, string message)
    {
        var res = await Import(Package(chain));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(message);
    }

    [Theory]
    [InlineData("""{ "multiply": "name" }""", "必須是數字欄位")]
    [InlineData("""{ "multiply": "$parent.qty" }""", "只能用在明細模組")]
    [InlineData("""{ }""", "至少要寫一個")]
    public async Task Package_BadConvert_IsRejected(string convert, string message)
    {
        var res = await Import(Package(convert: convert));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(message);
    }

    [Fact]
    public async Task Package_NewKeys_NeedFormat23()
    {
        var res = await Import(Package(formatVersion: 22));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    // ---- 執行：flagged ----

    [Fact]
    public async Task Flagged_SingleFlaggedUnit_IsDefault_AndFillRuns()
    {
        await Open();
        var baseUnit = await Unit("pcs", true, 1.5m);
        await Unit("box", false, 12m);
        var values = await Order(unit: null, qty: 3, rate: 4);

        (await Ref(values, "unit")).Should().Be(baseUnit);
        (await Num(values, "factor")).Should().Be(1.5m, "帶出的參照照常觸發 fill");
        (await Num(values, "conv")).Should().Be(1.13m, "1.5 × 3 ÷ 4 = 1.125，依目的欄位位數 2 位進位");
    }

    [Fact]
    public async Task Flagged_NoneOrMany_GivesNoDefault()
    {
        await Open();
        await Unit("a", true, 1);
        await Unit("b", true, 2);
        (await Ref(await Order(null, 1, 1), "unit")).Should().BeNull("兩筆都是基準單位，不猜");
    }

    [Fact]
    public async Task Flagged_ManualChoice_WinsOverChain()
    {
        await Open();
        await Unit("base", true, 1);
        var other = await Unit("other", false, 2);
        var values = await Order(other, 1, 1);
        (await Ref(values, "unit")).Should().Be(other);
        (await Num(values, "factor")).Should().Be(2m);
    }

    // ---- 執行：convert ----

    [Theory]
    [InlineData(3, 4, 7.5)]
    [InlineData(1, 3, 3.33)]
    public async Task Convert_MultiplyDivide_RoundsToDestinationScale(double qty, double rate, double expected)
    {
        await Open();
        var unit = await Unit("u", false, 10m);
        var values = await Order(unit, (decimal)qty, (decimal)rate);
        (await Num(values, "conv")).Should().Be((decimal)expected);
    }

    [Theory]
    [InlineData(3.0, 0.0)]
    [InlineData(3.0, null)]
    [InlineData(null, 4.0)]
    public async Task Convert_EmptyOrZeroFactor_FillsNothing(double? qty, double? rate)
    {
        await Open();
        var unit = await Unit("u", false, 10m);
        var values = await Order(unit, (decimal?)qty, (decimal?)rate);
        (await Num(values, "conv")).Should().BeNull();
        (await Num(values, "factor")).Should().Be(10m, "沒有 convert 的對應不受影響");
    }

    [Fact]
    public async Task Export_KeepsFlaggedOnCreateOnlyAndConvert()
    {
        await Open(Package("""[ { "flagged": "unit.base", "onCreateOnly": true } ]"""));
        var package = await JsonOf(await _admin.GetAsync($"{Apps}/chain-conv/export"));
        var cfg = package.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "order")
            .GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "reference").GetProperty("config");
        var link = cfg.GetProperty("defaultChain").EnumerateArray().Single();
        link.GetProperty("flagged").GetString().Should().Be("unit.base");
        link.GetProperty("onCreateOnly").GetBoolean().Should().BeTrue();
        cfg.GetProperty("fill").GetProperty("map").EnumerateArray().Last().GetProperty("convert").GetProperty("divide").GetString().Should().Be("rate");

        using var fresh = new TestApp();
        (await fresh.AsUser().PostAsync($"{Apps}/packages/import", new StringContent(package.GetRawText(), Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.Created);
    }
}
