using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using L = DynamicModules.WebAPITests.Dynamic.AppTestPackagesLookup;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>每單位價格 perUnitOf（s2g1 C-03）。X 價 480、基準甲；乙＝24、丙＝12，預設選乙。</summary>
[Trait("Category", "Postgres")]
public class PerUnitPriceTests : PartnerEventTestKit
{
    private long _a, _b, _c, _x, _y;

    private async Task SetupAsync(string? doc = null)
    {
        await L.ImportBothAsync(Admin, doc: doc);
        var name = await KeyAsync(L.Measure, "name");
        _a = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "甲").Id;
        _b = Rows(L.Measure).Single(r => r.Values.GetProperty(name).GetString() == "乙").Id;
        _c = await CreateAsync(L.Measure, new() { ["code"] = "C", ["name"] = "丙", ["places"] = 0 });
        _x = await ThingAsync("X", 480);
        _y = await ThingAsync("Y", 960);
    }

    private Task<long> ThingAsync(string name, int price) => CreateAsync(L.Thing,
        new() { ["name"] = name, ["baseMeasure"] = _a, ["sellMeasure"] = _b, ["price"] = price },
        new() { [L.ThingAlt] = [new() { ["measure"] = _b, ["factor"] = 24, ["active"] = true }, new() { ["measure"] = _c, ["factor"] = 12, ["active"] = true }] });

    private async Task<Dictionary<string, object?>> ValuesAsync(string module, Dictionary<string, object?> byLabel)
    {
        var f = await FieldsByLabel(Admin, module);
        return byLabel.ToDictionary(kv => f[kv.Key], kv => kv.Value);
    }

    private async Task<long> NewDocAsync(Dictionary<string, object?> line)
    {
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{L.Doc}/records", new
        {
            values = await ValuesAsync(L.Doc, new() { ["no"] = "D1" }),
            details = new Dictionary<string, object> { [L.Line] = new[] { new { values = await ValuesAsync(L.Line, line) } } }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task SaveLineAsync(long id, Dictionary<string, object?> line)
    {
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        var res = await Admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values = await ValuesAsync(L.Line, line) } }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<decimal> PriceAsync() => Rows(L.Line)[0].Values.GetProperty(await KeyAsync(L.Line, "price")).GetDecimal();

    [Fact]
    public async Task ChangeMeasure_PriceScaled()
    {
        await SetupAsync();
        var id = await NewDocAsync(new() { ["thing"] = _x });
        (await PriceAsync()).Should().Be(480);
        await SaveLineAsync(id, new() { ["measure"] = _c });
        (await PriceAsync()).Should().Be(240);
        await SaveLineAsync(id, new() { ["measure"] = _a });
        (await PriceAsync()).Should().Be(20);
    }

    /// <summary>手改回原本的單價（值和保存值相同）要靠 manualKeys 表達，換單位時不換算（B2）。</summary>
    [Fact]
    public async Task ManualPriceEqualToStored_WithManualKeys_Kept()
    {
        await SetupAsync();
        var id = await NewDocAsync(new() { ["thing"] = _x });
        var record = await RecordAsync(id);
        var row = record.GetProperty("details").GetProperty(L.Line)[0];
        var price = await KeyAsync(L.Line, "price");
        var values = await ValuesAsync(L.Line, new() { ["measure"] = _a, ["price"] = 480 });

        var preview = await Admin.PostAsJsonAsync($"{Base}/modules/{L.Line}/rows/preview", new
        {
            values, previous = row.GetProperty("values"), headerValues = new Dictionary<string, object>(),
            recordId = row.GetProperty("id").GetInt64(), manualKeys = new[] { price }
        });
        (await JsonOf(preview)).GetProperty("patch").TryGetProperty(price, out _).Should().BeFalse();

        var res = await Admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object>
            {
                [L.Line] = new[] { new { id = row.GetProperty("id").GetInt64(), rowVersion = row.GetProperty("rowVersion").GetString(),
                    values, manualKeys = new[] { price } } }
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await PriceAsync()).Should().Be(480);
    }

    [Fact]
    public async Task ChangeMeasureAndPriceSameRequest_KeepsTyped()
    {
        await SetupAsync();
        var id = await NewDocAsync(new() { ["thing"] = _x });
        await SaveLineAsync(id, new() { ["measure"] = _c, ["price"] = 250 });
        (await PriceAsync()).Should().Be(250);
    }

    [Fact]
    public async Task ChangeThing_PriceRefilledNotScaled()
    {
        await SetupAsync();
        var id = await NewDocAsync(new() { ["thing"] = _x, ["measure"] = _b });
        await SaveLineAsync(id, new() { ["thing"] = _y });
        (await PriceAsync()).Should().Be(960);
    }

    [Theory]
    [InlineData(null, 240)]
    [InlineData(300, 300)]
    public async Task NewRow_NonDefaultMeasure_PriceConvertedUnlessTyped(int? typed, int expected)
    {
        await SetupAsync();
        var line = new Dictionary<string, object?> { ["thing"] = _x, ["measure"] = _c };
        if (typed is { } price) line["price"] = price;
        await NewDocAsync(line);
        (await PriceAsync()).Should().Be(expected);
    }

    [Theory]
    [InlineData(100, false, 50)]
    [InlineData(100, true, 200)]
    [InlineData(7, false, 4)]
    public async Task Rounding_ToPriceScale(int start, bool fromSmaller, int expected)
    {
        await SetupAsync();
        var id = await NewDocAsync(new() { ["thing"] = _x, ["measure"] = fromSmaller ? _c : _b, ["price"] = start });
        await SaveLineAsync(id, new() { ["measure"] = fromSmaller ? _b : _c });
        (await PriceAsync()).Should().Be(expected);
    }

    [Fact]
    public async Task NoChainDefault_NewRowNotConverted()
    {
        var doc = L.Node(L.DocApp());
        L.FieldOf(doc, "line", "measure")["config"]!.AsObject().Remove("defaultChain");
        await SetupAsync(doc.ToJsonString());
        await NewDocAsync(new() { ["thing"] = _x, ["measure"] = _c });
        (await PriceAsync()).Should().Be(480);
    }

    private async Task PackageRejectedAsync(Action<JsonObject> change, string message)
    {
        var doc = L.Node(L.DocApp());
        change(doc);
        await L.ImportOkAsync(Admin, L.Master());
        (await RejectedAsync(doc.ToJsonString())).Should().Contain(message);
    }

    [Theory]
    [InlineData("note")]
    [InlineData("qty")]
    public Task Package_PerUnitOfNotRatio_Rejected(string target) => PackageRejectedAsync(
        d => L.FieldOf(d, "line", "price")["config"]!["perUnitOf"] = target, "查表取值且設定基準欄位");

    [Fact]
    public Task Package_RatioWithoutBaselineOn_Rejected() => PackageRejectedAsync(
        d => L.FieldOf(d, "line", "factor")["config"]!["lookup"]!.AsObject().Remove("baseline"), "查表取值且設定基準欄位");

    [Fact]
    public async Task Format18_WithPerUnitOf_Rejected() =>
        (await RejectedAsync(L.DocApp(18))).Should().Contain("config.perUnitOf");

    [Fact]
    public async Task Designer_ChangePerUnitOf_400_OmitKeeps()
    {
        await L.ImportBothAsync(Admin);
        var block = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{L.Line}"))).GetProperty("blocks")[0];
        var field = block.GetProperty("fields").EnumerateArray().Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "price");
        Task<HttpResponseMessage> Save(JsonNode config) => Admin.PutAsJsonAsync($"{Base}/fields/{field.GetProperty("id").GetInt64()}", new
        {
            blockId = block.GetProperty("id").GetInt64(), type = field.GetProperty("type"), label = field.GetProperty("label"), config
        });
        var changed = JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
        changed["perUnitOfFieldId"] = changed["perUnitOfFieldId"]!.GetValue<long>() + 1;
        var rejected = await Save(changed);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, await rejected.Content.ReadAsStringAsync());
        var omitted = JsonNode.Parse(field.GetProperty("config").GetRawText())!.AsObject();
        omitted.Remove("perUnitOfFieldId");
        var kept = await Save(omitted);
        kept.StatusCode.Should().Be(HttpStatusCode.OK, await kept.Content.ReadAsStringAsync());
        (await JsonOf(kept)).GetProperty("config").GetProperty("perUnitOfFieldId").ValueKind.Should().Be(JsonValueKind.Number);
    }

    [Fact]
    public async Task ImportExport_RoundTrip()
    {
        await L.ImportBothAsync(Admin);
        var res = await Admin.GetAsync($"{Apps}/{L.DocId}/export");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        ((string?)L.FieldOf(JsonNode.Parse(body)!.AsObject(), "line", "price")["config"]!["perUnitOf"]).Should().Be("factor");
    }
}
