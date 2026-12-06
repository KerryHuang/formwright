using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>內建銷售 1.5.0、庫存 2.2.0 的訂單自動轉移、短交結案與服務列手記（s2e 設計 §4.9、§4.12、§5.7；T-S16～T-S18）。</summary>
public partial class BuiltinTraceTotalTests
{
    private async Task<string> OrderStateAsync(long order)
    {
        var o = await _sales.KeysAsync(R.Order);
        var value = (await _sales.GetAsync(order)).GetProperty("values").GetProperty(o["狀態"]).GetString();
        foreach (var label in new[] { "草稿", "已確認", "已出貨", "已完成", "已取消" })
            if (await _sales.OptionAsync(R.Order, "狀態", label) == value) return label;
        return value ?? "";
    }

    /// <summary>改訂單第 <paramref name="index"/> 列的已出貨量。</summary>
    private async Task<HttpResponseMessage> SetDeliveredAsync(HttpClient c, long order, int index, decimal value)
    {
        var current = await _sales.GetAsync(order);
        var line = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().OrderBy(Id).ElementAt(index);
        return await c.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { id = Id(line), values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.OrderLine))["已出貨量"]] = value },
                    rowVersion = line.GetProperty("rowVersion").GetString() }]
            },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    [Trait("Category", "Postgres")]
    public sealed class AutoTransition : BuiltinTraceTotalTests
    {
        [Fact]
        public async Task TS16_GoodsServiceAndTypedLines_ServiceAndTypedRecordedByHand_LastOneMovesToShipped()
        {
            var s = await OpenAsync(inventory: true);
            var service = await ItemAsync(_admin, "安裝服務", no: "SV-01", price: 500, type: "服務");
            var o = await _sales.KeysAsync(R.Order);
            var ol = await _sales.KeysAsync(R.OrderLine);
            var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
            {
                values = new Dictionary<string, object> { [o["客戶"]] = s.Customer },
                details = new Dictionary<string, object[]>
                {
                    [R.OrderLine] =
                    [
                        new { values = new Dictionary<string, object> { [ol["品項"]] = s.A100, [ol["數量"]] = 2, [ol["單價"]] = 120 } },
                        new { values = new Dictionary<string, object> { [ol["品項"]] = service, [ol["數量"]] = 1, [ol["單價"]] = 500 } },
                        new { values = new Dictionary<string, object> { [ol["品名"]] = "驅動軸", [ol["數量"]] = 3, [ol["單價"]] = 80, [ol["單位"]] = await ApiTestKit.UnitIdAsync(_admin) } }
                    ]
                }
            }));
            var order = R.Id(created);
            await _sales.MoveAsync(order, R.Order, "狀態", "已確認");
            var goodsLine = await _sales.FirstOrderLineAsync(order);
            var sales = _app.AsUser(Sales);

            await ShipAsync(s, order, goodsLine, 2);
            (await OrderStateAsync(order)).Should().Be("已確認");
            (await SetDeliveredAsync(sales, order, 1, 1)).StatusCode.Should().Be(HttpStatusCode.OK, "服務列沒有適用的出貨來源，可手記");
            (await OrderStateAsync(order)).Should().Be("已確認");
            var typed = await SetDeliveredAsync(sales, order, 2, 3);
            typed.StatusCode.Should().Be(HttpStatusCode.OK, await typed.Content.ReadAsStringAsync());
            (await OrderStateAsync(order)).Should().Be("已出貨", "手打列記滿 → 全部足量，同一交易自動轉已出貨");
            var goods = await SetDeliveredAsync(sales, order, 0, 3);
            goods.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await BodyOf(goods)).Should().Contain("不能手動修改");
        }

        [Fact]
        public async Task TS17_ShortClose_ManagerOnly_KeepsDelivered_ReopenStaysConfirmed()
        {
            var s = await OpenAsync(inventory: true);
            var (created, line) = await OrderAsync(s, 10);
            var order = Id(created);
            var shipment = await ShipAsync(s, order, line, 6);
            var o = await _sales.KeysAsync(R.Order);
            var completed = await _sales.OptionAsync(R.Order, "狀態", "已完成");

            var bySales = await _sales.PutAsync(_app.AsUser(Sales), order, new Dictionary<string, object?> { [o["狀態"]] = completed });
            bySales.StatusCode.Should().Be(HttpStatusCode.BadRequest, await bySales.Content.ReadAsStringAsync());
            await _sales.MoveAsync(order, R.Order, "狀態", "已完成", _app.AsUser(Manager));
            (await LineQtyAsync(order, "已出貨量")).Should().Be(6m);
            var history = (await JsonOf(await _admin.GetAsync($"{Base}/records/{order}/history?currentPage=1&pagesSize=100"))).GetProperty("items").EnumerateArray();
            history.Select(h => h.TryGetProperty("cause", out var c) ? c.GetString() : null).Should().NotContain("autoTransition");

            var cancel = await s.Rig!.TransitionAsync(_app.AsUser(Manager), await s.Rig.GetAsync(Id(shipment)), "shipment", "已取消");
            cancel.StatusCode.Should().Be(HttpStatusCode.Conflict, await cancel.Content.ReadAsStringAsync());

            await _sales.MoveAsync(order, R.Order, "狀態", "已確認", _app.AsUser(Manager));
            (await OrderStateAsync(order)).Should().Be("已確認", "6 < 10，重開不會自動轉已出貨");
            await s.Rig.TransitionOk(_app.AsUser(Manager), await s.Rig.GetAsync(Id(shipment)), "shipment", "已取消");
            (await LineQtyAsync(order, "已出貨量")).Should().Be(0m);
        }

        [Fact]
        public async Task TS18_SalesOnly_RecordedBeforeConfirm_ConfirmMovesToShipped_LowerMovesBack_NoManualMenu()
        {
            var s = await OpenAsync();
            var o = await _sales.KeysAsync(R.Order);
            var ol = await _sales.KeysAsync(R.OrderLine);
            var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
            {
                values = new Dictionary<string, object> { [o["客戶"]] = s.Customer },
                details = new Dictionary<string, object[]> { [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = s.A100, [ol["數量"]] = 10, [ol["單價"]] = 120 } }] }
            }));
            var order = R.Id(created);
            (await SetDeliveredAsync(_admin, order, 0, 10)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await OrderStateAsync(order)).Should().Be("草稿");
            await _sales.MoveAsync(order, R.Order, "狀態", "已確認");
            (await OrderStateAsync(order)).Should().Be("已出貨", "確認的同一交易依足量轉已出貨");
            (await SetDeliveredAsync(_admin, order, 0, 6)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await OrderStateAsync(order)).Should().Be("已確認");
            (await SetDeliveredAsync(_admin, order, 0, 10)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await OrderStateAsync(order)).Should().Be("已出貨");

            var confirmed = await _sales.OptionAsync(R.Order, "狀態", "已確認");
            var shipped = await _sales.OptionAsync(R.Order, "狀態", "已出貨");
            var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{R.Order}/schema"));
            var transitions = schema.GetProperty("workflow").GetProperty("transitions").EnumerateArray()
                .Select(t => (t.GetProperty("from").GetString(), t.GetProperty("to").GetString())).ToList();
            transitions.Should().NotContain((confirmed, shipped)).And.NotContain((shipped, confirmed));
        }
    }
}
