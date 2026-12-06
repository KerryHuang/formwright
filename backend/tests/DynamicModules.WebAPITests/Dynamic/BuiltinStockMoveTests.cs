using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using I = DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>s2g1 內建積木包：庫存異動以庫存單位入帳並存單據單位快照、14 種異動類型、完工入庫（T-G5～T-G8）。</summary>
public abstract class BuiltinStockMoveTests : IDisposable
{
    private const string Shipment = "inv-shipment", ShipmentLine = "inv-shipment-line", Move = "inv-move";
    private readonly TestApp _app = new();
    private readonly R _sales;
    private InventoryRig _rig = null!;
    private long _bottle, _box, _warehouse;

    public BuiltinStockMoveTests() => _sales = new R(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _sales.Admin;

    private async Task SetupAsync(bool sales = true, bool production = false, bool purchase = true)
    {
        if (sales) await _sales.OpenAsync("sales");
        if (production) await _sales.OpenAsync("production");
        _rig = await I.OpenAsync(Admin, purchase: purchase);
        _bottle = await UnitIdAsync(Admin, "BTL");
        _box = await UnitIdAsync(Admin, "BOX");
        _warehouse = await _rig.WarehouseAsync("WH-A", "主倉");
    }

    private async Task<Dictionary<string, object?>> ByKeyAsync(string module, params (string Label, object? Value)[] values)
    {
        var f = await FieldsByLabel(Admin, module);
        return values.ToDictionary(v => f[v.Label], v => v.Value);
    }

    /// <summary>氣泡水：庫存單位瓶、箱＝24。</summary>
    private async Task<long> WaterAsync()
    {
        var values = await ByKeyAsync(ItemModule, ("品號", "W-1"), ("名稱", "氣泡水"), ("庫存單位", _bottle));
        var uom = new object[] { new { values = await ByKeyAsync("master-item-uom", ("單位", _box), ("換算率", 24)) } };
        return R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records",
            new { values, details = new Dictionary<string, object[]> { ["master-item-uom"] = uom } })));
    }

    private async Task<JsonElement> NewDocAsync(string module, string line, (string, object?)[] header, params (string, object?)[] row) =>
        await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new
        {
            values = await ByKeyAsync(module, header),
            details = new Dictionary<string, object[]> { [line] = [new { values = await ByKeyAsync(line, row) }] }
        }));

    private async Task<JsonElement> PostShipmentAsync(long item, decimal qty, long? unit = null)
    {
        var line = new List<(string, object?)> { ("品項", item), ("數量", qty) };
        if (unit is { } u) line.Add(("單位", u));
        var draft = await NewDocAsync(Shipment, ShipmentLine,
            [("客戶", await _rig.CustomerAsync("客戶" + Guid.NewGuid().ToString("N")[..4])), ("出庫倉", _warehouse)], line.ToArray());
        return await _rig.TransitionOk(Admin, draft, "shipment", "已出貨");
    }

    private Task OpeningAsync(long item, decimal qty) => _rig.OpeningAsync(_warehouse, item, qty);

    private async Task<List<JsonElement>> MovesAsync() => await _rig.MovesAsync();

    private async Task<decimal> NumAsync(JsonElement record, string label) =>
        record.GetProperty("values").GetProperty((await _rig.F("move"))[label]).GetDecimal();

    private async Task<string> KindAsync(JsonElement move) => I.Str(move, (await _rig.F("move"))["類型"])!;

    private Task<string> Kind(string label) => _rig.Opt("move", "類型", label);

    private async Task AssertMoveAsync(JsonElement move, decimal qty, long unit, decimal docQty, decimal ratio, string kind)
    {
        (await NumAsync(move, "數量（庫存單位，入正出負）")).Should().Be(qty);
        (await NumAsync(move, "單據單位")).Should().Be(unit);
        (await NumAsync(move, "單據數量")).Should().Be(docQty);
        (await NumAsync(move, "換算率")).Should().Be(ratio);
        (await KindAsync(move)).Should().Be(await Kind(kind));
    }

    // ---- 完工入庫 ----

    /// <summary>自製的氣泡水：訂單 3 瓶確認 → 自動工令 → 發放 → 報工良品 3。</summary>
    private async Task<long> ProduceAsync()
    {
        var item = await ItemAsync(Admin, "氣泡水", no: "MK-1", price: 100, cost: 80, supply: "自製");
        await R.OkAsync(await _sales.PutAsync(Admin, item, new() { [(await FieldsByLabel(Admin, ItemModule))["庫存單位"]] = _bottle }), HttpStatusCode.OK);
        var order = await NewDocAsync(R.Order, R.OrderLine, [("客戶", await _rig.CustomerAsync("晨曦機械"))], ("品項", item), ("數量", 3), ("單價", 120));
        await _sales.MoveAsync(R.Id(order), R.Order, "狀態", "已確認");
        var workorder = _sales.Db(db =>
        {
            var moduleId = db.Set<Module>().Single(m => m.Key == R.Workorder).Id;
            return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.ModuleId == moduleId && !r.DeleteFlag).Id;
        });
        var w = await _sales.KeysAsync(R.Workorder);
        await R.OkAsync(await _sales.PutAsync(Admin, workorder, new() { [w["入庫倉"]] = _warehouse }), HttpStatusCode.OK);
        await R.OkAsync(await _sales.PutAsync(Admin, workorder, new()
        {
            [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", "已發放"), [w["完工工序序號"]] = 1
        }), HttpStatusCode.OK);
        var r = await _sales.KeysAsync("prod-report");
        await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/prod-report/records", new
        {
            values = new Dictionary<string, object>
            {
                [r["工令"]] = workorder, [r["工序序號"]] = 1, [r["工序"]] = await ProcessAsync(Admin, "精加工"), [r["良品數"]] = 3, [r["不良數"]] = 0
            }
        }));
        return item;
    }

    public sealed class Part1 : BuiltinStockMoveTests
    {
        [Fact]
        public async Task Shipment2Boxes_MoveFields()
        {
            await SetupAsync();
            var item = await WaterAsync();
            await OpeningAsync(item, 100);

            await PostShipmentAsync(item, 2, _box);

            await AssertMoveAsync((await MovesAsync())[^1], -48, _box, -2, 24, "銷貨");
        }

        [Fact]
        public async Task ShipmentCancel_MirrorNegatesDocQty_CopiesUnitAndRatio()
        {
            await SetupAsync();
            var item = await WaterAsync();
            await OpeningAsync(item, 100);
            var shipment = await PostShipmentAsync(item, 2, _box);

            await _rig.TransitionOk(Admin, shipment, "shipment", "已取消");

            await AssertMoveAsync((await MovesAsync())[^1], 48, _box, 2, 24, "銷貨");
        }

        [Fact]
        public async Task Kinds_ReceiptCountOpening()
        {
            await SetupAsync();
            var item = await WaterAsync();
            var supplier = await _rig.SupplierAsync("甲供應商");

            var receipt = await _rig.ReceiptDraftAsync(supplier, _warehouse, item, 5);
            await _rig.TransitionOk(Admin, receipt, "receipt", "已過帳");
            await AssertMoveAsync((await MovesAsync())[^1], 5, _bottle, 5, 1, "進貨");

            await _rig.TransitionOk(Admin, await _rig.AdjustDraftAsync(_warehouse, item, -2, "盤點"), "adjust", "已過帳");
            await AssertMoveAsync((await MovesAsync())[^1], -2, _bottle, -2, 1, "盤點調整");

            var opening = await _rig.TransitionOk(Admin, await _rig.AdjustDraftAsync(_warehouse, item, 10, "期初"), "adjust", "已過帳");
            await AssertMoveAsync((await MovesAsync())[^1], 10, _bottle, 10, 1, "期初");

            var before = (await MovesAsync()).Count;
            await _rig.TransitionOk(Admin, opening, "adjust", "已取消");
            var moves = await MovesAsync();
            moves.Should().HaveCount(before + 1, "期初盤點取消只沖銷一次");
            await AssertMoveAsync(moves[^1], -10, _bottle, -10, 1, "期初");
        }

        [Fact]
        public async Task AdjustReasons_NoDamage()
        {
            await SetupAsync();
            var module = await JsonOf(await Admin.GetAsync($"{Base}/modules/{_rig.Key("adjust")}"));
            var reason = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "原因");

            reason.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("label").GetProperty("zh-TW").GetString())
                .Should().Equal("盤點", "期初", "其他");
        }

        [Fact]
        public async Task Origin_ShipmentMove()
        {
            await SetupAsync();
            var item = await WaterAsync();
            await OpeningAsync(item, 100);
            var shipment = await PostShipmentAsync(item, 2, _box);
            var line = shipment.GetProperty("details").GetProperty(ShipmentLine)[0];
            var move = (await MovesAsync())[^1];

            var origin = (await _rig.GetAsync(R.Id(move))).GetProperty("origin");
            origin.GetRawText().Should().Contain(R.Id(shipment).ToString()).And.Contain(R.Id(line).ToString());

            var list = await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{Move}/records/paged?origin={R.Id(shipment)}&pagesSize=50"), HttpStatusCode.OK);
            list.GetProperty("items").EnumerateArray().Select(R.Id).Should().Equal(R.Id(move));
        }
    }

    public sealed class Part2 : BuiltinStockMoveTests
    {
        [Fact]
        public async Task StockUnit_AfterMove_409()
        {
            await SetupAsync();
            var item = await WaterAsync();
            await OpeningAsync(item, 1);

            var res = await _sales.PutAsync(Admin, item, new() { [(await FieldsByLabel(Admin, ItemModule))["庫存單位"]] = await UnitIdAsync(Admin, "EA") });

            res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task UsedUom_Delete409_Deactivate200()
        {
            await SetupAsync();
            var item = await WaterAsync();
            await NewDocAsync(R.Order, R.OrderLine, [("客戶", await _rig.CustomerAsync("晨曦機械"))], ("品項", item), ("單位", _box), ("數量", 1));

            async Task<HttpResponseMessage> Row(Dictionary<string, object?> extra)
            {
                var record = await _sales.GetAsync(item);
                var row = record.GetProperty("details").GetProperty("master-item-uom")[0];
                var body = new Dictionary<string, object?>(extra) { ["id"] = R.Id(row), ["rowVersion"] = row.GetProperty("rowVersion").GetString() };
                return await Admin.PutAsJsonAsync($"{Base}/records/{item}", new
                {
                    values = new Dictionary<string, object>(), rowVersion = record.GetProperty("rowVersion").GetString(),
                    details = new Dictionary<string, object[]> { ["master-item-uom"] = [body] }
                });
            }

            var deleted = await Row(new() { ["_delete"] = true, ["values"] = new Dictionary<string, object>() });
            deleted.StatusCode.Should().Be(HttpStatusCode.Conflict, await deleted.Content.ReadAsStringAsync());
            var off = await Row(new() { ["values"] = await ByKeyAsync("master-item-uom", ("啟用", false)) });
            off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        }

        [Fact]
        public async Task InventoryOnly_ManualReceiptAndShipment()
        {
            await SetupAsync(sales: false, purchase: false);
            var item = await WaterAsync();
            var supplier = await _rig.SupplierAsync("甲供應商");
            var receipt = await NewDocAsync("inv-receipt", "inv-receipt-line", [("供應商", supplier), ("入庫倉", _warehouse)],
                ("品項", item), ("單位", _box), ("數量", 1));
            await _rig.TransitionOk(Admin, receipt, "receipt", "已過帳");

            await PostShipmentAsync(item, 4);

            (await _rig.BalanceAsync(item, _warehouse)).Should().Be(20m);
        }

        [Fact]
        public async Task Receipt_KindProductionReceipt_DocUnitBottle()
        {
            await SetupAsync(production: true);

            await ProduceAsync();

            await AssertMoveAsync((await MovesAsync())[^1], 3, _bottle, 3, 1, "完工入庫");
        }

        [Fact]
        public async Task MonthlyFlow_ProductionReceiptSeparateFromReceipt()
        {
            await SetupAsync(production: true);
            var item = await ProduceAsync();
            var receipt = await _rig.ReceiptDraftAsync(await _rig.SupplierAsync("甲供應商"), _warehouse, item, 5);
            await _rig.TransitionOk(Admin, receipt, "receipt", "已過帳");

            var report = (await JsonOf(await Admin.GetAsync($"{Base}/reports"))).EnumerateArray()
                .Single(x => x.GetProperty("name").GetProperty("zh-TW").GetString() == "月別進出量");
            var run = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/reports/{R.Id(report)}/run", new { }), HttpStatusCode.OK);

            run.GetProperty("groups").EnumerateArray()
                .Select(g => $"{g.GetProperty("groupLabels")[1].GetString()}:{g.GetProperty("values").GetProperty("qty").GetDecimal():0}")
                .Should().BeEquivalentTo("完工入庫:3", "進貨:5");
        }
    }
}
