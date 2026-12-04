using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1 內建積木包：工令依訂單庫存單位數量建立、訂單單位完工量（T-G9）。</summary>
public sealed class BuiltinWorkorderUnitTests : OrderWorkorderKit
{
    private long _bottle, _box, _warehouse;

    private async Task SetupAsync(bool inventory = true)
    {
        await OpenAsync();
        if (inventory)
        {
            var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
            _warehouse = await rig.WarehouseAsync("WH-A", "成品倉");
        }
        _bottle = await UnitIdAsync(_admin, "BTL");
        _box = await UnitIdAsync(_admin, "BOX");
    }

    private async Task<Dictionary<string, object?>> ByKeyAsync(string module, params (string Label, object? Value)[] values)
    {
        var f = await _sales.KeysAsync(module);
        return values.ToDictionary(v => f[v.Label], v => v.Value);
    }

    /// <summary>自製的氣泡水：庫存單位瓶、箱＝24、銷售單位箱。</summary>
    private async Task<long> WaterAsync()
    {
        var item = await ItemAsync(_admin, "氣泡水", no: "MK-1", price: 100, cost: 80, supply: "自製");
        var record = await _sales.GetAsync(item);
        await R.OkAsync(await _admin.PutAsJsonAsync($"{Base}/records/{item}", new
        {
            values = await ByKeyAsync(ItemModule, ("庫存單位", _bottle), ("預設銷售單位", _box)),
            rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { ["master-item-uom"] = [new { values = await ByKeyAsync("master-item-uom", ("單位", _box), ("換算率", 24)) }] }
        }), HttpStatusCode.OK);
        return item;
    }

    private async Task<(long Order, long Line, long Workorder)> ConfirmedOrderAsync(decimal boxes)
    {
        var (order, lines) = await DraftOrderAsync(new Line(await WaterAsync(), boxes));
        var res = await ConfirmAsync(order);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (order, lines[0], Workorders().Should().ContainSingle().Which.Id);
    }

    private async Task<JsonElement> WoValueAsync(long workorder, string label) =>
        (await _sales.GetAsync(workorder)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Workorder))[label]);

    [Fact]
    public async Task OrderLine2Boxes_WorkorderQty48_UnitBottle()
    {
        await SetupAsync();

        var (_, _, wo) = await ConfirmedOrderAsync(2);

        (await WoValueAsync(wo, "工令數量")).GetDecimal().Should().Be(48);
        (await WoValueAsync(wo, "單位")).GetInt64().Should().Be(_bottle);
        (await WoValueAsync(wo, "訂單換算率")).GetDecimal().Should().Be(24);
    }

    [Fact]
    public async Task Complete24_OrderLineProduced1Box()
    {
        await SetupAsync();
        var (order, _, wo) = await ConfirmedOrderAsync(2);
        var w = await _sales.KeysAsync(R.Workorder);
        await R.OkAsync(await _sales.PutAsync(_admin, wo, new() { [w["入庫倉"]] = _warehouse }), HttpStatusCode.OK);
        await R.OkAsync(await _sales.PutAsync(_admin, wo, new()
        {
            [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", "已發放"), [w["完工工序序號"]] = 1
        }), HttpStatusCode.OK);

        await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/prod-report/records", new
        {
            values = await ByKeyAsync("prod-report", ("工令", wo), ("工序序號", 1), ("工序", await ProcessAsync(_admin, "精加工")), ("良品數", 24), ("不良數", 0))
        }));

        (await WoValueAsync(wo, "訂單單位完工量")).GetDecimal().Should().Be(1);
        var line = (await _sales.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine)[0];
        line.GetProperty("values").GetProperty((await _sales.KeysAsync(R.OrderLine))["已完工量"]).GetDecimal().Should().Be(1);
    }

    [Fact]
    public async Task AmendOrderQty_WorkorderQtyFollowsStockQty()
    {
        await SetupAsync();
        var (order, line, wo) = await ConfirmedOrderAsync(2);
        var current = await _sales.GetAsync(order);
        await R.OkAsync(await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = await ByKeyAsync(R.Order, ("狀態", await _sales.OptionAsync(R.Order, "狀態", "變更中"))),
            rowVersion = current.GetProperty("rowVersion").GetString(), amendReason = "客戶要求"
        }), HttpStatusCode.OK);
        current = await _sales.GetAsync(order);
        var row = current.GetProperty("details").GetProperty(R.OrderLine)[0];
        await R.OkAsync(await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values = await ByKeyAsync(R.OrderLine, ("數量", 3)) }]
            }
        }), HttpStatusCode.OK);

        var again = await ConfirmAsync(order);

        again.StatusCode.Should().Be(HttpStatusCode.OK, await again.Content.ReadAsStringAsync());
        (await WoValueAsync(wo, "工令數量")).GetDecimal().Should().Be(72);
    }

    [Fact]
    public async Task ManualWorkorder_NoOrder_RatioEmpty()
    {
        await SetupAsync(inventory: false);
        var item = await WaterAsync();

        var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Workorder}/records", new
        {
            values = await ByKeyAsync(R.Workorder, ("品項", item), ("工令數量", 5))
        }));

        var values = (await _sales.GetAsync(R.Id(created))).GetProperty("values");
        var w = await _sales.KeysAsync(R.Workorder);
        foreach (var label in new[] { "訂單換算率", "訂單單位完工量" })
            (values.TryGetProperty(w[label], out var v) && v.ValueKind != JsonValueKind.Null).Should().BeFalse(label);
        values.GetProperty(w["單位"]).GetInt64().Should().Be(_bottle);
    }

    [Fact]
    public async Task SalesAndProductionWithoutInventory_WorkorderInStockUnit()
    {
        await SetupAsync(inventory: false);

        var (_, _, wo) = await ConfirmedOrderAsync(1);

        (await WoValueAsync(wo, "工令數量")).GetDecimal().Should().Be(24);
        (await WoValueAsync(wo, "單位")).GetInt64().Should().Be(_bottle);
    }
}
