using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建進銷存的 pb1 改動（D-18）實際走一遍主檔符號路徑（明細條件經 <c>po-line.item</c> 看 <c>item/item.itemType</c>）：
/// 開啟後只轉實物列、進貨明細顯示來源明細；匯出把條件與追溯欄位寫回套件符號；升級預覽比得到條件改動，沒改就沒有假差異。
/// </summary>
public class Pb1InventoryPackageTests : IDisposable
{
    private const string ConversionCode = "inv-po-to-receipt";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public Pb1InventoryPackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static JsonNode Conversion(JsonNode package) =>
        package["conversions"]!.AsArray().Single(c => (string?)c!["code"] == ConversionCode)!;

    [Fact]
    public async Task Open_ConvertsOnlyGoodsLines_AndShowsTheSourceLine()
    {
        var rig = await OpenAsync(_admin);
        var supplier = await rig.SupplierAsync("鑫盛鋼鐵");
        var goods = await rig.ItemAsync("鋼板");
        var service = await ApiTestKit.ItemAsync(_admin, "安裝服務", price: 500, cost: 300, unit: "式", type: "服務");
        var h = await rig.F("po");
        var l = await rig.F("po-line");
        var draft = await PostOk(_admin, $"{Base}/modules/{rig.Key("po")}/records", new
        {
            values = new Dictionary<string, object> { [h["供應商"]] = supplier, [h["預定入庫倉"]] = await rig.WarehouseAsync("WH-A", "主倉") },
            details = new Dictionary<string, object[]>
            {
                [rig.Key("po-line")] =
                [
                    new { values = new Dictionary<string, object> { [l["品項"]] = goods, [l["數量"]] = 5 } },
                    new { values = new Dictionary<string, object> { [l["品項"]] = service, [l["數量"]] = 1 } }
                ]
            }
        });
        var po = await rig.ConfirmPoAsync(_app.AsUser(Buyer), await rig.GetAsync(Id(draft)), _app.AsUser(Manager), Manager);
        var rows = po.GetProperty("details").GetProperty(rig.Key("po-line")).EnumerateArray().OrderBy(Id).ToList();

        var url = $"{Base}/records/{Id(po)}/conversions";
        var listed = (await JsonOf(await _admin.GetAsync(url))).EnumerateArray().Single(c => c.GetProperty("key").GetString() == ConversionCode);
        listed.GetProperty("lines").EnumerateArray().Select(x => x.GetProperty("lineId").GetInt64()).Should().Equal(Id(rows[0]));

        var receipt = await PostOk(_admin, $"{url}/{ConversionCode}/convert", new { lines = new[] { new { sourceLineId = Id(rows[0]), quantity = 5 } } });
        var full = await rig.GetAsync(Id(receipt));
        var line = full.GetProperty("details").GetProperty(rig.Key("receipt-line"))[0];
        var trace = (await rig.F("receipt-line"))["來源明細"];
        Ref(line, trace).Should().Be(Id(rows[0]));
        line.GetProperty("references").GetProperty(trace).GetProperty("title").GetString()
            .Should().Be($"{Str(po, h["採購單號"])} #1 · 鋼板");
    }

    [Fact]
    public async Task Export_WritesTheMasterWhereAndLineTraceBack()
    {
        await OpenAsync(_admin);

        var res = await _admin.GetAsync($"{Apps}/inventory/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var package = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;

        Conversion(package)["lines"]!["where"]!.ToJsonString()
            .Should().Be("""{"via":"po-line.item","field":"item/item.itemType","in":["goods"]}""");
        Conversion(package)["lines"]!["sourceLineField"]!.GetValue<string>().Should().Be("receipt-line.sourceLine");
        var field = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "receipt-line")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "sourceLine")!;
        field["type"]!.GetValue<string>().Should().Be("reference");
        field["config"]!["relation"]!.GetValue<string>().Should().Be("lineTrace");
        field["config"]!["refTarget"]!["key"]!.GetValue<string>().Should().Be("po-line");
        var cancelled = package["workflows"]!.AsArray().Where(w => w!["states"]!.AsArray().Any(s => (bool?)s!["cancelled"] == true))
            .Select(w => (string)w!["module"]!);
        cancelled.Should().BeEquivalentTo("po", "receipt", "shipment", "adjust");
    }

    /// <summary>
    /// 把開啟中的進銷存倒回舊一版（版號與基準），回升級預覽的項目。<paramref name="oldWhere"/> 為 false 時內容一樣、只差版號；
    /// 為 true 時舊版的採購轉進貨沒有明細條件（資料庫與基準一起拿掉），模擬 1.4.0。
    /// </summary>
    private async Task<List<JsonElement>> PreviewFromOlderAsync(bool oldWhere)
    {
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var app = db.Set<App>().Single(a => a.Key == "inventory");
            app.PackageVersion = "1.0.0";
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == app.Id);
            var node = JsonNode.Parse(baseline.PackageJson)!;
            node["manifest"]!["version"] = "1.0.0";
            if (oldWhere)
            {
                Conversion(node)["lines"]!.AsObject().Remove("where").Should().BeTrue();
                var stored = db.Set<Conversion>().Single(c => c.Key == ConversionCode);
                stored.Definition = stored.Definition with { Lines = stored.Definition.Lines! with { Where = null } };
            }
            baseline.PackageJson = node.ToJsonString();
            db.SaveForTests();
        }
        var res = await _admin.PostAsJsonAsync($"{Apps}/inventory/upgrade/preview", new { });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return [.. JsonDocument.Parse(body).RootElement.GetProperty("items").EnumerateArray()];
    }

    [Fact]
    public async Task UpgradePreview_SameContent_HasNoFalseDifference()
    {
        await OpenAsync(_admin);

        (await PreviewFromOlderAsync(oldWhere: false)).Select(i => i.GetProperty("id").GetString()).Should().BeEmpty();
    }

    [Fact]
    public async Task UpgradePreview_WhereAdded_IsListed()
    {
        await OpenAsync(_admin);

        var item = (await PreviewFromOlderAsync(oldWhere: true)).Should().ContainSingle().Subject;

        item.GetProperty("id").GetString().Should().Be($"conversion:{ConversionCode}");
        item.GetProperty("category").GetString().Should().Be("newOnly");
        item.GetProperty("properties").EnumerateArray().Single(p => p.GetProperty("name").GetString() == "lines")
            .GetRawText().Should().Contain("item/item.itemType");
    }
}
