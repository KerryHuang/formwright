using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb3 訂單轉出貨（設計 2026-11-29-pb3-purchase-inventory-design.md D-06～D-08、D-12、TD-04）：庫存對銷售的整合轉換 fromSales、
/// 只轉實物列、剩餘量、取消後釋放、查詢群組不代授權限、只開一個積木包（鐵則 4），以及生產不再有出貨單。
/// 倉管 floor01 屬庫存倉管（加上銷售查詢）、業務 sales01 屬銷售業務、主管 manager01 屬銷售主管與庫存主管。
/// </summary>
public abstract class OrderToShipmentTests : IDisposable
{
    private const string Conversion = "inv-order-to-shipment";
    private readonly TestApp _app = new();
    private readonly R _sales;
    private readonly HttpClient _admin;

    public OrderToShipmentTests()
    {
        _sales = new R(_app);
        _admin = _sales.Admin;
    }

    public void Dispose() => _app.Dispose();

    private string StatusOf(string appKey, string code)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == appKey).Id;
        return db.Set<AppIntegration>().AsNoTracking().Single(x => x.AppId == appId && x.Code == code).Status;
    }

    /// <summary>整合登記的轉換 id（所有整合裡 ConversionIds 該代號的那一筆，只允許一個擁有者登記）。</summary>
    private long RegisteredConversionId(string appKey, string conversionKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == appKey).Id;
        return db.Set<AppIntegration>().AsNoTracking().Where(x => x.AppId == appId).AsEnumerable()
            .Select(x => IntegrationItems.TryParse(x.ItemsJson)).Single(i => i is not null && i.ConversionIds.ContainsKey(conversionKey))!.ConversionIds[conversionKey];
    }

    private static string? Zh(JsonElement i18n) => i18n.GetProperty("zh-TW").GetString();

    private sealed record Setup(InventoryRig Rig, long Main, long A100, long Service, long Customer);

    /// <summary>開銷售與庫存（不開採購）；主倉 A-100 期初 10。<paramref name="keeperSalesViewer"/> 為 true 時倉管加進銷售查詢。</summary>
    private async Task<Setup> OpenAsync(bool keeperSalesViewer = true, object? inventoryGroupMap = null)
    {
        await _sales.OpenAsync("sales");
        var rig = await InventoryRig.OpenAsync(_admin, purchase: false, groupMap: inventoryGroupMap);
        if (keeperSalesViewer) await _sales.AddMemberAsync("銷售查詢", Keeper);
        var main = await rig.WarehouseAsync("WH-A", "主倉");
        var a100 = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        var service = await ApiTestKit.ItemAsync(_admin, "安裝服務", no: "SV-001", price: 500, cost: 300, unit: "式", type: "服務");
        await rig.OpeningAsync(main, a100, 10);
        return new Setup(rig, main, a100, service, await PartnerAsync(_admin, "晨曦機械"));
    }

    /// <summary>訂單：每列（品項、數量、單價 120）；<paramref name="confirm"/> 為 true 時改成已確認。回傳訂單與依 Id 排序的明細列。</summary>
    private async Task<(JsonElement Order, List<JsonElement> Rows)> OrderAsync(long customer, bool confirm, params (long Item, decimal Qty)[] lines)
    {
        var o = await _sales.KeysAsync(R.Order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = lines.Select(x => (object)new
                {
                    values = new Dictionary<string, object> { [ol["品項"]] = x.Item, [ol["數量"]] = x.Qty, [ol["單價"]] = 120 }
                }).ToArray()
            }
        }));
        if (confirm) await _sales.MoveAsync(R.Id(created), R.Order, "狀態", "已確認");
        var order = await _sales.GetAsync(R.Id(created));
        return (order, order.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().OrderBy(Id).ToList());
    }

    private static string ListUrl(JsonElement order) => $"{Base}/records/{Id(order)}/conversions";

    private async Task<JsonElement?> ListedAsync(HttpClient c, JsonElement order)
    {
        var res = await c.GetAsync(ListUrl(order));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Where(x => x.GetProperty("key").GetString() == Conversion).Cast<JsonElement?>().SingleOrDefault();
    }

    private async Task<decimal> RemainingAsync(JsonElement order, long lineId) =>
        (await ListedAsync(_admin, order))!.Value.GetProperty("lines").EnumerateArray()
            .Single(l => l.GetProperty("lineId").GetInt64() == lineId).GetProperty("remaining").GetDecimal();

    private async Task<HttpResponseMessage> ConvertAsync(HttpClient c, Setup s, JsonElement order, long lineId, decimal qty)
    {
        var h = await s.Rig.F("shipment");
        return await c.PostAsJsonAsync(R.ConvertUrl(Id(order), Conversion), new
        {
            values = new Dictionary<string, object> { [h["出庫倉"]] = s.Main },
            lines = new[] { new { sourceLineId = lineId, quantity = qty } }
        });
    }

    private async Task<JsonElement> ConvertOk(HttpClient c, Setup s, JsonElement order, long lineId, decimal qty) =>
        await s.Rig.GetAsync(Id(await R.OkAsync(await ConvertAsync(c, s, order, lineId, qty))));

    private async Task<int> ShipmentCountAsync(InventoryRig rig) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{rig.Key("shipment")}/records/paged?currentPage=1&pagesSize=200")))
            .GetProperty("items").GetArrayLength();

    /// <summary>改出貨單第一列的數量；回傳原始回應。</summary>
    private async Task<HttpResponseMessage> SetLineQtyAsync(InventoryRig rig, long shipment, decimal qty)
    {
        var current = await rig.GetAsync(shipment);
        var line = current.GetProperty("details").GetProperty(rig.Key("shipment-line"))[0];
        return await _admin.PutAsJsonAsync($"{Base}/records/{shipment}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [rig.Key("shipment-line")] =
                [
                    new
                    {
                        id = Id(line), values = new Dictionary<string, object> { [(await rig.F("shipment-line"))["數量"]] = qty },
                        rowVersion = line.GetProperty("rowVersion").GetString()
                    }
                ]
            },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<decimal?> LineQtyAsync(InventoryRig rig, long shipment) =>
        Num((await rig.GetAsync(shipment)).GetProperty("details").GetProperty(rig.Key("shipment-line"))[0], (await rig.F("shipment-line"))["數量"]);

    private async Task<List<string?>> MenuNamesAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/menu"))).EnumerateArray().Select(i => Zh(i.GetProperty("name"))).ToList();

    private static async Task<string> BodyOf(HttpResponseMessage res) => R.Text(await res.Content.ReadAsStringAsync());

    private int ConversionCount(string key)
    {
        using var scope = _app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().AsNoTracking().Count(c => c.Key == key);
    }

    private async Task<JsonElement> DeletePreviewAsync(string app) => await JsonOf(await _admin.DeleteAsync($"{Base}/apps/{app}?purged=-1"));

    private static IEnumerable<string> BlockerKinds(JsonElement preview) =>
        preview.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()!);

    public sealed class Part1 : OrderToShipmentTests
    {
        // ---- 訂單轉出貨（PB3-09～13A）----

        [Fact]
        public async Task OrderToShipment_GoodsOnly_RemainingDrops()
        {
            // PB3-09 後端
            var s = await OpenAsync();
            StatusOf("inventory", "fromSales").Should().Be(IntegrationStatus.Active);
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 5), (s.Service, 1));
            var keeper = _app.AsUser(Keeper);

            var listed = (await ListedAsync(keeper, order))!.Value;
            var line = listed.GetProperty("lines").EnumerateArray().Should().ContainSingle().Subject;
            line.GetProperty("lineId").GetInt64().Should().Be(Id(rows[0]));
            line.GetProperty("remaining").GetDecimal().Should().Be(5m);

            var shipment = await ConvertOk(keeper, s, order, Id(rows[0]), 3);
            var h = await s.Rig.F("shipment");
            var l = await s.Rig.F("shipment-line");
            Str(shipment, h["狀態"]).Should().Be(await s.Rig.Opt("shipment", "狀態", "草稿"));
            Ref(shipment, h["客戶"]).Should().Be(s.Customer);
            Ref(shipment, h["出庫倉"]).Should().Be(s.Main);
            Ref(shipment, h["來源訂單"]).Should().Be(Id(order));
            var shipLine = shipment.GetProperty("details").GetProperty(s.Rig.Key("shipment-line")).EnumerateArray().Should().ContainSingle().Subject;
            Ref(shipLine, l["品項"]).Should().Be(s.A100);
            Num(shipLine, l["數量"]).Should().Be(3m);
            Num(shipLine, l["單價"]).Should().Be(120m);
            Num(shipLine, l["金額"]).Should().Be(360m);
            Ref(shipLine, l["來源明細"]).Should().Be(Id(rows[0]));

            await s.Rig.TransitionOk(keeper, shipment, "shipment", "已出貨");
            (await s.Rig.BalanceAsync(s.A100, s.Main)).Should().Be(7m);
            (await RemainingAsync(order, Id(rows[0]))).Should().Be(2m);
            (await _sales.RelatedTabsAsync(Id(order))).Should().Contain(("出貨單", "來源訂單"));
            var tab = (await R.OkAsync(await _admin.GetAsync($"{Base}/records/{Id(order)}/related"), HttpStatusCode.OK)).EnumerateArray()
                .Single(t => t.GetProperty("moduleKey").GetString() == s.Rig.Key("shipment"));
            var listedShipments = await R.OkAsync(
                await _admin.GetAsync($"{Base}/records/{Id(order)}/related/{tab.GetProperty("fieldId").GetInt64()}/paged?page=1&size=20"), HttpStatusCode.OK);
            listedShipments.GetProperty("items").EnumerateArray().Select(Id).Should().Equal(Id(shipment));
        }

        [Fact]
        public async Task OrderToShipment_KeeperCopiesOrderPrice()
        {
            // TD-04：品項參考售價 100、訂單單價 120；倉管靠銷售查詢的看價才複製得到 120
            var s = await OpenAsync();
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 2));

            var shipment = await ConvertOk(_app.AsUser(Keeper), s, order, Id(rows[0]), 2);

            var l = await s.Rig.F("shipment-line");
            Num(shipment.GetProperty("details").GetProperty(s.Rig.Key("shipment-line"))[0], l["單價"]).Should().Be(120m);
        }

        [Fact]
        public async Task ShipmentLine_OverRemaining_Rejected()
        {
            // PB3-10
            var s = await OpenAsync();
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 5));
            var shipment = await ConvertOk(_app.AsUser(Keeper), s, order, Id(rows[0]), 3);
            var no = Str(order, (await _sales.KeysAsync(R.Order))["訂單號"]);

            var over = await SetLineQtyAsync(s.Rig, Id(shipment), 6);
            var body = await BodyOf(over);
            over.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain($"超過來源明細的數量：{no} 第 1 列共 5，轉出合計會是 6");
            (await LineQtyAsync(s.Rig, Id(shipment))).Should().Be(3m);

            (await SetLineQtyAsync(s.Rig, Id(shipment), 5)).StatusCode.Should().Be(HttpStatusCode.OK);
            (await LineQtyAsync(s.Rig, Id(shipment))).Should().Be(5m);
        }

        [Fact]
        public async Task ShipmentPost_InsufficientStock_StaysDraft()
        {
            // PB3-11
            var s = await OpenAsync();
            var a200 = await ApiTestKit.ItemAsync(_admin, "法蘭墊片", no: "A-200", price: 50, cost: 30, unit: "片");
            await s.Rig.OpeningAsync(s.Main, a200, 2);
            var (order, rows) = await OrderAsync(s.Customer, true, (a200, 3));
            var keeper = _app.AsUser(Keeper);
            var shipment = await ConvertOk(keeper, s, order, Id(rows[0]), 3);

            var blocked = await s.Rig.TransitionAsync(keeper, shipment, "shipment", "已出貨");

            var body = await BodyOf(blocked);
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("庫存不足，不能出庫");
            Str(await s.Rig.GetAsync(Id(shipment)), (await s.Rig.F("shipment"))["狀態"]).Should().Be(await s.Rig.Opt("shipment", "狀態", "草稿"));
            (await s.Rig.BalanceAsync(a200, s.Main)).Should().Be(2m);
        }

        [Fact]
        public async Task CancelShipment_RemainingRestored_Reconvert()
        {
            // PB3-12：已出貨的出貨單只有庫存主管能取消
            var s = await OpenAsync();
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 5));
            var keeper = _app.AsUser(Keeper);
            var shipment = await ConvertOk(keeper, s, order, Id(rows[0]), 5);
            await s.Rig.TransitionOk(keeper, shipment, "shipment", "已出貨");
            (await s.Rig.BalanceAsync(s.A100, s.Main)).Should().Be(5m);

            await s.Rig.TransitionOk(_app.AsUser(Manager), await s.Rig.GetAsync(Id(shipment)), "shipment", "已取消");

            (await s.Rig.BalanceAsync(s.A100, s.Main)).Should().Be(10m);
            (await RemainingAsync(order, Id(rows[0]))).Should().Be(5m);
            (await ConvertAsync(keeper, s, order, Id(rows[0]), 5)).StatusCode.Should().Be(HttpStatusCode.Created);
        }

        [Fact]
        public async Task DraftOrder_ConversionNotUsable()
        {
            // PB3-13 後端
            var s = await OpenAsync();
            var (order, rows) = await OrderAsync(s.Customer, false, (s.A100, 5));
            var keeper = _app.AsUser(Keeper);

            var listed = (await ListedAsync(keeper, order))!.Value;
            listed.GetProperty("allowed").GetBoolean().Should().BeFalse();
            listed.GetProperty("reason").GetString().Should().Be("來源單據目前的狀態不能轉換");
            Zh(listed.GetProperty("name")).Should().Be("訂單轉出貨單");

            var before = await ShipmentCountAsync(s.Rig);
            var blocked = await ConvertAsync(keeper, s, order, Id(rows[0]), 1);
            var body = await BodyOf(blocked);
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("來源單據目前的狀態不能轉換");
            (await ShipmentCountAsync(s.Rig)).Should().Be(before);
        }

        [Fact]
        public async Task TS15_FullyShipped_AutoShipped_CancelMovesBack_ManualBothWays409()
        {
            // s2e-b1 T-S15（期初庫存 10，數量縮成 3、2；pb3 D-07「已出貨 → 已確認」的手動退回已拿掉）
            var s = await OpenAsync();
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 3), (s.A100, 2));
            var keeper = _app.AsUser(Keeper);
            var manager = _app.AsUser(Manager);
            var o = await _sales.KeysAsync(R.Order);
            async Task<string> StateAsync()
            {
                var value = (await _sales.GetAsync(Id(order))).GetProperty("values").GetProperty(o["狀態"]).GetString();
                foreach (var label in new[] { "已確認", "已出貨" })
                    if (await _sales.OptionAsync(R.Order, "狀態", label) == value) return label;
                return value ?? "";
            }

            await s.Rig.TransitionOk(keeper, await ConvertOk(keeper, s, order, Id(rows[0]), 3), "shipment", "已出貨");
            (await StateAsync()).Should().Be("已確認");
            var second = await ConvertOk(keeper, s, order, Id(rows[1]), 2);
            await s.Rig.TransitionOk(keeper, second, "shipment", "已出貨");
            (await StateAsync()).Should().Be("已出貨");
            var history = (await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(order)}/history?currentPage=1&pagesSize=100"))).GetProperty("items")
                .EnumerateArray().First(h => h.TryGetProperty("fieldKey", out var k) && k.GetString() == o["狀態"]);
            history.GetProperty("cause").GetString().Should().Be("autoTransition");
            history.GetProperty("trigger").GetProperty("recordId").GetInt64().Should().Be(Id(second));

            await s.Rig.TransitionOk(manager, await s.Rig.GetAsync(Id(second)), "shipment", "已取消");
            (await StateAsync()).Should().Be("已確認");
            var third = await ConvertOk(keeper, s, order, Id(rows[1]), 2);
            await s.Rig.TransitionOk(keeper, third, "shipment", "已出貨");
            (await StateAsync()).Should().Be("已出貨");

            var back = await _sales.PutAsync(manager, Id(order), new Dictionary<string, object?> { [o["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "已確認") });
            back.StatusCode.Should().Be(HttpStatusCode.Conflict, await back.Content.ReadAsStringAsync());
            (await back.Content.ReadAsStringAsync()).Should().Contain("AutoTransitionManual");

            await s.Rig.TransitionOk(manager, await s.Rig.GetAsync(Id(third)), "shipment", "已取消");
            (await StateAsync()).Should().Be("已確認");
            var forward = await _sales.PutAsync(manager, Id(order), new Dictionary<string, object?> { [o["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "已出貨") });
            forward.StatusCode.Should().Be(HttpStatusCode.Conflict, await forward.Content.ReadAsStringAsync());
            (await StateAsync()).Should().Be("已確認");
        }

        // ---- 查詢群組不代授權限（PB3-16、17）----

        [Fact]
        public async Task KeeperWithSalesViewer_ReadsNotEdits_SeesConversion()
        {
            // PB3-16
            var s = await OpenAsync();
            var (order, _) = await OrderAsync(s.Customer, true, (s.A100, 5));
            var keeper = _app.AsUser(Keeper);

            var read = await keeper.GetAsync($"{Base}/records/{Id(order)}");
            read.StatusCode.Should().Be(HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
            var row = (await JsonOf(read)).GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Should().ContainSingle().Subject;
            Num(row, (await _sales.KeysAsync(R.OrderLine))["單價"]).Should().Be(120m);

            var o = await _sales.KeysAsync(R.Order);
            (await _sales.PutAsync(keeper, Id(order), new Dictionary<string, object?> { [o["備註"]] = "倉管改備註" }))
                .StatusCode.Should().Be(HttpStatusCode.Forbidden);
            (await ListedAsync(keeper, order)).Should().NotBeNull();
        }

        [Fact]
        public async Task KeeperWithoutSalesViewer_ConversionNotFound()
        {
            // PB3-17
            var s = await OpenAsync(keeperSalesViewer: false);
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 5));
            var before = await ShipmentCountAsync(s.Rig);

            (await ConvertAsync(_app.AsUser(Keeper), s, order, Id(rows[0]), 1)).StatusCode.Should().Be(HttpStatusCode.NotFound);

            (await ShipmentCountAsync(s.Rig)).Should().Be(before);
        }

        [Fact]
        public async Task InventoryViewer_ReadsShipments_NoPricing_CannotAdd()
        {
            // D-12 補充（走查 PB3-30）：庫存查詢讀得到出貨單與明細，不看價、不能新增；業務掛進來就看得到出貨進度
            var s = await OpenAsync(inventoryGroupMap: new
            {
                groupMap = new Dictionary<string, object>
                {
                    ["buyer"] = new { mode = "create" }, ["keeper"] = new { mode = "create" },
                    ["manager"] = new { mode = "create" }, ["viewer"] = new { mode = "create" }
                }
            });
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 5));
            var shipment = await ConvertOk(_app.AsUser(Keeper), s, order, Id(rows[0]), 3);
            await _sales.AddMemberAsync("庫存查詢", "sales02");
            var viewer = _app.AsUser("sales02");

            var read = await viewer.GetAsync($"{Base}/records/{Id(shipment)}");
            read.StatusCode.Should().Be(HttpStatusCode.OK, await read.Content.ReadAsStringAsync());
            var line = (await JsonOf(read)).GetProperty("details").GetProperty(s.Rig.Key("shipment-line")).EnumerateArray().Should().ContainSingle().Subject;
            var l = await s.Rig.F("shipment-line");
            Num(line, l["數量"]).Should().Be(3m);
            Num(line, l["單價"]).Should().BeNull("庫存查詢不看價");

            var before = await ShipmentCountAsync(s.Rig);
            var add = await viewer.SendAsync(await s.Rig.ShipmentRequestAsync(s.Customer, s.Main, [(s.A100, 1)]));
            add.StatusCode.Should().Be(HttpStatusCode.Forbidden, await add.Content.ReadAsStringAsync());
            (await ShipmentCountAsync(s.Rig)).Should().Be(before);
        }
    }

    public sealed class Part2 : OrderToShipmentTests
    {
        [Fact]
        public async Task SalesClosed_ShipmentLineStillBoundByRemaining()
        {
            // 限制「事實優先」：銷售關閉後轉換消失，但出貨明細仍受剩餘量約束
            var s = await OpenAsync();
            var (order, rows) = await OrderAsync(s.Customer, true, (s.A100, 5));
            var shipment = await ConvertOk(_app.AsUser(Keeper), s, order, Id(rows[0]), 3);

            await _sales.CloseAsync("sales");

            StatusOf("inventory", "fromSales").Should().Be(IntegrationStatus.Suspended);
            var shipments = await ShipmentCountAsync(s.Rig);
            (await ConvertAsync(_admin, s, order, Id(rows[0]), 1)).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await ShipmentCountAsync(s.Rig)).Should().Be(shipments, "轉換不存在，沒有建出出貨單");
            var over = await SetLineQtyAsync(s.Rig, Id(shipment), 6);
            over.StatusCode.Should().Be(HttpStatusCode.Conflict, await BodyOf(over));
            (await LineQtyAsync(s.Rig, Id(shipment))).Should().Be(3m);
        }

        // ---- 只開一個積木包（鐵則 4；PB3-07、14、15）----

        [Fact]
        public async Task InventoryOnly_ManualReceiptAndShipment()
        {
            // PB3-07
            var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
            foreach (var code in new[] { "receipt", "receipt-line", "shipment", "shipment-line" })
                (await rig.F(code)).Keys.Should().NotContain(["來源採購單", "來源訂單", "來源明細"], code);
            StatusOf("inventory", "fromPurchase").Should().Be(IntegrationStatus.Waiting);
            StatusOf("inventory", "fromSales").Should().Be(IntegrationStatus.Waiting);

            var main = await rig.WarehouseAsync("WH-A", "主倉");
            var a100 = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
            await rig.TransitionOk(_admin, await rig.ReceiptDraftAsync(await rig.SupplierAsync("甲供應商"), main, a100, 10), "receipt", "已過帳");
            await rig.TransitionOk(_admin, await rig.ShipmentDraftAsync(await rig.CustomerAsync("晨曦機械"), main, a100, 4), "shipment", "已出貨");

            (await rig.BalanceAsync(a100, main)).Should().Be(6m);
        }

        [Fact]
        public async Task SalesOnly_NoShipment()
        {
            // PB3-14 前半（送貨地址主檔的斷言 Task 4 補）
            await _sales.OpenAsync("sales");

            (await _admin.GetAsync($"{Base}/modules/inv-shipment")).StatusCode.Should().Be(HttpStatusCode.NotFound);
            (await MenuNamesAsync()).Should().NotContain("出貨單");
            var (order, _) = await OrderAsync(await PartnerAsync(_admin, "晨曦機械"), true, (await _sales.A100Async(), 2));
            (await ListedAsync(_admin, order)).Should().BeNull();
        }

        [Fact]
        public async Task ProductionOnly_NoShipment_ReopenWorks()
        {
            // PB3-15
            await _sales.OpenAsync("production");

            (await MenuNamesAsync()).Should().NotContain("出貨單");
            var w = await _sales.KeysAsync(R.Workorder);
            w.Keys.Should().NotContain(["已出貨量", "未取消出貨單"]);

            var process = await ApiTestKit.ProcessAsync(_admin, "組裝");
            var op = await _sales.KeysAsync("prod-wo-op");
            var wo = R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Workorder}/records", new
            {
                values = new Dictionary<string, object>
                {
                    [w["品項"]] = await ApiTestKit.ItemAsync(_admin, "傳動軸"), [w["品名"]] = "傳動軸", [w["工令數量"]] = 10, [w["完工工序序號"]] = 1
                },
                details = new Dictionary<string, object[]> { ["prod-wo-op"] = [new { values = new Dictionary<string, object> { [op["工序"]] = process } }] }
            })));
            await _sales.MoveAsync(wo, R.Workorder, "狀態", "已發放");
            var r = await _sales.KeysAsync("prod-report");
            await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/prod-report/records", new
            {
                values = new Dictionary<string, object> { [r["工令"]] = wo, [r["工序序號"]] = 1, [r["工序"]] = process, [r["良品數"]] = 10 }
            }));
            await _sales.MoveAsync(wo, R.Workorder, "狀態", "完工");

            var reopened = await _sales.MoveAsync(wo, R.Workorder, "狀態", "生產中");

            reopened.GetProperty("values").GetProperty(w["狀態"]).GetString().Should().Be(await _sales.OptionAsync(R.Workorder, "狀態", "生產中"));
        }

        [Fact]
        public async Task Catalog_ProductionHasNoShipment()
        {
            // PB3-01、PB3-03 的生產部分
            var packages = (await JsonOf(await _admin.GetAsync($"{R.Apps}/packages"))).EnumerateArray().ToList();
            var production = packages.Single(p => p.GetProperty("id").GetString() == "production");
            Zh(production.GetProperty("description")).Should().NotContain("出貨");

            var opened = await _sales.OpenAsync("production");
            opened.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("code").GetString()).Should()
                .BeEquivalentTo(["workorder", "wo-op", "report", "process", "bom", "bom-line", "bom-op", "wo-material", "mrp-run", "mrp-line"], "生產沒有出貨單（s4p5 加 MRP 執行與結果明細；s4p3 加工令用料；s4p2 加物料表三個模組）；pb4 設備、報修、保養、零件搬到設備保養，品質異常搬到品質管理");
            var export = await R.OkAsync(await _admin.GetAsync($"{R.Apps}/production/export"), HttpStatusCode.OK);
            export.GetProperty("integrations").EnumerateArray().Select(i => i.GetProperty("code").GetString()).Should()
                .Equal(["fromSales", "toInventory", "withPurchase"], "生產有參照銷售訂單、完工入庫（s2e-b2）與 MRP 讀請購採購（s4p5）三個整合；出貨扣庫存的整合已刪");
            (await _sales.KeysAsync(R.Workorder)).Keys.Should().NotContain(["已出貨量", "未取消出貨單"]);
        }

        /// <summary>#179：關閉並刪除擁有者（庫存），它宣告的整合轉換跟著移除、不擋刪除。</summary>
        [Fact]
        public async Task CloseAndDeleteOwner_IntegrationConversionRemoved_NotBlocking_179()
        {
            await _sales.OpenAsync("sales");
            await InventoryRig.OpenAsync(_admin, purchase: false);
            ConversionCount(Conversion).Should().Be(1);
            (await _admin.PostAsJsonAsync($"{Base}/apps/inventory/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

            var preview = await DeletePreviewAsync("inventory");
            preview.GetProperty("canDelete").GetBoolean().Should().BeTrue(preview.ToString());
            var deleted = await _admin.DeleteAsync($"{Base}/apps/inventory?purged={preview.GetProperty("purgedTotal").GetInt32()}");
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync() + (_app.Logs.Entries.LastOrDefault(e => e.Level >= Microsoft.Extensions.Logging.LogLevel.Error).Message ?? ""));

            ConversionCount(Conversion).Should().Be(0);
        }

        /// <summary>
        /// #179 起刪除夥伴（銷售）時庫存開啟中被 appDependent 擋；s2e §4.15 起改成整合卸除：庫存的 fromSales 沒有資料就一起卸除，
        /// 整合欄位不再讓庫存變成依賴者（完整情境見 SalesUninstallTests，T-S24）。
        /// </summary>
        [Fact]
        public async Task DeletePartner_WhileOwnerOpen_IntegrationUninstalled_NotAppDependent()
        {
            await _sales.OpenAsync("sales");
            await InventoryRig.OpenAsync(_admin, purchase: false);
            (await _admin.PostAsJsonAsync($"{Base}/apps/sales/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);

            var preview = await DeletePreviewAsync("sales");
            preview.GetProperty("canDelete").GetBoolean().Should().BeTrue(preview.ToString());
            BlockerKinds(preview).Should().NotContain("appDependent");
        }

        /// <summary>
        /// #240（2026-12-04 使用者裁決）：整合建立的帶 fulfills 轉換，擁有者（庫存）開著時設計器刪除回 400 TraceTotalDesignerLocked；
        /// 關閉庫存後可以刪（#179 關閉後刪掉再用同代號自建的流程照舊）。
        /// </summary>
        [Fact]
        public async Task Designer_DeleteIntegrationConversionWithFulfills_BlockedWhileOwnerOpen_AllowedAfterClose_240()
        {
            await _sales.OpenAsync("sales");
            await InventoryRig.OpenAsync(_admin, purchase: false);

            var blocked = await _admin.DeleteAsync($"{Base}/conversions/{Conversion}");
            var body = await blocked.Content.ReadAsStringAsync();
            blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("fulfillsFieldId");
            ConversionCount(Conversion).Should().Be(1);

            (await _admin.PostAsJsonAsync($"{Base}/apps/inventory/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            var removed = await _admin.DeleteAsync($"{Base}/conversions/{Conversion}");
            removed.StatusCode.Should().Be(HttpStatusCode.OK, await removed.Content.ReadAsStringAsync());
            ConversionCount(Conversion).Should().Be(0);
        }

        /// <summary>
        /// #179 審查必修 1：整合轉換被刪掉、客戶在其他模組之間用同一個代號自建轉換後，刪除擁有者不能把客戶的轉換當成整合的刪掉，
        /// 也不能拿它豁免阻擋（所有權看實體，不只看代號）。
        /// </summary>
        [Fact]
        public async Task DeleteOwner_AfterIntegrationConversionRecreatedWithSameKey_KeepsCustomerConversion_179()
        {
            await _sales.OpenAsync("sales");
            await InventoryRig.OpenAsync(_admin, purchase: false);
            (await _admin.PostAsJsonAsync($"{Base}/apps/inventory/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            var removed = await _admin.DeleteAsync($"{Base}/conversions/{Conversion}");
            removed.IsSuccessStatusCode.Should().BeTrue(await removed.Content.ReadAsStringAsync());
            ConversionCount(Conversion).Should().Be(0);
            using (var scope = _app.Services.CreateScope())
            {
                // 客戶在銷售的報價與訂單之間自建同代號的轉換（直接寫資料庫，只為重現代號相同）
                var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
                var quote = db.Set<Module>().Single(m => m.Key == R.Quote).Id;
                var order = db.Set<Module>().Single(m => m.Key == R.Order).Id;
                db.Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().Add(new DynamicModules.Domain.Entities.Dynamic.Conversion
                {
                    Key = Conversion, NameI18n = new DynamicModules.Domain.ValueObjects.I18nText([KeyValuePair.Create("zh-TW", "客戶自建")]),
                    SourceModuleId = quote, TargetModuleId = order
                });
                db.SaveChanges();
            }

            var preview = await DeletePreviewAsync("inventory");
            preview.GetProperty("canDelete").GetBoolean().Should().BeTrue(preview.ToString());
            var deleted = await _admin.DeleteAsync($"{Base}/apps/inventory?purged={preview.GetProperty("purgedTotal").GetInt32()}");
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());

            ConversionCount(Conversion).Should().Be(1, "客戶自建的同代號轉換不屬於整合，不能被刪");
        }

        /// <summary>
        /// #179 複審必修：擁有者與夥伴開啟中，整合轉換被刪、客戶以相同代號與定義重建（新 id）後，開啟另一個積木包觸發全體調和，
        /// 調和不能把客戶重建的轉換認領成整合的（登記裡已有別的 id）；之後關閉並刪除擁有者，客戶的轉換要留著。
        /// </summary>
        [Fact]
        public async Task Reconcile_AfterIntegrationConversionRecreatedWithSameDefinition_DoesNotClaim_179()
        {
            await _sales.OpenAsync("sales");
            await InventoryRig.OpenAsync(_admin, purchase: false);
            DynamicModules.Domain.Entities.Dynamic.Conversion original;
            using (var scope = _app.Services.CreateScope())
                original = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<DynamicModules.Domain.Entities.Dynamic.Conversion>()
                    .AsNoTracking().Single(c => c.Key == Conversion);
            long recreated;
            using (var scope = _app.Services.CreateScope())
            {
                // 整合轉換被刪（直接刪資料庫列：#240 之後擁有者開著時設計器不能刪帶 fulfills 的轉換，這裡只是準備資料），
                // 客戶以相同代號、來源／目標與定義重建（直接寫資料庫，只為重現「內容完全相同、id 不同」）
                var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
                db.Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().Remove(db.Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().Single(c => c.Key == Conversion));
                db.SaveChanges();
                var copy = new DynamicModules.Domain.Entities.Dynamic.Conversion
                {
                    Key = Conversion, NameI18n = original.NameI18n, SourceModuleId = original.SourceModuleId,
                    TargetModuleId = original.TargetModuleId, Active = original.Active, Definition = original.Definition
                };
                db.Set<DynamicModules.Domain.Entities.Dynamic.Conversion>().Add(copy);
                db.SaveChanges();
                recreated = copy.Id;
            }
            recreated.Should().NotBe(original.Id);

            await _sales.OpenAsync("crm"); // 開啟另一個積木包會觸發全體調和

            // 調和後登記仍是原本的 id，沒有被改成客戶重建的新 id
            RegisteredConversionId("inventory", Conversion).Should().Be(original.Id, "調和不能把登記改成客戶重建的轉換");

            // 庫存開著：帶 fulfills 的重建轉換設計器刪除被擋（目標模組屬庫存），關閉後才能刪；刪除要真的動到資料列
            var openDelete = await _admin.DeleteAsync($"{Base}/conversions/{Conversion}");
            var openBody = await openDelete.Content.ReadAsStringAsync();
            openDelete.StatusCode.Should().Be(HttpStatusCode.BadRequest, openBody);
            openBody.Should().Contain("fulfillsFieldId");
            ConversionCount(Conversion).Should().Be(1);
            (await _admin.PostAsJsonAsync($"{Base}/apps/inventory/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
            // 客戶重建的轉換引用庫存的模組、又不屬於整合：它是刪除擁有者的阻擋項（被認領才會被豁免、隨擁有者移除）
            var blockedPreview = await DeletePreviewAsync("inventory");
            blockedPreview.GetProperty("canDelete").GetBoolean().Should().BeFalse(blockedPreview.ToString());
            blockedPreview.GetProperty("blockers").EnumerateArray()
                .Should().Contain(b => b.GetProperty("kind").GetString() == "conversion" && b.GetProperty("id").GetInt64() == recreated, blockedPreview.ToString());
            var refused = await _admin.DeleteAsync($"{Base}/apps/inventory?purged={blockedPreview.GetProperty("purgedTotal").GetInt32()}");
            refused.IsSuccessStatusCode.Should().BeFalse(await refused.Content.ReadAsStringAsync());
            using (var scope = _app.Services.CreateScope())
                scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<DynamicModules.Domain.Entities.Dynamic.Conversion>()
                    .AsNoTracking().Where(c => c.Key == Conversion).Select(c => c.Id).ToList()
                    .Should().Equal([recreated], "客戶重建的轉換不屬於整合，調和不能認領，刪除擁有者也不能刪");

            // 擁有者已關閉：設計器可刪客戶重建的那一筆；刪掉後擁有者才刪得掉
            var finalDelete = await _admin.DeleteAsync($"{Base}/conversions/{Conversion}");
            finalDelete.StatusCode.Should().Be(HttpStatusCode.OK, await finalDelete.Content.ReadAsStringAsync());
            ConversionCount(Conversion).Should().Be(0);
            var preview = await DeletePreviewAsync("inventory");
            preview.GetProperty("canDelete").GetBoolean().Should().BeTrue(preview.ToString());
            var deleted = await _admin.DeleteAsync($"{Base}/apps/inventory?purged={preview.GetProperty("purgedTotal").GetInt32()}");
            deleted.StatusCode.Should().Be(HttpStatusCode.OK, await deleted.Content.ReadAsStringAsync());
            using (var scope = _app.Services.CreateScope())
                scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<App>().AsNoTracking().Any(a => a.Key == "inventory").Should().BeFalse("擁有者已刪除");
        }
    }
}
