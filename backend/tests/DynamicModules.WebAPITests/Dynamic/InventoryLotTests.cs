using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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

    /// <summary>預設批號控管＋效期控管（過期、先到期先出只對效期控管品項生效，審查 R8）。</summary>
    private async Task<World> WorldAsync(decimal opening = 0, bool lotControlled = true, bool expiryControlled = true, bool members = false)
    {
        var rig = await OpenAsync(_admin, assignMembers: members);
        var item = await rig.ItemAsync("凝膠墊");
        var wh = await rig.WarehouseAsync("A", "成品倉");
        var customer = await rig.CustomerAsync("晴川商行");
        var supplier = await rig.SupplierAsync("森和材料");
        if (opening > 0) await rig.OpeningAsync(wh, item, opening);
        if (lotControlled) (await SetItemAsync(rig, item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
        if (lotControlled && expiryControlled) (await SetItemAsync(rig, item, ("效期控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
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
        (await posted.Content.ReadAsStringAsync()).Should().Contain("已有批號「L2612A」，請改用其他批號（例如加後綴 -2）", "積木包提供的撞號訊息（D-108）");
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
        var res = await DocResponseAsync(w, doc, header, qty, lots);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static async Task<HttpResponseMessage> DocResponseAsync(World w, string doc, Dictionary<string, object> header, decimal qty, params (long? Lot, decimal Qty)[] lots)
    {
        var (h, l, s) = (await w.Rig.F(doc), await w.Rig.F($"{doc}-line"), await w.Rig.F($"{doc}-lot"));
        var qtyLabel = doc == "adjust" ? "調整數量" : "數量";
        var lotQtyLabel = doc == "adjust" ? "數量（庫存單位，增正減負）" : "數量（庫存單位）";
        return await w.Rig.Admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key(doc)}/records", new
        {
            values = header.ToDictionary(x => h[x.Key], x => x.Value),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key($"{doc}-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l[qtyLabel]] = qty },
                    details = new Dictionary<string, object[]>
                    {
                        [w.Rig.Key($"{doc}-lot")] = lots.Select(x => (object)new
                        {
                            values = x.Lot is { } lot
                                ? new Dictionary<string, object> { [s["批號（空白＝期初未分批）"]] = lot, [s[lotQtyLabel]] = x.Qty }
                                : new Dictionary<string, object> { [s[lotQtyLabel]] = x.Qty }
                        }).ToArray()
                    }
                }]
            }
        });
    }

    /// <summary>審查 R7：分配列選了別的品項的批號，存檔 400（上層過濾，伺服器驗），出庫、入庫都一樣；同品項的批號照存。</summary>
    [Fact]
    public async Task R7_LotOfAnotherItem_Rejected400()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 5, ("LA", 30, 5));
        var other = w with { Item = await w.Rig.ItemAsync("隔熱片") };
        (await SetItemAsync(w.Rig, other.Item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
        await PostedReceiptAsync(other, 5, ("LB", 30, 5));
        var lots = await LotsAsync(w);
        var misc = new Dictionary<string, object>
        {
            ["類型"] = await w.Rig.Opt("misc", "類型", "雜項入"), ["原因"] = await w.Rig.Opt("misc", "原因", "其他"), ["倉庫"] = w.Warehouse
        };
        var s = await w.Rig.F("misc-lot");
        var wrong = await DocResponseAsync(w, "misc", misc, 3, (lots["LB"], 3));
        var body = await wrong.Content.ReadAsStringAsync();
        wrong.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain($"details.{w.Rig.Key("misc-lot")}[0].{s["批號（空白＝期初未分批）"]}");

        var shipLot = await w.Rig.F("shipment-lot");
        var (h, l) = (await w.Rig.F("shipment"), await w.Rig.F("shipment-line"));
        var ship = await _admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["出庫倉"]] = w.Warehouse },
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("shipment-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = 2 },
                    details = new Dictionary<string, object[]> { [w.Rig.Key("shipment-lot")] = [new { values = new Dictionary<string, object> {
                        [shipLot["批號（空白＝期初未分批）"]] = lots["LB"], [shipLot["數量（庫存單位）"]] = 2 } }] }
                }]
            }
        });
        ship.StatusCode.Should().Be(HttpStatusCode.BadRequest, await ship.Content.ReadAsStringAsync());

        await w.Rig.TransitionOk(_admin, await DocAsync(w, "misc", misc, 3, (lots["LA"], 3)), "misc", "已過帳");
    }

    /// <summary>
    /// 審查 R7：開關前的庫存是期初未分批，只能出庫用掉；雜項入、退料、盤盈的分配批號空白，過帳 400（草稿照存）。
    /// 出庫方向（雜項出、盤虧）空白照常過帳。
    /// </summary>
    [Fact]
    public async Task R7_InboundBlankLot_PostRejected_OutboundOpeningAllowed()
    {
        var w = await WorldAsync(opening: 50);
        async Task Blocked(string doc, Dictionary<string, object> header, decimal qty)
        {
            var draft = await DocAsync(w, doc, header, qty, (null, qty));
            var res = await w.Rig.TransitionAsync(_admin, draft, doc, "已過帳");
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{doc}：{body}");
            body.Should().Contain("入庫的批號分配要選批號");
        }
        var other = await w.Rig.Opt("misc", "原因", "其他");
        await Blocked("misc", new() { ["類型"] = await w.Rig.Opt("misc", "類型", "雜項入"), ["原因"] = other, ["倉庫"] = w.Warehouse }, 5);
        await Blocked("issue", new() { ["類型"] = await w.Rig.Opt("issue", "類型", "退料"), ["倉庫"] = w.Warehouse }, 5);
        var count = await w.Rig.Opt("adjust", "原因", "盤點");
        await Blocked("adjust", new() { ["原因"] = count, ["倉庫"] = w.Warehouse }, 3);

        var outbound = await DocAsync(w, "misc", new() { ["類型"] = await w.Rig.Opt("misc", "類型", "雜項出"), ["原因"] = other, ["倉庫"] = w.Warehouse }, 5, (null, 5));
        await w.Rig.TransitionOk(_admin, outbound, "misc", "已過帳");
        var loss = await DocAsync(w, "adjust", new() { ["原因"] = count, ["倉庫"] = w.Warehouse }, -3, (null, -3));
        await w.Rig.TransitionOk(_admin, loss, "adjust", "已過帳");
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(42m);
    }

    /// <summary>
    /// 審查 R9：分配數量依明細品項的庫存單位小數位驗證（位數來源從表頭的品項出發）。件（0 位）分成兩批各 0.5 → 存檔 400，錯誤掛在分配數量；
    /// 雜項出庫的分配一樣；公斤（3 位）的品項 0.5 照存。
    /// </summary>
    [Fact]
    public async Task R9_AllocationQty_FollowsStockUnitDecimals()
    {
        var w = await WorldAsync();
        var res = await ReceiptAsync(w, 1, ("H1", 30, 0.5m), ("H2", 30, 0.5m));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var s = await w.Rig.F("receipt-lot");
        body.Should().Contain($"details.{w.Rig.Key("receipt-lot")}[0].{s["數量（庫存單位）"]}");

        await PostedReceiptAsync(w, 2, ("H1", 30, 2));
        var lot = (await LotsAsync(w))["H1"];
        var misc = await DocResponseAsync(w, "misc", new()
        {
            ["類型"] = await w.Rig.Opt("misc", "類型", "雜項出"), ["原因"] = await w.Rig.Opt("misc", "原因", "其他"), ["倉庫"] = w.Warehouse
        }, 1, (lot, 0.5m));
        misc.StatusCode.Should().Be(HttpStatusCode.BadRequest, await misc.Content.ReadAsStringAsync());

        var kg = w with { Item = await w.Rig.ItemAsync("細砂", unit: "kg") };
        (await SetItemAsync(w.Rig, kg.Item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
        await PostedReceiptAsync(kg, 1, ("K1", 30, 0.5m), ("K2", 30, 0.5m));

        // 匯出往返：表頭起點的位數來源照原樣寫回 $parent.item
        var exported = await _admin.GetAsync($"{Base}/apps/inventory/export");
        var text = await exported.Content.ReadAsStringAsync();
        exported.StatusCode.Should().Be(HttpStatusCode.OK, text);
        var qty = System.Text.Json.Nodes.JsonNode.Parse(text)!["modules"]!.AsArray().Single(m => (string?)m!["code"] == "receipt-lot")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "qty")!;
        qty["config"]!["scaleFrom"]!.ToJsonString().Should().Be("""{"via":["$parent.item","item/item.stockUnit"],"field":"item/unit.decimals"}""");
    }

    /// <summary>
    /// fail-open 修正：倉管看不到品項的「批號控管」旗標，明細上的快照照樣以系統身分帶成 true；沒有分配就過帳 → 400（分配不符），
    /// 不會被當成非批號控管而放行。
    /// </summary>
    [Fact]
    public async Task LotControlledSnapshot_KeeperCannotSeeFlag_StillLotControlled_PostRejected()
    {
        var rig = await OpenAsync(_admin, assignMembers: true);
        var item = await rig.ItemAsync("凝膠墊");
        var wh = await rig.WarehouseAsync("A", "成品倉");
        var customer = await rig.CustomerAsync("晴川商行");
        (await SetItemAsync(rig, item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);

        // 倉管群組看不到品項的批號控管欄位
        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var itemModule = await JsonOf(await _admin.GetAsync($"{Base}/modules/{ItemModule}"));
        var flagId = itemModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "批號控管").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{ItemModule}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = flagId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        var hidden = await _admin.PutAsync($"{Base}/modules/{ItemModule}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        hidden.StatusCode.Should().Be(HttpStatusCode.OK, await hidden.Content.ReadAsStringAsync());

        var keeper = _app.AsUser(Keeper);
        var (h, l) = (await rig.F("shipment"), await rig.F("shipment-line"));
        var created = await keeper.PostAsJsonAsync($"{Base}/modules/{rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = customer, [h["出庫倉"]] = wh },
            details = new Dictionary<string, object[]>
            {
                [rig.Key("shipment-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = 5 } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var doc = await JsonOf(created);
        var line = (await rig.GetAsync(Id(doc))).GetProperty("details").GetProperty(rig.Key("shipment-line"))[0];
        line.GetProperty("values").GetProperty(l["批號控管"]).GetBoolean().Should().BeTrue("快照以系統身分讀品項旗標");

        var posted = await rig.TransitionAsync(keeper, doc, "shipment", "已出貨");
        var body = await posted.Content.ReadAsStringAsync();
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#1 批號分配 0，與數量 5 不符");
    }

    /// <summary>負向（r2 遺留，D-107）：訊息的 <c>{f:項次}</c> 取自操作者看不到的明細欄位時顯示「…」，不外洩值。</summary>
    [Fact]
    public async Task FieldPlaceholder_HiddenLineField_ShownAsEllipsis()
    {
        var rig = await OpenAsync(_admin, assignMembers: true);
        var item = await rig.ItemAsync("凝膠墊");
        var wh = await rig.WarehouseAsync("A", "成品倉");
        var customer = await rig.CustomerAsync("晴川商行");
        (await SetItemAsync(rig, item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);

        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var lineModule = rig.Key("shipment-line");
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{lineModule}"));
        var seqId = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "項次").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{lineModule}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = seqId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        perms["groups"] = new System.Text.Json.Nodes.JsonArray(); // 明細的動作權沿用表頭，只送欄位例外
        perms["users"] = new System.Text.Json.Nodes.JsonArray();
        var put = await _admin.PutAsync($"{Base}/modules/{lineModule}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());

        var keeper = _app.AsUser(Keeper);
        var (h, l) = (await rig.F("shipment"), await rig.F("shipment-line"));
        var created = await keeper.PostAsJsonAsync($"{Base}/modules/{rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = customer, [h["出庫倉"]] = wh },
            details = new Dictionary<string, object[]>
            {
                [lineModule] = [new { values = new Dictionary<string, object> { [l["品項"]] = item, [l["數量"]] = 5 } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var doc = await JsonOf(created);

        var posted = await rig.TransitionAsync(keeper, doc, "shipment", "已出貨");
        var body = await posted.Content.ReadAsStringAsync();
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#… 批號分配 …，與數量 5 不符", "項次同時是分組鍵，{value} 也一併遮罩").And.NotContain("#1 批號分配");

        var asAdmin = await rig.TransitionAsync(_admin, doc, "shipment", "已出貨");
        (await asAdmin.Content.ReadAsStringAsync()).Should().Contain("#1 批號分配 0，與數量 5 不符", "看得到的人照常顯示項次");
    }

    /// <summary>
    /// 審查 R8：效期行為只對效期控管品項生效。開著：過期批號不計入可用、建議依效期；關掉：過期批號計入可用、建議不看效期（依記錄 Id）、
    /// 出貨與領料分配到過期批號照常過帳。
    /// </summary>
    [Fact]
    public async Task R8_ExpiryControlOff_ExpiredLotUsable_SuggestIgnoresExpiry_NotBlocked()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L-OLD", -2, 10));
        await PostedReceiptAsync(w, 4, ("L-FAR", 90, 4));
        await PostedReceiptAsync(w, 4, ("L-NEAR", 30, 4));
        var lots = await LotsAsync(w);
        async Task<decimal> Available() =>
            (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{w.Rig.Key("reserve")}/available?dims={w.Item},{w.Warehouse}"))).GetProperty("available").GetDecimal();
        async Task<List<(long, decimal)>> Suggest(decimal qty)
        {
            var res = await _admin.GetAsync($"{Base}/balances/{w.Rig.Key("move")}/suggest?dims={w.Item},{w.Warehouse}&qty={qty}");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("rows").EnumerateArray().Select(r => (r.GetProperty("dim").GetProperty("id").GetInt64(), r.GetProperty("qty").GetDecimal())).ToList();
        }
        (await Available()).Should().Be(8m);
        (await Suggest(5)).Should().Equal((lots["L-NEAR"], 4m), (lots["L-FAR"], 1m));

        (await SetItemAsync(w.Rig, w.Item, ("效期控管", false))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await Available()).Should().Be(18m, "沒有效期控管，過期批號照常可用");
        (await Suggest(12)).Should().Equal((lots["L-OLD"], 10m), (lots["L-FAR"], 2m));
        var shipment = await DatedShipmentAsync(w, Day(0), 2, lots["L-OLD"], 2);
        await w.Rig.TransitionOk(_admin, shipment, "shipment", "已出貨");
        var issue = await DocAsync(w, "issue", new() { ["類型"] = await w.Rig.Opt("issue", "類型", "領料"), ["倉庫"] = w.Warehouse }, 2, (lots["L-OLD"], 2));
        await w.Rig.TransitionOk(_admin, issue, "issue", "已過帳");
    }

    /// <summary>
    /// onEnter 依賴盤點：領退料單的「日期」是過期領料檢查的比較日期（asOf）、「類型」是它的表頭條件（when）——停用 409、刪除被擋（列出該檢查）。
    /// </summary>
    [Theory]
    [InlineData("日期")]
    [InlineData("類型")]
    public async Task OnEnterHeaderField_CannotDeactivateOrDelete(string label)
    {
        var w = await WorldAsync();
        var issue = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("issue")}"));
        var id = issue.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("id").GetInt64();

        var off = await _admin.PutAsJsonAsync($"{Base}/fields/{id}/status", new { status = "Inactive" });
        var body = await off.Content.ReadAsStringAsync();
        off.IsSuccessStatusCode.Should().BeFalse(body);
        // 「日期」同時是庫存月結（s3b2）的期間依據欄位，兩道守衛誰先擋都算；刪除預檢仍要列出檢查。
        if (label == "日期") body.Should().ContainAny("inv-lot-expired-issue", "庫存月結");

        var preview = await JsonOf(await _admin.GetAsync($"{Base}/fields/{id}/delete-check"));
        preview.GetProperty("canDelete").GetBoolean().Should().BeFalse();
        preview.GetProperty("blockers").EnumerateArray().Should().Contain(b => b.GetProperty("kind").GetString() == "check"
            && b.GetProperty("name").GetString() == "過期批號不能領料", "刪除預檢列出引用它的檢查");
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

    /// <summary>r4 C-05 列印：出貨單、進貨單、調撥單的列印範本在每列明細底下列出批號、效期、數量（T-G57 步驟 4）。</summary>
    [Fact]
    public async Task R4_Print_ShipmentReceiptTransfer_ListLotsUnderLines()
    {
        var w = await WorldAsync();
        var b = await w.Rig.WarehouseAsync("B", "門市倉");
        var receipt = await PostedReceiptAsync(w, 20, ("L2612A", 90, 12), ("L2612B", 120, 8));
        var lots = await LotsAsync(w);
        var shipment = await ShipmentAsync(w, 15, (lots["L2612A"], 12), (lots["L2612B"], 3));
        var transfer = await DocAsync(w, "transfer", new() { ["調出倉"] = w.Warehouse, ["調入倉"] = b }, 4, (lots["L2612B"], 4));

        async Task<string> PrintAsync(JsonElement doc, string key)
        {
            var res = await _admin.GetAsync($"{Base}/records/{Id(doc)}/print/{key}?locale=zh-TW");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return System.Text.RegularExpressions.Regex.Replace(await res.Content.ReadAsStringAsync(), @"(?<=\d)\.0+(?!\d)", "");
        }

        var ship = await PrintAsync(shipment, "inv-ship-sheet");
        ship.Should().Contain("批號：L2612A　效期：" + Day(90) + "　數量：12").And.Contain("批號：L2612B　效期：" + Day(120) + "　數量：3");
        ship.IndexOf("批號：L2612A", StringComparison.Ordinal).Should().BeGreaterThan(ship.IndexOf("<tbody>", StringComparison.Ordinal), "批號列在明細表格裡");

        var recv = await PrintAsync(receipt, "inv-receipt-sheet");
        recv.Should().Contain("批號：L2612A　效期：" + Day(90) + "　數量：12").And.Contain("批號：L2612B　效期：" + Day(120) + "　數量：8");

        var xfer = await PrintAsync(transfer, "inv-transfer-sheet");
        xfer.Should().Contain("批號：L2612B　效期：" + Day(120) + "　數量：4").And.NotContain("L2612A");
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

    /// <summary>出貨單草稿（指定出貨日）：一列，底下一筆批號分配。</summary>
    private static async Task<JsonElement> DatedShipmentAsync(World w, string shipDate, decimal qty, long lot, decimal lotQty)
    {
        var (h, l, s) = (await w.Rig.F("shipment"), await w.Rig.F("shipment-line"), await w.Rig.F("shipment-lot"));
        var res = await w.Rig.Admin.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["出庫倉"]] = w.Warehouse, [h["出貨日期"]] = shipDate },
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("shipment-line")] = [new
                {
                    values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = qty },
                    details = new Dictionary<string, object[]>
                    {
                        [w.Rig.Key("shipment-lot")] = [new { values = new Dictionary<string, object> { [s["批號（空白＝期初未分批）"]] = lot, [s["數量（庫存單位）"]] = lotQty } }]
                    }
                }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, "草稿照存：" + await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>T-G44 步驟 1（D-103 改寫）：過帳時、以單據日期比較；草稿照存，效期由系統帶入；單據日期早於效期就放行。</summary>
    [Fact]
    public async Task TG44_Step1_ExpiredLotBlockedAtPost_ComparedWithShipDate()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L-OLD", -2, 10));
        var lot = (await LotsAsync(w))["L-OLD"];

        var today = await DatedShipmentAsync(w, Day(0), 5, lot, 5);
        var s = await w.Rig.F("shipment-lot");
        var line = today.GetProperty("details").GetProperty(w.Rig.Key("shipment-line"))[0];
        line.GetProperty("details").GetProperty(w.Rig.Key("shipment-lot"))[0].GetProperty("values").GetProperty(s["效期"]).GetString()
            .Should().StartWith(Day(-2), "效期由系統依批號帶入");
        var blocked = await w.Rig.TransitionAsync(_admin, today, "shipment", "已出貨");
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("已過期").And.Contain(Day(-2));

        // 出貨日早於效期（補登前幾天的出貨）：以單據日期比較，不算過期
        var backdated = await DatedShipmentAsync(w, Day(-5), 5, lot, 5);
        await w.Rig.TransitionOk(_admin, backdated, "shipment", "已出貨");
    }

    /// <summary>T-G44 步驟 2：檢查改成提示（warn）後過帳回 409，帶確認重送才過帳（C-07）。</summary>
    [Fact]
    public async Task TG44_Step2_ExpiredCheckSetToWarn_409ThenAcknowledged()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L-OLD", -2, 10));
        var lot = (await LotsAsync(w))["L-OLD"];
        var check = await JsonOf(await _admin.GetAsync($"{Base}/checks/inv-lot-expired-ship"));
        var def = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(check.GetProperty("definition").GetRawText())!;
        def["severity"] = JsonSerializer.SerializeToElement("warn");
        var saved = await _admin.PutAsJsonAsync($"{Base}/checks/inv-lot-expired-ship", new
        {
            key = "inv-lot-expired-ship", name = check.GetProperty("name"), moduleKey = check.GetProperty("moduleKey").GetString(), active = true, definition = def
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());

        var shipment = await DatedShipmentAsync(w, Day(0), 5, lot, 5);
        var warned = await w.Rig.TransitionAsync(_admin, shipment, "shipment", "已出貨");
        var body = await warned.Content.ReadAsStringAsync();
        warned.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("CheckWarning").And.Contain("inv-lot-expired-ship").And.Contain("已過期");

        var f = await w.Rig.F("shipment");
        var req = new HttpRequestMessage(HttpMethod.Put, $"{Base}/records/{Id(shipment)}")
        {
            Content = JsonContent.Create(new
            {
                values = new Dictionary<string, object> { [f["狀態"]] = await w.Rig.Opt("shipment", "狀態", "已出貨") },
                rowVersion = shipment.GetProperty("rowVersion").GetString()
            })
        };
        req.Headers.Add("X-Acknowledge", "inv-lot-expired-ship");
        var acknowledged = await _admin.SendAsync(req);
        acknowledged.StatusCode.Should().Be(HttpStatusCode.OK, await acknowledged.Content.ReadAsStringAsync());
        (await LotMovesAsync(w)).Should().Contain((lot, -5m));
    }

    /// <summary>T-G41 步驟 2：分配合計 1400 與數量 1440 不符，過帳 400 並指出項次與差額；草稿照存。</summary>
    [Fact]
    public async Task TG41_Step2_AllocationNotEqualQty_PostRejected400()
    {
        var w = await WorldAsync();
        var res = await ReceiptAsync(w, 1440, ("L2612A", 90, 720), ("L2612B", 120, 680));
        res.StatusCode.Should().Be(HttpStatusCode.Created, "草稿可以存未分配完的單");
        var posted = await w.Rig.TransitionAsync(_admin, await JsonOf(res), "receipt", "已過帳");
        var body = await posted.Content.ReadAsStringAsync();
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#1 批號分配 1400，與數量 1440 不符");
        (await LotsAsync(w)).Should().BeEmpty("整筆回滾，沒有建批號");
    }

    /// <summary>T-G51 步驟 3：非批號控管品項有分配列，過帳 400。</summary>
    [Fact]
    public async Task TG51_Step3_NonLotItemWithAllocation_PostRejected400()
    {
        var w = await WorldAsync(lotControlled: false);
        var res = await ReceiptAsync(w, 5, ("X1", 30, 5));
        res.StatusCode.Should().Be(HttpStatusCode.Created);
        var posted = await w.Rig.TransitionAsync(_admin, await JsonOf(res), "receipt", "已過帳");
        var body = await posted.Content.ReadAsStringAsync();
        posted.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#1 品項不是批號控管，不能有批號分配");
    }

    /// <summary>領料分配到過期批號：過帳擋下；退料不擋（表頭條件只在類型為領料時評估）。</summary>
    [Fact]
    public async Task ExpiredLot_IssueBlocked_IssueReturnAllowed()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L-OLD", -2, 10));
        var lot = (await LotsAsync(w))["L-OLD"];
        var issue = await DocAsync(w, "issue", new() { ["類型"] = await w.Rig.Opt("issue", "類型", "領料"), ["倉庫"] = w.Warehouse }, 4, (lot, 4));
        var blocked = await w.Rig.TransitionAsync(_admin, issue, "issue", "已過帳");
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("不能領料");
        var back = await DocAsync(w, "issue", new() { ["類型"] = await w.Rig.Opt("issue", "類型", "退料"), ["倉庫"] = w.Warehouse }, 2, (lot, 2));
        await w.Rig.TransitionOk(_admin, back, "issue", "已過帳");
    }

    /// <summary>T-G47 步驟 4：進貨批號分配的批號空白，存檔 400（批號必填；期初未分批只用在出庫類）。</summary>
    [Fact]
    public async Task TG47_Step4_ReceiptLotNoBlank_400()
    {
        var w = await WorldAsync();
        var res = await ReceiptAsync(w, 5, ("", 30, 5));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        var s = await w.Rig.F("receipt-lot");
        body.Should().Contain($"details.{w.Rig.Key("receipt-lot")}[0].{s["批號"]}").And.Contain("此欄位必填");
        (await LotsAsync(w)).Should().BeEmpty();
    }

    private async Task<JsonElement> ConvertAsync(string conversion, JsonElement source, string lineModule, decimal qty)
    {
        var lineId = source.GetProperty("details").GetProperty(lineModule)[0].GetProperty("id").GetInt64();
        var res = await _admin.PostAsJsonAsync($"{Base}/records/{Id(source)}/conversions/{conversion}/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = qty } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        return await JsonOf(await _admin.GetAsync($"{Base}/records/{(body.TryGetProperty("record", out var r) ? r : body).GetProperty("id").GetInt64()}"));
    }

    private static List<JsonElement> SubRows(JsonElement doc, string lineModule, string subModule) =>
        doc.GetProperty("details").GetProperty(lineModule)[0].GetProperty("details").GetProperty(subModule).EnumerateArray().ToList();

    /// <summary>T-G49：銷退轉換依原分配列預填兩列（步驟 1）；退 L1 70 超過原分配 60 擋 400（步驟 2）；採退只帶原進貨的批號（步驟 3）。</summary>
    [Fact]
    public async Task TG49_ReturnLots_PrefilledFromSource_WithinOriginal_OriginalLotsOnly()
    {
        var w = await WorldAsync();
        var receipt = await PostedReceiptAsync(w, 100, ("L1", 30, 60), ("L2", 90, 40));
        var lots = await LotsAsync(w);
        var shipment = await w.Rig.TransitionOk(_admin, await ShipmentAsync(w, 100, (lots["L1"], 60), (lots["L2"], 40)), "shipment", "已出貨");

        // 步驟 1：預填兩列，批號與效期照原分配
        var sreturn = await ConvertAsync("inv-shipment-to-sreturn", shipment, w.Rig.Key("shipment-line"), 100);
        var rs = await w.Rig.F("sreturn-lot");
        var rows = SubRows(sreturn, w.Rig.Key("sreturn-line"), w.Rig.Key("sreturn-lot"));
        rows.Select(x => (Ref(x, rs["批號"]), Num(x, rs["數量（庫存單位）"]))).Should().Equal((lots["L1"], 60m), (lots["L2"], 40m));

        // 步驟 2：L1 改退 70，超過原分配 60
        var line = sreturn.GetProperty("details").GetProperty(w.Rig.Key("sreturn-line"))[0];
        var over = await _admin.PutAsJsonAsync($"{Base}/records/{Id(sreturn)}", new
        {
            values = new Dictionary<string, object>(), rowVersion = sreturn.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("sreturn-line")] = [new { id = Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object>(),
                    details = new Dictionary<string, object[]> { [w.Rig.Key("sreturn-lot")] = [new { id = Id(rows[0]), rowVersion = rows[0].GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object> { [rs["數量（庫存單位）"]] = 70 } }] } }]
            }
        });
        var body = await over.Content.ReadAsStringAsync();
        over.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("退回批號數量 70 超過原分配量 60");

        // 原樣過帳：依分配列記批號入庫
        await w.Rig.TransitionOk(_admin, await w.Rig.GetAsync(Id(sreturn)), "sreturn", "已過帳");
        (await LotMovesAsync(w)).Where(m => m.Qty > 0).Should().Contain([(lots["L1"], 60m), (lots["L2"], 40m)]);

        // 步驟 3：採退轉換只帶原進貨的分配列（批號號碼照原列），過帳時找回同一個批號
        var preturn = await ConvertAsync("inv-receipt-to-preturn", receipt, w.Rig.Key("receipt-line"), 100);
        var ps = await w.Rig.F("preturn-lot");
        SubRows(preturn, w.Rig.Key("preturn-line"), w.Rig.Key("preturn-lot")).Select(x => Str(x, ps["批號"])).Should().Equal("L1", "L2");
        await w.Rig.TransitionOk(_admin, preturn, "preturn", "已過帳");
        (await LotMovesAsync(w)).Where(m => m.Qty < 0).Should().Contain([(lots["L1"], -60m), (lots["L2"], -40m)]);
        (await LotsAsync(w)).Should().HaveCount(2, "採退用原批號，不新建");
    }

    /// <summary>
    /// 審查 R11 原情境：批號 L1 進 10、沒有期初未分批存量，依原進貨單採退 5（分配改成 5）→ 過帳成功、扣在 L1，
    /// 不再扣到空白批號而誤報庫存不足。
    /// </summary>
    [Fact]
    public async Task R11_LotReceipt10_PartialPurchaseReturn5_DeductsFromLot()
    {
        var w = await WorldAsync();
        var receipt = await PostedReceiptAsync(w, 10, ("L1", 90, 10));
        var lots = await LotsAsync(w);

        var preturn = await ConvertAsync("inv-receipt-to-preturn", receipt, w.Rig.Key("receipt-line"), 5);
        var ps = await w.Rig.F("preturn-lot");
        var line = preturn.GetProperty("details").GetProperty(w.Rig.Key("preturn-line"))[0];
        var rows = SubRows(preturn, w.Rig.Key("preturn-line"), w.Rig.Key("preturn-lot"));
        rows.Select(x => Str(x, ps["批號"])).Should().Equal("L1");
        var edited = await _admin.PutAsJsonAsync($"{Base}/records/{Id(preturn)}", new
        {
            values = new Dictionary<string, object>(), rowVersion = preturn.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("preturn-line")] = [new { id = Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object>(),
                    details = new Dictionary<string, object[]> { [w.Rig.Key("preturn-lot")] = [new { id = Id(rows[0]), rowVersion = rows[0].GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object> { [ps["數量（庫存單位）"]] = 5 } }] } }]
            }
        });
        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());

        await w.Rig.TransitionOk(_admin, await w.Rig.GetAsync(Id(preturn)), "preturn", "已過帳");
        var moves = await LotMovesAsync(w);
        moves.Where(m => m.Qty < 0).Should().Equal([(lots["L1"], -5m)]);
        moves.Should().NotContain(m => m.Lot == null, "沒有扣到空白批號");
    }

    // ---- r3 報表（§10.5、§17）：庫存餘額依批號、批號追溯 ----

    private static async Task<HttpResponseMessage> RunReportAsync(HttpClient client, string name)
    {
        var list = await JsonOf(await client.GetAsync($"{Base}/reports"));
        var report = list.EnumerateArray().SingleOrDefault(r => r.GetProperty("name").GetProperty("zh-TW").GetString() == name);
        report.ValueKind.Should().NotBe(JsonValueKind.Undefined, $"找得到報表「{name}」");
        return await client.PostAsJsonAsync($"{Base}/reports/{report.GetProperty("id").GetInt64()}/run", new { });
    }

    private static List<(string[] Labels, decimal Qty)> Groups(JsonElement run) =>
        run.GetProperty("groups").EnumerateArray()
            .Select(g => (g.GetProperty("groupLabels").EnumerateArray().Select(x => x.GetString()!).ToArray(), g.GetProperty("values").GetProperty("qty").GetDecimal()))
            .ToList();

    /// <summary>
    /// T-G47 步驟 1＋§10.5：開批號控管前的 50 件顯示「期初未分批」；效期依今天與品項提醒天數（出廠 30）標已過期、快到期，遠期照日期。
    /// 非批號控管品項不列入（報表條件）。
    /// </summary>
    [Fact]
    public async Task TG47_Step1_LotBalanceReport_OpeningUnassigned_ExpiryMarked()
    {
        var w = await WorldAsync(opening: 50);
        await PostedReceiptAsync(w, 30, ("L-OLD", -1, 10), ("L-SOON", 10, 10), ("L-FAR", 90, 10));
        var plain = await w.Rig.ItemAsync("一般耗材");
        await w.Rig.OpeningAsync(w.Warehouse, plain, 7);

        var res = await RunReportAsync(_admin, "庫存餘額（依批號）");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var run = await JsonOf(res);
        run.GetProperty("state").GetString().Should().Be("ok", body);
        Groups(run).Select(g => (g.Labels[2], g.Labels[3], g.Qty)).Should().BeEquivalentTo(new[]
        {
            ("期初未分批", "（空白）", 50m),
            ("L-OLD", $"{Day(-1)}（已過期）", 10m),
            ("L-SOON", $"{Day(10)}（快到期）", 10m),
            ("L-FAR", Day(90), 10m),
        });
        body.Should().NotContain("一般耗材", "非批號控管品項不列入");
    }

    /// <summary>出貨用掉部分批號後餘額跟著扣；分配異動沒有單據數量（D-101），報表以庫存單位數量加總，不受影響。</summary>
    [Fact]
    public async Task LotTraceReport_GroupsBySourceDocument_OpeningUnassigned()
    {
        var w = await WorldAsync(opening: 20);
        await PostedReceiptAsync(w, 10, ("L1", 60, 10));
        var lots = await LotsAsync(w);
        var shipment = await ShipmentAsync(w, 9, (lots["L1"], 4), (null, 5));
        await w.Rig.TransitionOk(_admin, shipment, "shipment", "已出貨");

        var run = await JsonOf(await RunReportAsync(_admin, "批號追溯"));
        run.GetProperty("state").GetString().Should().Be("ok");
        var groups = Groups(run);
        groups.Where(g => g.Labels[0] == "L1").Select(g => g.Qty).Should().BeEquivalentTo([10m, -4m]);
        groups.Where(g => g.Labels[0] == "L1").Select(g => g.Labels[1]).Distinct().Should().HaveCount(2, "進貨與出貨各一張來源單據");
        groups.Where(g => g.Labels[0] == "期初未分批").Sum(g => g.Qty).Should().Be(15m);

        var balance = Groups(await JsonOf(await RunReportAsync(_admin, "庫存餘額（依批號）")));
        balance.Single(g => g.Labels[2] == "L1").Qty.Should().Be(6m);
    }

    /// <summary>
    /// 非管理員反例：沒被分享的使用者找不到報表；倉管看得到報表，但批號效期欄位被設為隱藏時整張擋下，不帶出效期。
    /// </summary>
    [Fact]
    public async Task LotBalanceReport_NonAdmin_UnsharedHidden_HiddenExpiryBlocksReport()
    {
        var w = await WorldAsync(members: true);
        await PostedReceiptAsync(w, 10, ("L1", 60, 10));

        var keeper = _app.AsUser(Keeper);
        var ok = await JsonOf(await RunReportAsync(keeper, "庫存餘額（依批號）"));
        ok.GetProperty("state").GetString().Should().Be("ok", "倉管在分享群組裡");
        Groups(ok).Single().Labels[2].Should().Be("L1");

        var outsider = _app.AsUser("planner01");
        var list = await JsonOf(await outsider.GetAsync($"{Base}/reports"));
        list.EnumerateArray().Should().NotContain(r => r.GetProperty("name").GetProperty("zh-TW").GetString() == "庫存餘額（依批號）");

        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var lotModule = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}"));
        var expiryId = lotModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "效期").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = expiryId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        var hidden = await _admin.PutAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        hidden.StatusCode.Should().Be(HttpStatusCode.OK, await hidden.Content.ReadAsStringAsync());

        var blockedRes = await RunReportAsync(keeper, "庫存餘額（依批號）");
        var blockedBody = await blockedRes.Content.ReadAsStringAsync();
        if (blockedRes.StatusCode == HttpStatusCode.OK)
            (await JsonOf(blockedRes)).GetProperty("state").GetString().Should().NotBe("ok", blockedBody);
        blockedBody.Should().NotContain(Day(60), "看不到的效期不能從報表帶出");
    }

    // ---- r3 存檔時自動分配（§10.4）----

    private async Task<List<(long? Lot, decimal Qty)>> SubOfAsync(World w, JsonElement doc, string module)
    {
        var s = await w.Rig.F($"{module}-lot");
        var lotLabel = "批號（空白＝期初未分批）";
        var qtyLabel = module == "adjust" ? "數量（庫存單位，增正減負）" : "數量（庫存單位）";
        var full = await w.Rig.GetAsync(Id(doc));
        return SubRows(full, w.Rig.Key($"{module}-line"), w.Rig.Key($"{module}-lot"))
            .Select(r => (Ref(r, s[lotLabel]), Num(r, s[qtyLabel]) ?? 0)).ToList();
    }

    /// <summary>§10.4：出貨明細存檔時沒有分配列，依先到期先出自動填（L1 效期較早先用完，再用 L2），過帳照常。</summary>
    [Fact]
    public async Task AutoFill_ShipmentWithoutAllocation_FilledByEarliestExpiry_ThenPosts()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 80, ("L2", 90, 80));
        await PostedReceiptAsync(w, 60, ("L1", 30, 60));
        var lots = await LotsAsync(w);
        var shipment = await ShipmentAsync(w, 100);
        (await SubOfAsync(w, shipment, "shipment")).Should().Equal((lots["L1"], 60m), (lots["L2"], 40m));
        await w.Rig.TransitionOk(_admin, shipment, "shipment", "已出貨");
        (await w.Rig.BalanceAsync(w.Item, w.Warehouse)).Should().Be(40m);
    }

    /// <summary>庫存不夠時只填得到的部分，過帳由分配檢查擋下；送了分配列就照送的存，不覆蓋。</summary>
    [Fact]
    public async Task AutoFill_PartialWhenShort_PostBlocked_SentRowsKept()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L1", 30, 10));
        var shortDoc = await ShipmentAsync(w, 15);
        (await SubOfAsync(w, shortDoc, "shipment")).Should().Equal(((await LotsAsync(w))["L1"], 10m));
        var res = await w.Rig.TransitionAsync(_admin, shortDoc, "shipment", "已出貨");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("#1 批號分配 10，與數量 15 不符");

        await PostedReceiptAsync(w, 5, ("L2", 60, 5));
        var chosen = await ShipmentAsync(w, 3, ((await LotsAsync(w))["L2"], 3));
        (await SubOfAsync(w, chosen, "shipment")).Should().Equal(((await LotsAsync(w))["L2"], 3m));
    }

    /// <summary>
    /// 盤虧（數量負）依建議填負數；盤盈不填。雜項只有「雜項出」填，雜項入不填（套件宣告的成立條件）。非批號控管品項不填。
    /// </summary>
    [Fact]
    public async Task AutoFill_AdjustLossNegative_GainAndMiscInNotFilled_NonLotItemNotFilled()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 20, ("L1", 30, 20));
        var lots = await LotsAsync(w);
        var count = await w.Rig.Opt("adjust", "原因", "盤點");
        var loss = await DocAsync(w, "adjust", new() { ["原因"] = count, ["倉庫"] = w.Warehouse }, -3);
        (await SubOfAsync(w, loss, "adjust")).Should().Equal((lots["L1"], -3m));
        await w.Rig.TransitionOk(_admin, loss, "adjust", "已過帳");
        var gain = await DocAsync(w, "adjust", new() { ["原因"] = count, ["倉庫"] = w.Warehouse }, 2);
        (await SubOfAsync(w, gain, "adjust")).Should().BeEmpty();

        var other = await w.Rig.Opt("misc", "原因", "其他");
        var miscOut = await DocAsync(w, "misc", new() { ["類型"] = await w.Rig.Opt("misc", "類型", "雜項出"), ["原因"] = other, ["倉庫"] = w.Warehouse }, 4);
        (await SubOfAsync(w, miscOut, "misc")).Should().Equal((lots["L1"], 4m));
        var miscIn = await DocAsync(w, "misc", new() { ["類型"] = await w.Rig.Opt("misc", "類型", "雜項入"), ["原因"] = other, ["倉庫"] = w.Warehouse }, 4);
        (await SubOfAsync(w, miscIn, "misc")).Should().BeEmpty();

        var plain = w with { Item = await w.Rig.ItemAsync("一般耗材") };
        await w.Rig.OpeningAsync(w.Warehouse, plain.Item, 9);
        var plainShip = await ShipmentAsync(plain, 5);
        (await SubOfAsync(w, plainShip, "shipment")).Should().BeEmpty();
    }

    /// <summary>
    /// 非管理員反例：倉管看不到批號的效期（建議的排序欄位）時，建議 fail closed，存檔不自動填（不透露排序），單據照存。
    /// 改明細列而不送子表時，已有的分配列不會被重填。
    /// </summary>
    [Fact]
    public async Task AutoFill_KeeperCannotSeeSortField_NotFilled_ExistingRowsNotRefilled()
    {
        var w = await WorldAsync(members: true);
        await PostedReceiptAsync(w, 10, ("L1", 30, 10));
        var lots = await LotsAsync(w);

        var first = await ShipmentAsync(w, 4);
        (await SubOfAsync(w, first, "shipment")).Should().Equal((lots["L1"], 4m));
        var f = await w.Rig.F("shipment-line");
        var full = await w.Rig.GetAsync(Id(first));
        var line = full.GetProperty("details").GetProperty(w.Rig.Key("shipment-line"))[0];
        var edit = await _admin.PutAsJsonAsync($"{Base}/records/{Id(first)}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = full.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("shipment-line")] = [new { id = Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [f["數量"]] = 6 } }]
            }
        });
        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());
        (await SubOfAsync(w, first, "shipment")).Should().Equal((lots["L1"], 4m));   // 已有分配列就不重填

        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var lotModule = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}"));
        var expiryId = lotModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "效期").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = expiryId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        (await _admin.PutAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var keeper = _app.AsUser(Keeper);
        var (h, l) = (await w.Rig.F("shipment"), await w.Rig.F("shipment-line"));
        var created = await keeper.PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["出庫倉"]] = w.Warehouse },
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("shipment-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = w.Item, [l["數量"]] = 2 } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        (await SubOfAsync(w, await JsonOf(created), "shipment")).Should().BeEmpty("建議 fail closed，不自動填");
    }

    /// <summary>
    /// 最終審查 F權2（D-128）：事件效果在系統身分下寫入時，自動分配的建議查詢仍以原操作者解析讀權、範圍與遮罩。
    /// 倉管看不到批號效期（建議的排序欄位）：在系統身分底下以倉管為目前使用者呼叫自動分配，不能填出分配列。
    /// 管理員同樣的呼叫會填（對照組，證明輸入本身會觸發自動分配）。
    /// </summary>
    [Fact]
    public async Task FP2_SystemIdentity_AutoFillResolvesSuggestionAsOperator()
    {
        var w = await WorldAsync(members: true);
        await PostedReceiptAsync(w, 10, ("L1", 30, 10));
        var shipment = await ShipmentAsync(w, 4);
        var full = await w.Rig.GetAsync(Id(shipment));
        var lineId = Id(full.GetProperty("details").GetProperty(w.Rig.Key("shipment-line"))[0]);

        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var lotModule = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}"));
        var expiryId = lotModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "效期").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = expiryId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        (await _admin.PutAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.OK);

        async Task<bool> FillsAsync(string user, bool asSystem)
        {
            using var scope = _app.Services.CreateScope();
            var sp = scope.ServiceProvider;
            var mods = sp.GetRequiredService<DynamicModules.Domain.Repositories.Dynamic.IModuleRepository>();
            var recs = sp.GetRequiredService<DynamicModules.Domain.Repositories.Dynamic.IRecordRepository>();
            var line = (await mods.GetByKeyAsync(w.Rig.Key("shipment-line"), includeChildren: true, default))!;
            var sub = (await mods.GetByKeyAsync(w.Rig.Key("shipment-lot"), includeChildren: true, default))!;
            var lineValues = DynamicModules.Application.Dynamic.RecordService.RecordValueProcessor.Parse((await recs.GetAsync(lineId, default))!.ValuesJson);
            var headerValues = DynamicModules.Application.Dynamic.RecordService.RecordValueProcessor.Parse((await recs.GetAsync(Id(shipment), default))!.ValuesJson);
            using var acting = DynamicModules.Application.Common.Acting.ActingScope.Begin(user);
            using var system = asSystem ? sp.GetRequiredService<DynamicModules.Application.Common.Security.ISystemIdentity>().Enter(null) : null;
            var rows = await sp.GetRequiredService<DynamicModules.Application.Dynamic.RecordService.SubLineAutoFill>().AddAsync(
                line, [sub], null, lineValues, null,
                () => Task.FromResult<IReadOnlyDictionary<string, JsonElement?>>(headerValues), default);
            return rows?.GetValueOrDefault(sub.Key) is { Count: > 0 };
        }

        (await FillsAsync("admin", asSystem: false)).Should().BeTrue("對照組：管理員會填");
        (await FillsAsync(Keeper, asSystem: false)).Should().BeFalse("倉管看不到排序欄位");
        (await FillsAsync(Keeper, asSystem: true)).Should().BeFalse("事件的系統身分不能替倉管取得建議");
    }

    /// <summary>
    /// 最終審查 F前2：到期標示由餘額分錄「before 排除條件」的 soonDays 門檻驅動（通用設定，核心不認效期），查詢時計算。
    /// 批號列表、建議回應的維度、出貨單巢狀子表列都帶 dueState（已過期 expired、剩餘天數 ≤ 品項提醒天數 soon、其餘不帶）；
    /// 倉管看不到批號的效期時三處都不帶（不能反推）。
    /// </summary>
    [Fact]
    public async Task FF2_DueState_LotListSuggestionSubRows_MaskedWhenDateHidden()
    {
        var w = await WorldAsync(members: true);
        await PostedReceiptAsync(w, 10, ("L1", 10, 10));
        await PostedReceiptAsync(w, 10, ("L2", 90, 10));
        await PostedReceiptAsync(w, 5, ("L0", -3, 5));
        var lots = await LotsAsync(w);
        async Task<Dictionary<long, string?>> ListAsync(HttpClient c)
        {
            var res = await c.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/records/paged?pageSize=200");
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("items").EnumerateArray()
                .ToDictionary(Id, x => x.TryGetProperty("dueState", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null);
        }
        var list = await ListAsync(_admin);
        (list[lots["L0"]], list[lots["L1"]], list[lots["L2"]]).Should().Be(("expired", "soon", (string?)null));

        var suggest = await JsonOf(await _admin.GetAsync($"{Base}/balances/{w.Rig.Key("move")}/suggest?dims={w.Item},{w.Warehouse}&qty=15"));
        suggest.GetProperty("rows").EnumerateArray()
            .Select(r => (r.GetProperty("dim").GetProperty("id").GetInt64(), r.GetProperty("dim").TryGetProperty("dueState", out var s) ? s.GetString() : null))
            .Should().Equal((lots["L1"], "soon"), (lots["L2"], (string?)null));

        var shipment = await ShipmentAsync(w, 15);
        var subs = SubRows(await w.Rig.GetAsync(Id(shipment)), w.Rig.Key("shipment-line"), w.Rig.Key("shipment-lot"));
        subs.Select(r => r.TryGetProperty("dueState", out var s) ? s.GetString() : null).Should().Equal("soon", null);

        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var lotModule = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}"));
        var expiryId = lotModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "效期").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = expiryId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        (await _admin.PutAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var keeper = _app.AsUser(Keeper);
        (await ListAsync(keeper)).Values.Should().AllSatisfy(s => s.Should().BeNull("倉管看不到效期，不能帶出到期狀態"));
        var keeperDoc = await keeper.GetAsync($"{Base}/records/{Id(shipment)}");
        keeperDoc.StatusCode.Should().Be(HttpStatusCode.OK, await keeperDoc.Content.ReadAsStringAsync());
        SubRows(await JsonOf(keeperDoc), w.Rig.Key("shipment-line"), w.Rig.Key("shipment-lot"))
            .Should().AllSatisfy(r => r.TryGetProperty("dueState", out var s).Should().BeFalse(r.GetRawText()));
    }

    /// <summary>#594：批號列表（每筆各指一個品項）與出貨單子表列（每列各指一個批號）的到期標示，查詢次數不隨列數成長，標示不變。</summary>
    [Fact]
    public async Task Issue594_DueState_WithoutAQueryPerRow()
    {
        using var app = new TestApp();
        var count = new ReadCounter();
        app.Interceptors.Add(count);
        var admin = app.AsUser();
        var rig = await OpenAsync(admin);
        var w = new World(rig, 0, await rig.WarehouseAsync("A", "成品倉"), await rig.CustomerAsync("晴川商行"), await rig.SupplierAsync("森和材料"));
        var n = 0;
        // 一個新品項進三批：已過期、快到期、還久
        async Task<World> AddItemAsync()
        {
            var item = w with { Item = await rig.ItemAsync($"凝膠墊{++n}") };
            (await SetItemAsync(rig, item.Item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
            (await SetItemAsync(rig, item.Item, ("效期控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
            await PostedReceiptAsync(item, 30, ($"E{n}", -3, 10), ($"S{n}", 10, 10), ($"N{n}", 90, 10));
            return item;
        }
        static string? Due(JsonElement x) => x.TryGetProperty("dueState", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        async Task<(int Count, List<JsonElement> Items)> ListAsync()
        {
            async Task<List<JsonElement>> Read() => [.. (await GetOkAsync(app, admin, $"{Base}/modules/{rig.Key("lot")}/records/paged?pagesSize=200"))
                .GetProperty("items").EnumerateArray().OrderBy(Id)];
            await Read();   // 排除第一次載入的快取
            count.Reset();
            var items = await Read();
            return (count.Count, items);
        }
        async Task<(int Count, List<string?> Due)> SubRowsAsync(World x, params long[] lots)
        {
            var shipment = Id(await ShipmentAsync(x, lots.Length, [.. lots.Select(l => ((long?)l, 1m))]));
            await rig.GetAsync(shipment);
            count.Reset();
            var read = await rig.GetAsync(shipment);
            return (count.Count, SubRows(read, rig.Key("shipment-line"), rig.Key("shipment-lot")).Select(Due).ToList());
        }
        string?[] each = ["expired", "soon", null];

        await AddItemAsync();
        await AddItemAsync();
        var few = await ListAsync();
        var last = w;
        for (var i = 0; i < 3; i++) last = await AddItemAsync();
        var many = await ListAsync();

        few.Items.Select(Due).Should().Equal([.. each, .. each]);
        many.Items.Select(Due).Should().Equal(Enumerable.Repeat(each, 5).SelectMany(x => x));
        many.Count.Should().Be(few.Count, "6 個批號與 15 個批號");

        // 同一品項六個批號：子表列各指一個
        await PostedReceiptAsync(last, 30, ("X1", 10, 10), ("X2", 90, 10), ("X3", 10, 10));
        var f = await rig.F("lot");
        var own = (await ListAsync()).Items.Where(x => Ref(x, f["品項"]) == last.Item && Due(x) != "expired").Select(Id).ToList();
        own.Should().HaveCount(5);
        var two = await SubRowsAsync(last, [.. own.Take(2)]);
        var five = await SubRowsAsync(last, [.. own]);

        two.Due.Should().Equal("soon", null);
        five.Due.Should().Equal("soon", null, "soon", null, "soon");
        five.Count.Should().Be(two.Count, "2 列與 5 列子表列");

        // 建議分批（#594 第二輪）：候選批號的標題與到期標示也一次查回，順序與數量不變
        async Task<(int Count, List<(string? Title, string? Due, decimal Qty)> Rows)> SuggestAsync(int qty)
        {
            async Task<JsonElement> Read() => await GetOkAsync(app, admin, $"{Base}/balances/{rig.Key("move")}/suggest?dims={last.Item},{w.Warehouse}&qty={qty}");
            await Read();
            count.Reset();
            var read = await Read();
            return (count.Count, [.. read.GetProperty("rows").EnumerateArray()
                .Select(r => (r.GetProperty("dim").GetProperty("title").GetString(), Due(r.GetProperty("dim")), r.GetProperty("qty").GetDecimal()))]);
        }
        var oneLot = await SuggestAsync(5);
        var allLots = await SuggestAsync(45);

        oneLot.Rows.Should().Equal(("S5", "soon", 5m));
        allLots.Rows.Should().Equal(("S5", "soon", 10m), ("X1", "soon", 10m), ("X3", "soon", 10m), ("N5", null, 10m), ("X2", null, 5m));
        allLots.Count.Should().Be(oneLot.Count, "1 個與 5 個候選批號");
    }

    private sealed class ReadCounter : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private int _count;
        public int Count => _count;
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _count);
            return ValueTask.FromResult(result);
        }
    }

    // ---- fix2 N11：設計器保存不能清掉 onEnter、subLines ----

    /// <summary>
    /// 現有編輯器重建 definition 時不帶 onEnter、subLines：沒帶保留原值；帶了不同（含清掉子表轉換、新建時帶）回 400。
    /// </summary>
    [Fact]
    public async Task N11_DesignerSave_OmittedOnEnterAndSubLinesKept_DifferentRejected()
    {
        await WorldAsync();
        // 檢查：過期批號不能出貨（onEnter）
        var check = (await JsonOf(await _admin.GetAsync($"{Base}/checks"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("onEnter", out var e) && e.ValueKind == JsonValueKind.Object);
        var key = check.GetProperty("key").GetString()!;
        var original = check.GetProperty("definition").GetProperty("onEnter").GetRawText();
        System.Text.Json.Nodes.JsonObject CheckBody(Action<System.Text.Json.Nodes.JsonObject> edit)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(check.GetRawText())!.AsObject();
            node.Remove("notices");
            edit(node["definition"]!.AsObject());
            return node;
        }
        var omitted = await _admin.PutAsJsonAsync($"{Base}/checks/{key}", CheckBody(d => d.Remove("onEnter")));
        omitted.StatusCode.Should().Be(HttpStatusCode.OK, await omitted.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/checks/{key}"))).GetProperty("definition").GetProperty("onEnter").GetRawText().Should().Be(original);
        var changed = await _admin.PutAsJsonAsync($"{Base}/checks/{key}", CheckBody(d => d["onEnter"]!["states"] = new System.Text.Json.Nodes.JsonArray()));
        changed.StatusCode.Should().Be(HttpStatusCode.BadRequest, await changed.Content.ReadAsStringAsync());
        var created = CheckBody(_ => { });
        created["key"] = key + "-copy";
        (await _admin.PostAsJsonAsync($"{Base}/checks", created)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 轉換：採退或銷退的子表轉換
        var conversion = (await JsonOf(await _admin.GetAsync($"{Base}/conversions"))).EnumerateArray()
            .First(c => c.GetProperty("definition").TryGetProperty("lines", out var l) && l.ValueKind == JsonValueKind.Object
                && l.TryGetProperty("subLines", out var sl) && sl.ValueKind == JsonValueKind.Object);
        var ckey = conversion.GetProperty("key").GetString()!;
        var subLines = conversion.GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText();
        System.Text.Json.Nodes.JsonObject ConvBody(Action<System.Text.Json.Nodes.JsonObject> edit)
        {
            var node = System.Text.Json.Nodes.JsonNode.Parse(conversion.GetRawText())!.AsObject();
            node.Remove("id");
            edit(node["definition"]!["lines"]!.AsObject());
            return node;
        }
        var keptRes = await _admin.PutAsJsonAsync($"{Base}/conversions/{ckey}", ConvBody(l => l.Remove("subLines")));
        keptRes.StatusCode.Should().Be(HttpStatusCode.OK, await keptRes.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync($"{Base}/conversions/{ckey}"))).GetProperty("definition").GetProperty("lines").GetProperty("subLines").GetRawText()
            .Should().Be(subLines);
        var diff = await _admin.PutAsJsonAsync($"{Base}/conversions/{ckey}", ConvBody(l => l["subLines"]!["copy"] = new System.Text.Json.Nodes.JsonArray()));
        diff.StatusCode.Should().Be(HttpStatusCode.BadRequest, await diff.Content.ReadAsStringAsync());
        var newConv = ConvBody(_ => { });
        newConv["key"] = ckey + "-copy";
        (await _admin.PostAsJsonAsync($"{Base}/conversions", newConv)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
    // ---- fix2 N5、N6：過帳判斷用後端權威值 ----

    /// <summary>
    /// fix2 N5（D-131）：倉管看不到批號效期，手動分配已過期的批號；分配列的效期快照仍以系統身分帶入，過帳照樣擋下過期。
    /// 「看不到效期」不能當成「沒有效期」。建單是非管理員（倉管），過帳由管理員送。
    /// </summary>
    [Fact]
    public async Task N5_KeeperCannotSeeExpiry_ExpiredLotStillBlockedAtPost()
    {
        var w = await WorldAsync(members: true);
        await PostedReceiptAsync(w, 10, ("L-OLD", -2, 10));
        var lot = (await LotsAsync(w))["L-OLD"];

        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var keeperGroup = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "庫存倉管").GetProperty("id").GetInt64();
        var lotModule = await JsonOf(await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}"));
        var expiryId = lotModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(x => x.GetProperty("label").GetProperty("zh-TW").GetString() == "效期").GetProperty("id").GetInt64();
        var perms = System.Text.Json.Nodes.JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions")).Content.ReadAsStringAsync())!;
        perms["fields"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["fieldId"] = expiryId, ["groupId"] = keeperGroup, ["access"] = "hidden" });
        (await _admin.PutAsync($"{Base}/modules/{w.Rig.Key("lot")}/permissions",
            new StringContent(perms.ToJsonString(), System.Text.Encoding.UTF8, "application/json"))).StatusCode.Should().Be(HttpStatusCode.OK);

        var (h, l, s) = (await w.Rig.F("shipment"), await w.Rig.F("shipment-line"), await w.Rig.F("shipment-lot"));
        var created = await _app.AsUser(Keeper).PostAsJsonAsync($"{Base}/modules/{w.Rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = w.Customer, [h["出庫倉"]] = w.Warehouse, [h["出貨日期"]] = Day(0) },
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
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var shipment = await w.Rig.GetAsync(Id(await JsonOf(created)));
        var blocked = await w.Rig.TransitionAsync(_admin, shipment, "shipment", "已出貨");
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("已過期");
    }

    /// <summary>
    /// fix2 N6（D-132）：品項還不是批號控管時建的進貨草稿，之後開啟批號控管再過帳——分配檢查與異動分流讀同一份明細快照，
    /// 照非批號過帳、記成未分批的入庫，不會「過帳成功卻沒有入庫量」。
    /// </summary>
    [Fact]
    public async Task N6_DraftBeforeLotControlEnabled_PostsAsUnassigned_StockNotLost()
    {
        var w = await WorldAsync(lotControlled: false);
        var draft = await ReceiptAsync(w, 10);
        draft.StatusCode.Should().Be(HttpStatusCode.Created, await draft.Content.ReadAsStringAsync());
        (await SetItemAsync(w.Rig, w.Item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);

        await w.Rig.TransitionOk(w.Rig.Admin, await w.Rig.GetAsync(Id(await JsonOf(draft))), "receipt", "已過帳");
        (await LotMovesAsync(w)).Should().Equal(new (long?, decimal)[] { (null, 10m) });
    }
    /// <summary>
    /// fix2 N8：公斤（3 位）品項的進貨草稿分兩批各 0.5；把明細品項改成件（0 位）、不送子表 →
    /// 既有分配列依新品項重驗位數，存檔 400，不會留下兩筆半件。
    /// </summary>
    [Fact]
    public async Task N8_LineItemChangedToZeroDecimalUnit_UnsentAllocationsRevalidated()
    {
        var w = await WorldAsync();
        var kg = w with { Item = await w.Rig.ItemAsync("細砂", unit: "kg") };
        (await SetItemAsync(w.Rig, kg.Item, ("批號控管", true))).StatusCode.Should().Be(HttpStatusCode.OK);
        var created = await ReceiptAsync(kg, 1, ("K1", 30, 0.5m), ("K2", 30, 0.5m));
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());

        var full = await w.Rig.GetAsync(Id(await JsonOf(created)));
        var line = full.GetProperty("details").GetProperty(w.Rig.Key("receipt-line"))[0];
        var l = await w.Rig.F("receipt-line");
        var edit = await _admin.PutAsJsonAsync($"{Base}/records/{Id(full)}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = full.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("receipt-line")] = [new { id = Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [l["品項"]] = w.Item } }]
            }
        });
        var body = await edit.Content.ReadAsStringAsync();
        edit.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(w.Rig.Key("receipt-lot"));
    }
    /// <summary>
    /// fix2 N10（D-133）：退回依〔品項、批號〕找回原批號（D-111），所以批號被引用（已有異動或分配）後，批號文字與品項都不能改——
    /// 改名成功的話，之後新建同名批號會讓退回扣錯批次。另一個品項仍可改（例：備註）。
    /// </summary>
    [Fact]
    public async Task N10_ReferencedLot_LotNoAndItemLocked_OtherFieldsEditable()
    {
        var w = await WorldAsync();
        await PostedReceiptAsync(w, 10, ("L1", 30, 10));
        var lotId = (await LotsAsync(w))["L1"];
        var other = await w.Rig.ItemAsync("其他品項");
        var f = await w.Rig.F("lot");

        async Task<HttpResponseMessage> EditAsync(string label, object value)
        {
            var current = await w.Rig.GetAsync(lotId);
            return await _admin.PutAsJsonAsync($"{Base}/records/{lotId}", new
            {
                values = new Dictionary<string, object> { [f[label]] = value },
                rowVersion = current.GetProperty("rowVersion").GetString()
            });
        }
        var renamed = await EditAsync("批號", "L2");
        renamed.StatusCode.Should().Be(HttpStatusCode.Conflict, await renamed.Content.ReadAsStringAsync());
        var moved = await EditAsync("品項", other);
        moved.StatusCode.Should().Be(HttpStatusCode.Conflict, await moved.Content.ReadAsStringAsync());
        var noted = await EditAsync("備註", "虛構備註");
        noted.StatusCode.Should().Be(HttpStatusCode.OK, await noted.Content.ReadAsStringAsync());
    }
    /// <summary>
    /// fix2 N9（D-134）：L1 進 10，第一次採退 5（預填 10 改成 5）過帳；第二次採退剩下的 5 → 預填扣掉已退量只帶 5，
    /// 草稿建得起來、過帳後 L1 歸零。已取消的退回不算已退量。
    /// </summary>
    [Fact]
    public async Task N9_SecondPartialReturn_PrefillDeductsReturned_Creates()
    {
        var w = await WorldAsync();
        var receipt = await PostedReceiptAsync(w, 10, ("L1", 90, 10));
        var lots = await LotsAsync(w);
        var ps = await w.Rig.F("preturn-lot");

        var first = await ConvertAsync("inv-receipt-to-preturn", receipt, w.Rig.Key("receipt-line"), 5);
        var line = first.GetProperty("details").GetProperty(w.Rig.Key("preturn-line"))[0];
        var rows = SubRows(first, w.Rig.Key("preturn-line"), w.Rig.Key("preturn-lot"));
        rows.Select(x => Num(x, ps["數量（庫存單位）"])).Should().Equal(10m);
        var edited = await _admin.PutAsJsonAsync($"{Base}/records/{Id(first)}", new
        {
            values = new Dictionary<string, object>(), rowVersion = first.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [w.Rig.Key("preturn-line")] = [new { id = Id(line), rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object>(),
                    details = new Dictionary<string, object[]> { [w.Rig.Key("preturn-lot")] = [new { id = Id(rows[0]), rowVersion = rows[0].GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object> { [ps["數量（庫存單位）"]] = 5 } }] } }]
            }
        });
        edited.StatusCode.Should().Be(HttpStatusCode.OK, await edited.Content.ReadAsStringAsync());
        await w.Rig.TransitionOk(_admin, await w.Rig.GetAsync(Id(first)), "preturn", "已過帳");

        var second = await ConvertAsync("inv-receipt-to-preturn", receipt, w.Rig.Key("receipt-line"), 5);
        SubRows(second, w.Rig.Key("preturn-line"), w.Rig.Key("preturn-lot")).Select(x => (Str(x, ps["批號"]), Num(x, ps["數量（庫存單位）"])))
            .Should().Equal(("L1", 5m));
        await w.Rig.TransitionOk(_admin, second, "preturn", "已過帳");
        (await LotMovesAsync(w)).Where(m => m.Qty < 0).Should().Equal([(lots["L1"], -5m), (lots["L1"], -5m)]);
    }
}
