using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 批號與效期（設計 §10，T-G41～T-G48 的 r1 部分）：品項批號控管、批號主檔、進貨與出貨的批號分配子表、
/// 依批號的不可負與先到期先出建議、過期不計入可用量、期初未分批、關批號控管鎖定。全部是內建庫存積木包的宣告。資料虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class InventoryLotTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public InventoryLotTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private sealed record World(InventoryRig Rig, long Item, long Warehouse, long Customer, long Supplier);

    private async Task<World> WorldAsync(decimal opening = 0, bool lotControlled = true)
    {
        var rig = await OpenAsync(_admin, assignMembers: false);
        var item = await rig.ItemAsync("凝膠墊");
        var wh = await rig.WarehouseAsync("A", "成品倉");
        var customer = await rig.CustomerAsync("晴川商行");
        var supplier = await rig.SupplierAsync("森和材料");
        if (opening > 0) await rig.OpeningAsync(wh, item, opening);
        if (lotControlled) (await SetItemAsync(rig, item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
        return new World(rig, item, wh, customer, supplier);
    }

    private static async Task<HttpResponseMessage> SetItemAsync(InventoryRig rig, long item, params (string Label, object Value)[] values)
    {
        var f = await rig.F("item");
        var current = await rig.GetAsync(item);
        return await rig.Admin.PutAsJsonAsync($"{Base}/records/{item}", new
        {
            values = values.ToDictionary(v => f[v.Label], v => v.Value),
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private static string Day(int offset) => DateTime.Today.AddDays(offset).ToString("yyyy-MM-dd");

    /// <summary>進貨單（草稿）：一列，底下的批號分配（新批號、效期、數量）。</summary>
    private static async Task<HttpResponseMessage> ReceiptAsync(World w, decimal qty, params (string LotNo, int? Expiry, decimal Qty)[] lots)
    {
        var (h, l, s) = (await w.Rig.F("receipt"), await w.Rig.F("receipt-line"), await w.Rig.F("receipt-lot"));
        return await w.Rig.Admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("receipt")}/records", new
        {
            values = new Dictionary<string, object> { [h["供應商"]] = w.Supplier, [h["入庫倉"]] = w.Warehouse },
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("receipt-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = qty },
                    details = new Dictionary<string, object[]>
                    {
                        [w.Rig.Key("receipt-lot")] = lots.Select(x => (object)new
                        {
                            values = x.Expiry is { } e
                                ? new Dictionary<string, object> { [s["批號"]] = x.LotNo, [s["效期"]] = Day(e), [s["數量（庫存單位）"]] = x.Qty }
                                : new Dictionary<string, object> { [s["批號"]] = x.LotNo, [s["數量（庫存單位）"]] = x.Qty }
                        }).ToArray()
                    }
                }]
            }
        });
    }

    private static async Task<JsonElement> PostedReceiptAsync(World w, decimal qty, params (string LotNo, int? Expiry, decimal Qty)[] lots)
    {
        var res = await ReceiptAsync(w, qty, lots);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await w.Rig.TransitionOk(w.Rig.Admin, await JsonOf(res), "receipt", "已過帳");
    }

    /// <summary>出貨單（草稿）：一列，底下的批號分配（批號 Id，null＝期初未分批）。</summary>
    private static async Task<JsonElement> ShipmentAsync(World w, decimal qty, params (long? Lot, decimal Qty)[] lots)
    {
        var (h, l, s) = (await w.Rig.F("shipment"), await w.Rig.F("shipment-line"), await w.Rig.F("shipment-lot"));
        var res = await w.Rig.Admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["出庫倉"]] = w.Warehouse },
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("shipment-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = qty },
                    details = new Dictionary<string, object[]>
                    {
                        [w.Rig.Key("shipment-lot")] = lots.Select(x => (object)new
                        {
                            values = x.Lot is { } lot
                                ? new Dictionary<string, object> { [s["批號（空白＝期初未分批）"]] = lot, [s["數量（庫存單位）"]] = x.Qty }
                                : new Dictionary<string, object> { [s["數量（庫存單位）"]] = x.Qty }
                        }).ToArray()
                    }
                }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<Dictionary<string, long>> LotsAsync(World w)
    {
        var f = await w.Rig.F("lot");
        var page = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/records/paged?pagesSize=200"));
        return page.GetProperty("items").EnumerateArray().ToDictionary(x => Str(x, f["批號"])!, Id);
    }

    private async Task<List<(long? Lot, decimal Qty)>> LotMovesAsync(World w)
    {
        var m = await w.Rig.F("move");
        return (await w.Rig.MovesAsync()).Where(x => Ref(x, m["品項"]) == w.Item)
            .Select(x => (Ref(x, m["批號"]), Num(x, m["數量（庫存單位，入正出負）"]) ?? 0)).ToList();
    }

    [Fact]
    public async Task TG41_ReceiptLotRows_CreateLotsAndLotMoves_LineMoveSkipped()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 1440, ("L2612A", 90, 720), ("L2612B", 120, 720));
        var lots = await LotsAsync(w);
        lots.Keys.Should().BeEquivalentTo("L2612A", "L2612B");
        (await LotMovesAsync(w)).Should().BeEquivalentTo(new (long?, decimal)[] { (lots["L2612A"], 720m), (lots["L2612B"], 720m) });

        var f = await w.Rig.F("lot");
        var lot = await w.Rig.GetAsync(lots["L2612A"]);
        var values = lot.GetProperty("values");
        values.GetProperty(f["首次入庫日"]).GetString().Should().StartWith(DateTime.Today.ToString("yyyy-MM-dd"));
        Ref(lot, f["往來對象"]).Should().Be(w.Supplier);
    }

    [Fact]
    public async Task TG42_SameLotNoAgain_PostBlocked409()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L2612A", 90, 10));
        var res = await ReceiptAsync(w, 5, ("L2612A", 90, 5));
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var posted = await w.Rig.TransitionAsync(_admin, await JsonOf(res), "receipt", "已過帳");
        posted.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await posted.Content.ReadAsStringAsync()).Should().Contain("L2612A");
        (await LotMovesAsync(w)).Should().HaveCount(1, "整筆回滾");
    }

    [Fact]
    public async Task TG43_SuggestEarlierExpiryFirst_ThenShipByLots()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 80, ("L2", 90, 80));
        await PostedReceiptAsync(w, 60, ("L1", 30, 60));
        var lots = await LotsAsync(w);
        var res = await _admin.GetAsync($"{Base}/balances/{w.Rig.Key("move")}/suggest?dims={w.Item},{w.Warehouse}&qty=100");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("rows").EnumerateArray()
            .Select(r => (r.GetProperty("dim").GetProperty("id").GetInt64(), r.GetProperty("qty").GetDecimal()))
            .Should().Equal((lots["L1"], 60m), (lots["L2"], 40m));

        var shipment = await ShipmentAsync(w, 100, (lots["L1"], 60), (lots["L2"], 40));
        await w.Rig.TransitionOk(_admin, shipment, "shipment", "已出貨");
        (await LotMovesAsync(w)).Where(m => m.Qty < 0).Should().BeEquivalentTo(new (long?, decimal)[] { (lots["L1"], -60m), (lots["L2"], -40m) });
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(40m);
    }

    [Fact]
    public async Task TG45_ExpiredLotNotAvailable_UntilExclusionTurnedOff()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 30, ("L-OLD", -1, 30));
        await PostedReceiptAsync(w, 12, ("L-NEW", 60, 12));
        async Task<decimal> Available() =>
            (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{w.Rig.Key("reserve")}/available?dims={w.Item},{w.Warehouse}"))).GetProperty("available").GetDecimal();
        (await Available()).Should().Be(12m);
        var off = await _admin.PutAsJsonAsync($"{Base}/modules/{w.Rig.Key("move")}/ledger/policies", new { excludeActive = new Dictionary<string, bool> { ["expired"] = false } });
        off.StatusCode.Should().Be(HttpStatusCode.OK, await off.Content.ReadAsStringAsync());
        (await Available()).Should().Be(42m);
    }

    [Fact]
    public async Task TG46_NoNegativePerLot()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 20, ("L1", 30, 10), ("L2", 60, 10));
        var lots = await LotsAsync(w);
        var shipment = await ShipmentAsync(w, 15, (lots["L1"], 15));
        var blocked = await w.Rig.TransitionAsync(_admin, shipment, "shipment", "已出貨");   // 不可負是檢查，沿用既有 400（設計寫 409，見 D-97）
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await blocked.Content.ReadAsStringAsync()).Should().Contain("庫存不足");
    }

    [Fact]
    public async Task TG47_OpeningStockBeforeLotControl_IsUnassignedLot()
    {
        var w = await WorldAsync(opening: 50);
        var shipment = await ShipmentAsync(w, 30, (null, 30));
        await w.Rig.TransitionOk(_admin, shipment, "shipment", "已出貨");
        (await LotMovesAsync(w)).Should().Contain((null, -30m));
        var again = await ShipmentAsync(w, 30, (null, 30));
        (await w.Rig.TransitionAsync(_admin, again, "shipment", "已出貨")).StatusCode.Should().Be(HttpStatusCode.BadRequest);   // 期初未分批用完（同 D-97）
    }

    [Fact]
    public async Task TG48_LotControlLockedOnceLotsExist_ExpiryControlStillEditable()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 5, ("L1", 30, 5));
        var off = await SetItemAsync(w.Rig, w.Item, ("批號控管", false));
        off.StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await off.Content.ReadAsStringAsync()).Should().Contain("FieldLockedByReference");
        (await SetItemAsync(w.Rig, w.Item, ("效期控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetItemAsync(w.Rig, w.Item, ("效期控管", false))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task NonLotItem_PostsLineMoveWithoutLot()
    {
        var w = await WorldAsync(lotControlled: false);
        var receipt = await w.Rig.ReceiptDraftAsync(w.Supplier, w.Warehouse, w.Item, 7);
        await w.Rig.TransitionOk(_admin, receipt, "receipt", "已過帳");
        (await LotMovesAsync(w)).Should().Equal((null, 7m));
    }

    /// <summary>單據（調撥、雜項）草稿：一列，底下的批號分配（挑現有批號）。</summary>
    private static async Task<JsonElement> DocAsync(World w, string doc, Dictionary<string, object> header, decimal qty, params (long? Lot, decimal Qty)[] lots)
    {
        var (h, l, s) = (await w.Rig.F(doc), await w.Rig.F($"{doc}-line"), await w.Rig.F($"{doc}-lot"));
        var res = await w.Rig.Admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key(doc)}/records", new
        {
            values = header.ToDictionary(x => h[x.Key], x => x.Value),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key($"{doc}-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = qty },
                    details = new Dictionary<string, object[]>
                    {
                        [w.Rig.Key($"{doc}-lot")] = lots.Select(x => (object)new
                        {
                            values = x.Lot is { } lot
                                ? new Dictionary<string, object> { [s["批號（空白＝期初未分批）"]] = lot, [s["數量（庫存單位）"]] = x.Qty }
                                : new Dictionary<string, object> { [s["數量（庫存單位）"]] = x.Qty }
                        }).ToArray()
                    }
                }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    [Fact]
    public async Task Transfer_KeepsLotOnBothSides_CancelReversesBoth()
    {
        var w = await WorldAsync();
        var b = await w.Rig.WarehouseAsync("B", "門市倉");
        await PostedReceiptAsync(w, 10, ("L1", 30, 10));
        var lot = (await LotsAsync(w))["L1"];
        var transfer = await DocAsync(w, "transfer", new() { ["調出倉"] = w.Warehouse, ["調入倉"] = b }, 4, (lot, 4));
        var posted = await w.Rig.TransitionOk(_admin, transfer, "transfer", "已過帳");
        var m = await w.Rig.F("move");
        (await w.Rig.MovesAsync()).Where(x => Ref(x, m["批號"]) == lot).Select(x => (Ref(x, m["倉庫"]), Num(x, m["數量（庫存單位，入正出負）"])))
            .Should().BeEquivalentTo(new (long?, decimal?)[] { (w.Warehouse, 10m), (w.Warehouse, -4m), (b, 4m) });
        await w.Rig.TransitionOk(_admin, posted, "transfer", "已取消");
        (await w.Rig.BalanceAsync(w.Item, b)).Should().Be(0m);
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(10m);
    }

    [Fact]
    public async Task TG44_Step3_ScrapExpiredLot_Allowed()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 6, ("L-OLD", -3, 6));
        var lot = (await LotsAsync(w))["L-OLD"];
        var scrap = await DocAsync(w, "misc", new()
        {
            ["類型"] = await w.Rig.Opt("misc", "類型", "報廢"), ["原因"] = await w.Rig.Opt("misc", "原因", "過期"), ["倉庫"] = w.Warehouse
        }, 6, (lot, 6));
        await w.Rig.TransitionOk(_admin, scrap, "misc", "已過帳");
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(0m);
    }

    [Fact]
    public async Task TG44_Step1_ExpiredLotAllocatedToShipment_Blocked400_LotExpiryFilledBySystem()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 5, ("L-OLD", -2, 5));
        var lot = (await LotsAsync(w))["L-OLD"];
        var (h, l, s) = (await w.Rig.F("shipment"), await w.Rig.F("shipment-line"), await w.Rig.F("shipment-lot"));
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["出庫倉"]] = w.Warehouse },
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("shipment-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = 5 },
                    details = new Dictionary<string, object[]>
                    {
                        [w.Rig.Key("shipment-lot")] = [new { values = new Dictionary<string, object> { [s["批號（空白＝期初未分批）"]] = lot, [s["數量（庫存單位）"]] = 5 } }]
                    }
                }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "過期批號檢查是 block（在分配列存檔時就擋，見主控裁決待確認）");
        (await res.Content.ReadAsStringAsync()).Should().Contain("已過期");
    }
}
