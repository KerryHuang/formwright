using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1 內建積木包：報價、訂單、出貨明細選單位（T-G1～T-G4、T-G10）。</summary>
public sealed class BuiltinUnitSalesTests : IDisposable
{
    private const string Shipment = "inv-shipment", ShipmentLine = "inv-shipment-line";
    private readonly TestApp _app = new();
    private readonly SalesRig _rig;
    private long _bottle, _box, _dozen;

    public BuiltinUnitSalesTests() => _rig = new SalesRig(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;

    /// <summary>開銷售（與需要時的庫存）；「箱」在被引用前改成 1 位，才驗得到瓶的位數。</summary>
    private async Task SetupAsync(bool inventory = false)
    {
        await _rig.OpenAsync("sales");
        if (inventory)
            await R.OkAsync(await Admin.PostAsJsonAsync($"{R.Apps}/packages/inventory/open", new { groupMap = new Dictionary<string, object>() }));
        _bottle = await UnitIdAsync(Admin, "BTL");
        _box = await UnitIdAsync(Admin, "BOX");
        _dozen = await UnitIdAsync(Admin, "DZ");
        var key = (await _rig.KeysAsync("master-unit"))["小數位"];
        await R.OkAsync(await _rig.PutAsync(Admin, _box, new() { [key] = 1 }), HttpStatusCode.OK);
    }

    private async Task<Dictionary<string, object?>> ByKeyAsync(string module, params (string Label, object? Value)[] values)
    {
        var f = await _rig.KeysAsync(module);
        return values.ToDictionary(v => f[v.Label], v => v.Value);
    }

    /// <summary>氣泡水：庫存單位瓶；箱＝24、打＝12（停用）；銷售單位箱、參考售價 480。</summary>
    private async Task<long> WaterAsync()
    {
        var values = await ByKeyAsync(ItemModule, ("品號", "W-1"), ("名稱", "氣泡水"), ("庫存單位", _bottle), ("參考售價（每預設銷售單位）", 480), ("預設銷售單位", _box));
        var uom = new object[]
        {
            new { values = await ByKeyAsync("master-item-uom", ("單位", _box), ("換算率", 24)) },
            new { values = await ByKeyAsync("master-item-uom", ("單位", _dozen), ("換算率", 12), ("啟用", false)) }
        };
        return R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records",
            new { values, details = new Dictionary<string, object[]> { ["master-item-uom"] = uom } })));
    }

    private async Task SetUomAsync(long item, long unit, string label, object value)
    {
        var record = await _rig.GetAsync(item);
        var key = (await _rig.KeysAsync("master-item-uom"))["單位"];
        var row = record.GetProperty("details").GetProperty("master-item-uom").EnumerateArray()
            .Single(r => r.GetProperty("values").GetProperty(key).GetInt64() == unit);
        await R.OkAsync(await Admin.PutAsJsonAsync($"{Base}/records/{item}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                ["master-item-uom"] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = await ByKeyAsync("master-item-uom", (label, value)) }]
            }
        }), HttpStatusCode.OK);
    }

    private async Task<HttpResponseMessage> NewOrderAsync(params (string Label, object? Value)[] line)
    {
        var customer = await PartnerAsync(Admin, "晨曦機械" + Guid.NewGuid().ToString("N")[..4]);
        return await Admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = await ByKeyAsync(R.Order, ("客戶", customer)),
            details = new Dictionary<string, object[]> { [R.OrderLine] = [new { values = await ByKeyAsync(R.OrderLine, line) }] }
        });
    }

    private async Task<long> OrderAsync(params (string Label, object? Value)[] line) => R.Id(await R.OkAsync(await NewOrderAsync(line)));

    private async Task<JsonElement> LineAsync(long record, string module = R.OrderLine) =>
        (await _rig.GetAsync(record)).GetProperty("details").GetProperty(module)[0];

    private async Task<decimal> NumAsync(long record, string label, string module = R.OrderLine) =>
        (await LineAsync(record, module)).GetProperty("values").GetProperty((await _rig.KeysAsync(module))[label]).GetDecimal();

    private async Task<HttpResponseMessage> EditLineAsync(long record, string module, params (string Label, object? Value)[] values)
    {
        var current = await _rig.GetAsync(record);
        var row = current.GetProperty("details").GetProperty(module)[0];
        return await Admin.PutAsJsonAsync($"{Base}/records/{record}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [module] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values = await ByKeyAsync(module, values) }]
            }
        });
    }

    private static async Task<string> RejectedAsync(HttpResponseMessage res)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        return System.Text.RegularExpressions.Regex.Unescape(body);
    }

    [Fact]
    public async Task OrderLine_UnitCandidates_BottleBoxOnly()
    {
        await SetupAsync();
        var item = await WaterAsync();
        var field = (await _rig.KeysAsync(R.OrderLine))["單位"];
        var res = await R.OkAsync(await Admin.GetAsync(
            $"{Base}/modules/master-unit/records/light?sourceModule={R.OrderLine}&sourceField={field}&parentValue={item}"), HttpStatusCode.OK);

        res.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("key").GetString()!))
            .Should().BeEquivalentTo([_bottle, _box]);
    }

    [Fact]
    public async Task OrderLine_SendDozen_400LookupNotCandidate()
    {
        await SetupAsync();
        var body = await RejectedAsync(await NewOrderAsync(("品項", await WaterAsync()), ("單位", _dozen), ("數量", 1)));

        body.Should().Contain("可選的範圍");
    }

    [Fact]
    public async Task OrderLine_ChangeItem_UnitClearedAndRedefaulted()
    {
        await SetupAsync();
        var order = await OrderAsync(("品項", await WaterAsync()), ("數量", 1));
        var other = await ItemAsync(Admin, "墊片", price: 10);

        await R.OkAsync(await EditLineAsync(order, R.OrderLine, ("品項", other)), HttpStatusCode.OK);

        (await NumAsync(order, "單位")).Should().Be(await UnitIdAsync(Admin));
        (await NumAsync(order, "換算率")).Should().Be(1);
    }

    [Fact]
    public async Task OrderLine_Box_RatioAndStockQty()
    {
        await SetupAsync();
        var order = await OrderAsync(("品項", await WaterAsync()), ("數量", 2));

        (await NumAsync(order, "單位")).Should().Be(_box);
        (await NumAsync(order, "換算率")).Should().Be(24);
        (await NumAsync(order, "庫存單位數量")).Should().Be(48);
        (await NumAsync(order, "單價")).Should().Be(480);
    }

    [Fact]
    public async Task ItemRatioChanged_ExistingKept_NewLine20()
    {
        await SetupAsync();
        var item = await WaterAsync();
        var old = await OrderAsync(("品項", item), ("數量", 2));

        await SetUomAsync(item, _box, "換算率", 20);

        (await NumAsync(old, "換算率")).Should().Be(24);
        (await NumAsync(await OrderAsync(("品項", item), ("數量", 2)), "換算率")).Should().Be(20);
    }

    [Fact]
    public async Task Bottle0_Qty1_5_400()
    {
        await SetupAsync();
        var body = await RejectedAsync(await NewOrderAsync(("品項", await WaterAsync()), ("單位", _bottle), ("數量", 1.5m)));

        body.Should().Contain("小數最多 0 位");
    }

    [Fact]
    public async Task Box_Qty0_5_StockQty12_Ok()
    {
        await SetupAsync();
        var order = await OrderAsync(("品項", await WaterAsync()), ("數量", 0.5m));

        (await NumAsync(order, "庫存單位數量")).Should().Be(12);
    }

    [Fact]
    public async Task Box_Qty0_3_400_NamesBottle()
    {
        await SetupAsync();
        var body = await RejectedAsync(await NewOrderAsync(("品項", await WaterAsync()), ("數量", 0.3m)));

        body.Should().Contain("小數最多 0 位（依「瓶」的設定）").And.Contain((await _rig.KeysAsync(R.OrderLine))["庫存單位數量"]);
    }

    [Fact]
    public async Task Box480_ToDozen240()
    {
        await SetupAsync();
        var item = await WaterAsync();
        await SetUomAsync(item, _dozen, "啟用", true);
        var order = await OrderAsync(("品項", item), ("數量", 1));

        await R.OkAsync(await EditLineAsync(order, R.OrderLine, ("單位", _dozen)), HttpStatusCode.OK);

        (await NumAsync(order, "單價")).Should().Be(240);
    }

    [Fact]
    public async Task ChangeUnitAndPrice_Keeps250()
    {
        await SetupAsync();
        var item = await WaterAsync();
        await SetUomAsync(item, _dozen, "啟用", true);
        var order = await OrderAsync(("品項", item), ("數量", 1));

        await R.OkAsync(await EditLineAsync(order, R.OrderLine, ("單位", _dozen), ("單價", 250)), HttpStatusCode.OK);

        (await NumAsync(order, "單價")).Should().Be(250);
    }

    [Fact]
    public async Task ChangeItem_RefillsPrice()
    {
        await SetupAsync();
        var order = await OrderAsync(("品項", await WaterAsync()), ("數量", 1));

        await R.OkAsync(await EditLineAsync(order, R.OrderLine, ("品項", await ItemAsync(Admin, "墊片", price: 10))), HttpStatusCode.OK);

        (await NumAsync(order, "單價")).Should().Be(10);
    }

    [Fact]
    public async Task QuoteToOrder_CopiesUnitAndRatio()
    {
        await SetupAsync();
        var (quote, line) = await _rig.ApprovedQuoteAsync(await WaterAsync(), 2);

        var order = R.Id(await _rig.QuoteToOrderAsync(quote, line, 2));

        (await NumAsync(order, "單位")).Should().Be(_box);
        (await NumAsync(order, "換算率")).Should().Be(24);
    }

    [Fact]
    public async Task Schema_UnitRatio_IsReadOnly()
    {
        await SetupAsync();
        var schema = await JsonOf(await Admin.GetAsync($"{Base}/modules/{R.Order}/schema"));
        var key = (await _rig.KeysAsync(R.OrderLine))["換算率"];
        var field = schema.GetProperty("details")[0].GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == key);
        field.GetProperty("config").GetProperty("readOnly").GetBoolean().Should().BeTrue(field.ToString());
    }

    /// <summary>手動出貨明細預設庫存單位（瓶），品項的參考售價是每箱的價，不能直接帶（B1）。</summary>
    [Fact]
    public async Task ManualShipment_DoesNotFillPerSellUnitPriceAsStockUnitPrice()
    {
        await SetupAsync(inventory: true);
        var item = await WaterAsync();
        var customer = await PartnerAsync(Admin, "晨曦機械手動出貨");
        var warehouse = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/inv-warehouse/records",
            new { values = await ByKeyAsync("inv-warehouse", ("倉庫代號", "W1"), ("名稱", "成品倉")) })));
        var shipment = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Shipment}/records", new
        {
            values = await ByKeyAsync(Shipment, ("客戶", customer), ("出庫倉", warehouse)),
            details = new Dictionary<string, object[]> { [ShipmentLine] = [new { values = await ByKeyAsync(ShipmentLine, ("品項", item), ("數量", 1)) }] }
        })));
        var priceKey = (await _rig.KeysAsync(ShipmentLine))["單價"];
        var values = (await LineAsync(shipment, ShipmentLine)).GetProperty("values");
        (values.TryGetProperty(priceKey, out var price) && price.ValueKind == JsonValueKind.Number ? price.GetDecimal() : (decimal?)null)
            .Should().BeNull();
    }

    [Fact]
    public async Task OrderToShipment_CopiesUnitAndRatio_ChangeUnit400_ManualShipmentOk()
    {
        await SetupAsync(inventory: true);
        var item = await WaterAsync();
        var order = await OrderAsync(("品項", item), ("數量", 2));
        await _rig.MoveAsync(order, R.Order, "狀態", "已確認");
        var warehouse = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/inv-warehouse/records",
            new { values = await ByKeyAsync("inv-warehouse", ("倉庫代號", "W1"), ("名稱", "成品倉")) })));
        var orderLine = R.Id(await LineAsync(order));

        var shipment = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(order, "inv-order-to-shipment"), new
        {
            values = await ByKeyAsync(Shipment, ("出庫倉", warehouse)),
            lines = new[] { new { sourceLineId = orderLine, quantity = 2 } }
        })));

        (await NumAsync(shipment, "單位", ShipmentLine)).Should().Be(_box);
        (await NumAsync(shipment, "換算率", ShipmentLine)).Should().Be(24);
        (await NumAsync(shipment, "庫存單位數量", ShipmentLine)).Should().Be(48);

        await RejectedAsync(await EditLineAsync(shipment, ShipmentLine, ("單位", _bottle)));

        await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{Shipment}/records", new
        {
            values = await ByKeyAsync(Shipment, ("客戶", await PartnerAsync(Admin, "手動客戶")), ("出庫倉", warehouse)),
            details = new Dictionary<string, object[]>
            {
                [ShipmentLine] = [new { values = await ByKeyAsync(ShipmentLine, ("品項", item), ("單位", _bottle), ("數量", 3)) }]
            }
        }));
    }

    [Fact]
    public async Task ServiceLine_NoItem_AnyUnitRatio1()
    {
        await SetupAsync();
        var order = await OrderAsync(("品名", "手打品"), ("單位", _dozen), ("數量", 3));

        (await NumAsync(order, "換算率")).Should().Be(1);
        (await NumAsync(order, "庫存單位數量")).Should().Be(3);
    }

    [Fact]
    public async Task SalesOnly_ItemUnitStockUnitEditable()
    {
        await SetupAsync();
        var item = await ItemAsync(Admin, "墊片", price: 10);
        await OrderAsync(("品項", item), ("數量", 1));
        var key = (await _rig.KeysAsync(ItemModule))["庫存單位"];

        await R.OkAsync(await _rig.PutAsync(Admin, item, new() { [key] = _bottle }), HttpStatusCode.OK);
    }
}
