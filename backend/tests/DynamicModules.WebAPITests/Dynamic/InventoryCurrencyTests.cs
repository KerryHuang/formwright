using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// txh：內建庫存套件的幣別與匯率（tax-currency 設計 §5.3、§6.5，T-CY8、T-CY9 的一部分、T-CY10 的一部分、T-CO3 只開庫存）。
/// 虛構情境：美元訂單轉出貨，出貨單依自己的出貨日期查匯率；只開庫存時手動出貨單有幣別、沒有稅別。
/// </summary>
[Trait("Category", "Postgres")]
public class InventoryCurrencyTests : TaxCurrencyKit
{
    private const string Shipment = "inv-shipment", ShipmentLine = "inv-shipment-line", Warehouse = "inv-warehouse";

    private async Task OpenInventoryAsync()
    {
        var res = await Admin.PostAsJsonAsync($"{Apps}/packages/inventory/open", InventoryRig.GroupMap);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    private async Task<long> NewWarehouse()
    {
        var f = await F(Warehouse);
        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{Warehouse}/records",
            new { values = new Dictionary<string, object> { [f["倉庫代號"]] = "WH-A", [f["名稱"]] = "主倉" } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    [Fact]
    public async Task OrderToShipment_KeepsTheCurrency_LooksUpItsOwnRate_AndRejectsAChange()   // T-CY8
    {
        await OpenSalesAsync();
        await OpenInventoryAsync();
        var usd = await CurrencyId("USD");
        var customer = await Customer("海外客戶", salesCurrency: usd);
        await AddRate("USD", "spot-buy", Day(-20), 31.50m);
        await AddRate("USD", "spot-buy", Day(-3), 32.10m);
        var item = await ItemAsync(Admin, "外銷零件", price: 3210m);
        var order = await Create(Order, new() { ["客戶"] = customer, ["訂單日期"] = Day(-10) },
            new() { [OrderLine] = [new() { ["品項"] = item, ["數量"] = 2m, ["單價"] = 100m }] });
        (await Num(order, Order, "匯率")).Should().Be(31.50m);
        await Status(order, Order, "已確認");

        var warehouse = await NewWarehouse();
        var h = await F(Shipment);
        var line = (await Read(order)).GetProperty("details").GetProperty(OrderLine).EnumerateArray().Single().GetProperty("id").GetInt64();
        var res = await Admin.PostAsJsonAsync($"{Base}/records/{order}/conversions/inv-order-to-shipment/convert",
            new { values = new Dictionary<string, object> { [h["出庫倉"]] = warehouse }, lines = new[] { new { sourceLineId = line, quantity = 2m } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var shipment = (await JsonOf(res)).GetProperty("id").GetInt64();

        (await Ref(shipment, Shipment, "幣別")).Should().Be(usd);
        (await Num(shipment, Shipment, "匯率")).Should().Be(32.10m, "下游依自己的出貨日期（今天）重帶，不沿用訂單的 31.50");
        (await Num(shipment, Shipment, "明細合計")).Should().Be(200m);
        (await Num(shipment, Shipment, "本位幣明細合計")).Should().Be(6420m);

        var change = await TryUpdate(shipment, Shipment, new() { ["幣別"] = await CurrencyId("EUR") });
        change.StatusCode.Should().Be(HttpStatusCode.BadRequest, "幣別必須和來源訂單相同");
    }

    [Fact]
    public async Task InventoryOnly_ManualShipmentHasCurrency_ButNoTax()   // T-CO3（只開庫存）
    {
        await OpenInventoryAsync();
        (await Admin.GetAsync($"{Base}/modules/{Tax}")).IsSuccessStatusCode.Should().BeFalse("只開庫存時沒有稅別主檔");
        var fields = await F(Shipment);
        fields.Keys.Should().Contain(["幣別", "匯率", "匯率種類", "明細合計", "本位幣明細合計"]);
        fields.Keys.Should().NotContain(["稅別", "稅額", "含稅總計"]);

        var warehouse = await NewWarehouse();
        var customer = await PartnerAsync(Admin, "本地客戶");
        var item = await ItemAsync(Admin, "零件");
        var shipment = await Create(Shipment, new() { ["客戶"] = customer, ["出庫倉"] = warehouse },
            new() { [ShipmentLine] = [new() { ["品項"] = item, ["數量"] = 3m, ["單價"] = 50m }] });
        (await Ref(shipment, Shipment, "幣別")).Should().Be(await CurrencyId("TWD"));
        (await Num(shipment, Shipment, "匯率")).Should().Be(1m);
        (await Num(shipment, Shipment, "明細合計")).Should().Be(150m);
        (await Num(shipment, Shipment, "本位幣明細合計")).Should().Be(150m);

        var usd = await CurrencyId("USD");
        var missing = await TryCreate(Shipment, new() { ["客戶"] = customer, ["出庫倉"] = warehouse, ["幣別"] = usd });
        missing.StatusCode.Should().Be(HttpStatusCode.BadRequest, "沒有匯率時擋下");
        await AddRate("USD", "spot-buy", Day(-2), 32m);
        var ok = await TryCreate(Shipment, new() { ["客戶"] = customer, ["出庫倉"] = warehouse, ["幣別"] = usd });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }
}
