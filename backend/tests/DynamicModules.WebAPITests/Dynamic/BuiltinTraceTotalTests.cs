using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2e-a 內建積木包（銷售、生產、庫存）的履約欄位整合測試（設計 2026-11-11-order-workorder-shipment-design.md §9.2 T-S3、T-S5、T-S7、T-S10、T-S11）：
/// 訂單明細的已出貨量 deliveredQty（庫存 fromSales 的 accepts、出貨單 shipped）、已完工量 producedQty（生產 fromSales 的 accepts、工令報工）、
/// 轉換的 fulfills 接線、訂單 completed 的 locksDownstream 與重開轉移的群組。
/// 業務 sales01、倉管 floor01、庫存／銷售主管 manager01、生管 planner01 用測試種子的示範帳號。
/// </summary>
[Trait("Category", "Postgres")]
public abstract partial class BuiltinTraceTotalTests : IDisposable
{
    private const string Conversion = "inv-order-to-shipment";
    private const string Planner = "planner01", Sales = "sales01";
    private readonly TestApp _app = new();
    private readonly R _sales;
    private readonly HttpClient _admin;

    public BuiltinTraceTotalTests()
    {
        _sales = new R(_app);
        _admin = _sales.Admin;
    }

    public void Dispose() => _app.Dispose();

    private sealed record Setup(InventoryRig? Rig, long Main, long A100, long Customer);

    /// <summary>依序開銷售、生產、庫存（不開採購）；有庫存時主倉 A-100 期初 10；倉管與生管加進銷售查詢（挑訂單列、轉出貨要看得到訂單）。</summary>
    private async Task<Setup> OpenAsync(bool production = false, bool inventory = false)
    {
        await _sales.OpenAsync("sales");
        if (production) await _sales.OpenAsync("production");
        InventoryRig? rig = null;
        if (inventory) rig = await InventoryRig.OpenAsync(_admin, purchase: false);
        // 成員 PUT 是整份取代，兩人要一次放進去
        var groups = await JsonOf(await _admin.GetAsync($"{Base}/admin/groups"));
        var viewer = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "銷售查詢");
        var members = await _admin.PutAsJsonAsync($"{Base}/admin/groups/{viewer.GetProperty("id").GetInt64()}/members", new { userIds = new[] { Keeper, Planner } });
        members.StatusCode.Should().Be(HttpStatusCode.OK, await members.Content.ReadAsStringAsync());
        var a100 = await ApiTestKit.ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒", supply: "外購");
        long main = 0;
        if (rig is not null)
        {
            main = await rig.WarehouseAsync("WH-A", "主倉");
            await rig.OpeningAsync(main, a100, 10);
        }
        return new Setup(rig, main, a100, await PartnerAsync(_admin, "晨曦機械"));
    }

    /// <summary>訂單一列（A-100 數量 <paramref name="qty"/>、單價 120），已確認。回傳訂單與第 1 列 id。</summary>
    // tolerance：建單時就帶超交容許 %（訂單確認後有預留事實，明細只能經「變更中」改，s2g4 §12）
    private async Task<(JsonElement Order, long Line)> OrderAsync(Setup s, decimal qty = 10, decimal? tolerance = null)
    {
        var o = await _sales.KeysAsync(R.Order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var lineValues = new Dictionary<string, object> { [ol["品項"]] = s.A100, [ol["數量"]] = qty, [ol["單價"]] = 120 };
        if (tolerance is { } percent) lineValues[ol["超交容許 %"]] = percent;
        var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = s.Customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = lineValues }]
            }
        }));
        await _sales.MoveAsync(R.Id(created), R.Order, "狀態", "已確認");
        var order = await _sales.GetAsync(R.Id(created));
        return (order, await _sales.FirstOrderLineAsync(R.Id(created)));
    }

    /// <summary>一張訂單，每個數量一列、都是 <paramref name="item"/>，確認後回傳訂單與各列 Id（依建立順序）。</summary>
    private async Task<(JsonElement Order, List<long> Lines)> MakeOrderAsync(Setup s, long item, params decimal[] qtys)
    {
        var o = await _sales.KeysAsync(R.Order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var created = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = s.Customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = qtys.Select(q => (object)new { values = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = q, [ol["單價"]] = 120 } }).ToArray()
            }
        }));
        await _sales.MoveAsync(R.Id(created), R.Order, "狀態", "已確認");
        var order = await _sales.GetAsync(R.Id(created));
        return (order, order.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Select(Id).OrderBy(x => x).ToList());
    }

    private async Task<decimal?> LineQtyAsync(long order, string fieldLabel)
    {
        var key = (await _sales.KeysAsync(R.OrderLine))[fieldLabel];
        return Num((await _sales.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().OrderBy(Id).First(), key);
    }

    /// <summary>改訂單第 1 列的某個數量欄位（訂單已確認、表頭不動）；回傳原始回應。</summary>
    private async Task<HttpResponseMessage> SetLineAsync(HttpClient c, long order, string fieldLabel, decimal value)
    {
        var current = await _sales.GetAsync(order);
        var line = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().OrderBy(Id).First();
        return await c.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] =
                [
                    new
                    {
                        id = Id(line), values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.OrderLine))[fieldLabel]] = value },
                        rowVersion = line.GetProperty("rowVersion").GetString()
                    }
                ]
            },
            rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<HttpResponseMessage> ConvertAsync(HttpClient c, Setup s, long order, long line, decimal qty, long? warehouse = null) =>
        await c.PostAsJsonAsync(R.ConvertUrl(order, Conversion), new
        {
            values = new Dictionary<string, object> { [(await s.Rig!.F("shipment"))["出庫倉"]] = warehouse ?? s.Main },
            lines = new[] { new { sourceLineId = line, quantity = qty } }
        });

    /// <summary>訂單轉出貨 <paramref name="qty"/> 並由倉管過帳（已出貨）。回傳出貨單。<paramref name="warehouse"/> 省略時從主倉出。</summary>
    private async Task<JsonElement> ShipAsync(Setup s, long order, long line, decimal qty, long? warehouse = null)
    {
        var keeper = _app.AsUser(Keeper);
        var shipment = await s.Rig!.GetAsync(Id(await R.OkAsync(await ConvertAsync(keeper, s, order, line, qty, warehouse))));
        return await s.Rig.TransitionOk(keeper, shipment, "shipment", "已出貨");
    }

    private async Task<decimal> RemainingAsync(long order, long line)
    {
        var res = await _admin.GetAsync($"{Base}/records/{order}/conversions");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).EnumerateArray().Single(x => x.GetProperty("key").GetString() == Conversion)
            .GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("lineId").GetInt64() == line).GetProperty("remaining").GetDecimal();
    }

    private static async Task<string> BodyOf(HttpResponseMessage res) => R.Text(await res.Content.ReadAsStringAsync());

    // ---- 工令（生產）----

    private async Task<JsonElement> WorkorderAsync(long order) =>
        await R.OkAsync(await _sales.CreateWorkorderAsync(_app.AsUser(Planner), order));

    /// <summary>訂單確認時自動建出、指向這一列的工令（s2e §4.10）。</summary>
    private async Task<JsonElement> AutoWorkorderAsync(long line)
    {
        var key = (await _sales.KeysAsync(R.Workorder))["來源訂單明細"];
        var id = _sales.Db(db =>
        {
            var moduleId = db.Set<DynamicModules.Domain.Entities.Dynamic.Module>().Single(m => m.Key == R.Workorder).Id;
            return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => r.ModuleId == moduleId && !r.DeleteFlag).Select(r => new { r.Id, r.ValuesJson })
                .ToList().Single(r => JsonDocument.Parse(r.ValuesJson).RootElement.TryGetProperty(key, out var v) && v.ToString() == line.ToString()).Id;
        });
        return await _sales.GetAsync(id);
    }

    /// <summary>自製品（訂單確認時自動建工令），主倉期初 <paramref name="opening"/>。</summary>
    private async Task<long> MakeItemAsync(Setup s, decimal opening = 0)
    {
        var item = await ApiTestKit.ItemAsync(_admin, "齒輪箱", no: "MK-1", price: 100, cost: 80, unit: "個", supply: "自製");
        if (opening > 0) await s.Rig!.OpeningAsync(s.Main, item, opening);
        return item;
    }

    private async Task<JsonElement> WoMoveAsync(JsonElement wo, string status, Dictionary<string, object?>? extra = null)
    {
        var w = await _sales.KeysAsync(R.Workorder);
        var values = new Dictionary<string, object?>(extra ?? new()) { [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", status) };
        return await R.OkAsync(await _sales.PutAsync(_app.AsUser(Planner), R.Id(wo), values), HttpStatusCode.OK);
    }

    /// <summary>發放；庫存也開著時要指定入庫倉（s2e §4.11 的 prod-receipt-warehouse-required），用另一個倉，不動主倉的餘額斷言。</summary>
    private async Task<JsonElement> ReleaseAsync(JsonElement wo, Setup s)
    {
        var w = await _sales.KeysAsync(R.Workorder);
        if (s.Rig is { } rig)
        {
            // 生管看不到庫存的倉庫（不能選），由系統管理員先在草稿填入庫倉
            var wh = await rig.WarehouseAsync($"WH-R{R.Id(wo)}", "成品倉");
            await R.OkAsync(await _sales.PutAsync(_admin, R.Id(wo), new() { [w["入庫倉"]] = wh }), HttpStatusCode.OK);
            wo = await _sales.GetAsync(R.Id(wo));
        }
        return await WoMoveAsync(wo, "已發放", new() { [w["完工工序序號"]] = 1 });
    }

    private async Task<JsonElement> ReportAsync(long workorder, decimal good)
    {
        var r = await _sales.KeysAsync("prod-report");
        return await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/prod-report/records", new
        {
            values = new Dictionary<string, object>
            {
                [r["工令"]] = workorder, [r["工序序號"]] = 1, [r["工序"]] = await ProcessAsync(_admin, "精加工"), [r["良品數"]] = good, [r["不良數"]] = 0
            }
        }));
    }

    private static long? Ref(JsonElement rec, string key) =>
        rec.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    [Trait("Category", "Postgres")]
    public sealed class Core : BuiltinTraceTotalTests
    {
        // ---- T-S3 ----

        [Fact]
        public async Task ReverseReport_BelowDelivered_Conflict()   // T-S3
        {
            var s = await OpenAsync(production: true, inventory: true);
            var (order, line) = await OrderAsync(s, 10);
            var orderId = R.Id(order);
            var wo = await ReleaseAsync(await WorkorderAsync(orderId), s);
            var report = await ReportAsync(R.Id(wo), 10);
            await WoMoveAsync(await _sales.GetAsync(R.Id(wo)), "完工");
            (await LineQtyAsync(orderId, "已完工量")).Should().Be(10m, "報工完工 10 → producedQty 10（生產 fromSales accepts）");
            await ShipAsync(s, orderId, line, 10);
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m, "出貨過帳 → deliveredQty 10（庫存 fromSales accepts、shipped）");
            (await s.Rig!.BalanceAsync(s.A100, s.Main)).Should().Be(0m);

            // 工令重開（done → running）後沖銷報工：producedQty 會是 0，低於 min = deliveredQty 10
            await WoMoveAsync(await _sales.GetAsync(R.Id(wo)), "生產中");
            var reversed = await _admin.PostAsJsonAsync($"{Base}/records/{R.Id(report)}/reverse", new { });

            var body = await BodyOf(reversed);
            reversed.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("低於下限：").And.Contain("第 1 列的已完工量會是 0").And.Contain("不能低於已出貨量 10");
            (await LineQtyAsync(orderId, "已完工量")).Should().Be(10m, "沖銷被擋、報工不變");

            // 庫存補到足夠也不放行（庫存餘額和履約下限無關）
            await s.Rig.OpeningAsync(s.Main, s.A100, 10);
            (await _admin.PostAsJsonAsync($"{Base}/records/{R.Id(report)}/reverse", new { })).StatusCode.Should().Be(HttpStatusCode.Conflict);
            (await LineQtyAsync(orderId, "已完工量")).Should().Be(10m);
        }

        // ---- T-S5 ----

        [Fact]
        public async Task ShipmentPosted_DeliveredQtyComputed_ManualEditLocked()   // T-S5
        {
            var s = await OpenAsync(inventory: true);
            var (order, line) = await OrderAsync(s, 10);
            var orderId = R.Id(order);
            await ShipAsync(s, orderId, line, 10);
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m);

            var edit = await SetLineAsync(_admin, orderId, "已出貨量", 5);

            var body = await BodyOf(edit);
            edit.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("已出貨量目前由其他積木包的單據自動計算，不能手動修改");
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m);
        }

        // ---- T-S7 ----

        [Fact]
        public async Task CancelOrder_WithDraftWorkorder_ConflictListsWorkorder_ThenAllowed()   // T-S7
        {
            var s = await OpenAsync(production: true);
            var (order, _) = await OrderAsync(s, 10);
            var orderId = R.Id(order);
            var wo = await WorkorderAsync(orderId);
            // 銷售主管 manager01 不在生產查詢群組，看不到工令、訊息只會寫「另有 1 筆你無權檢視」；要驗訊息列出工令，改由系統管理員取消
            var manager = _admin;
            var ok = await _sales.KeysAsync(R.Order);
            var cancelled = await _sales.OptionAsync(R.Order, "狀態", "已取消");
            Task<HttpResponseMessage> CancelOrderAsync() => _sales.PutAsync(manager, orderId,
                new Dictionary<string, object?> { [ok["取消原因"]] = "客戶取消", [ok["狀態"]] = cancelled });

            var blocked = await CancelOrderAsync();

            var body = await BodyOf(blocked);
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("還有下游單據，請先取消").And.Contain(wo.GetProperty("title").GetString()!);

            await WoMoveAsync(wo, "已取消");
            var done = await CancelOrderAsync();
            done.StatusCode.Should().Be(HttpStatusCode.OK, await done.Content.ReadAsStringAsync());
        }

        // ---- T-S10 ----

        [Fact]
        public async Task ManualBaseline_ThenOpenInventory_ConvertRemainingAndOverRejected()   // T-S10
        {
            var s = await OpenAsync();   // 只開銷售
            var (order, line) = await OrderAsync(s, 10);
            var orderId = R.Id(order);
            (await SetLineAsync(_admin, orderId, "已出貨量", 6)).StatusCode.Should().Be(HttpStatusCode.OK, "沒有 Active 的出貨來源，可手記");
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(6m);

            // 之後開庫存：整合啟用、基準量 6 保留
            var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
            var main = await rig.WarehouseAsync("WH-A", "主倉");
            await rig.OpeningAsync(main, s.A100, 10);
            s = s with { Rig = rig, Main = main };
            _sales.IntegrationStatusOf("inventory", "fromSales").Should().Be(IntegrationStatus.Active);
            (await RemainingAsync(orderId, line)).Should().Be(4m, "轉換對話框剩餘量 = 10 - 6");

            await ShipAsync(s, orderId, line, 4);

            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m, "基準 6 + 出貨 4");
            (await RemainingAsync(orderId, line)).Should().Be(0m);
            var over = await ConvertAsync(_app.AsUser(Keeper), s, orderId, line, 5);
            var body = await BodyOf(over);
            // s2e-b1 起全數出完（基準 6 ＋ 出貨 4）訂單自動轉「已出貨」（§4.9），再轉出貨先被來源狀態擋下（400）
            over.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain("來源單據目前的狀態不能轉換");
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m);
        }

        // ---- T-S11 ----

        [Fact]
        public async Task FullChain_QuoteOrderAutoWorkorderReceiptTwoShipments_Reconciles()   // T-S23（修正輪 1 必修 9）
        {
            var s = await OpenAsync(production: true, inventory: true);
            var make = await MakeItemAsync(s);
            var keeper = _app.AsUser(Keeper);

            // 報價轉訂單 → 確認：自動建出草稿工令
            var (quote, quoteLine) = await _sales.ApprovedQuoteAsync(make, 10, s.Customer);
            var orderId = R.Id(await _sales.QuoteToOrderAsync(quote, quoteLine, 10));
            await _sales.MoveAsync(orderId, R.Order, "狀態", "已確認");
            var line = await _sales.FirstOrderLineAsync(orderId);
            var wo = await AutoWorkorderAsync(line);
            var w = await _sales.KeysAsync(R.Workorder);
            Num(wo, w["工令數量"]).Should().Be(10m);

            // 生管補入庫倉、發放（完工工序 1）→ 兩次報工，各自完工入庫
            wo = await ReleaseAsync(wo, s);
            var finished = Ref(await _sales.GetAsync(R.Id(wo)), w["入庫倉"])!.Value;
            await ReportAsync(R.Id(wo), 6);
            await ReportAsync(R.Id(wo), 4);
            Num(await _sales.GetAsync(R.Id(wo)), w["已完工量"]).Should().Be(10m);
            (await s.Rig!.BalanceAsync(make, finished)).Should().Be(10m, "完工入庫：期初 0＋完工 10");
            (await LineQtyAsync(orderId, "已完工量")).Should().Be(10m);

            // 轉出貨分兩批（從成品倉出）：第一批過帳後訂單仍是已確認；第二批過帳後自動轉已出貨
            var status = (await _sales.KeysAsync(R.Order))["狀態"];
            await ShipAsync(s, orderId, line, 4, finished);
            Str(await _sales.GetAsync(orderId), status).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已確認"));
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(4m);
            var second = await s.Rig.GetAsync(Id(await R.OkAsync(await ConvertAsync(keeper, s, orderId, line, 6, finished))));
            Str(await _sales.GetAsync(orderId), status).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已確認"), "第二批還沒過帳");
            await s.Rig.TransitionOk(keeper, second, "shipment", "已出貨");
            Str(await _sales.GetAsync(orderId), status).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已出貨"));

            // 對帳：已完工量、已出貨量都等於數量；成品庫存＝期初 0＋完工 10−出貨 10
            (await LineQtyAsync(orderId, "已完工量")).Should().Be(10m);
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m);
            (await RemainingAsync(orderId, line)).Should().Be(0m);
            (await s.Rig.BalanceAsync(make, finished)).Should().Be(0m);

            // 主管結案
            await _sales.MoveAsync(orderId, R.Order, "狀態", "已完成", _app.AsUser(Manager));
            Str(await _sales.GetAsync(orderId), status).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已完成"));
        }

        [Fact]
        public async Task CompletedOrder_LocksDownstream_ReopenOnlyManager_ThenCancelShipment()   // T-S11
        {
            var s = await OpenAsync(production: true, inventory: true);
            // 自製品三列（10、1、1）：確認時每列自動建出一張工令（s2e-b2 修正輪 2 必修 3：暫停工令與草稿工令 B、C 都是自動建出的）
            var make = await MakeItemAsync(s, opening: 12);
            var (order, lines) = await MakeOrderAsync(s, make, 10, 1, 1);
            var line = lines[0];
            var orderId = R.Id(order);
            var (other, otherLine) = await OrderAsync(s, 5);   // 草稿工令 C 之後改掛的另一張已確認訂單
            var orderNo = Str(order, (await _sales.KeysAsync(R.Order))["訂單號"])!;

            // 暫停工令：第 1 列自動建出的工令發放後暫停（暫停原因必填）；第 2、3 列自動建出的工令留在草稿當 B、C
            var w = await _sales.KeysAsync(R.Workorder);
            var holdWo = await AutoWorkorderAsync(line);
            await ReleaseAsync(holdWo, s);
            var holdReason = (await _sales.FieldsAsync(R.Workorder)).Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "暫停原因")
                .GetProperty("options")[0].GetProperty("value").GetString()!;
            await WoMoveAsync(await _sales.GetAsync(R.Id(holdWo)), "暫停", new() { [w["暫停原因"]] = holdReason });
            var draftB = await AutoWorkorderAsync(lines[1]);
            var draftC = await AutoWorkorderAsync(lines[2]);
            Str(draftB, w["狀態"]).Should().Be(await _sales.OptionAsync(R.Workorder, "狀態", "草稿"));
            Str(draftC, w["狀態"]).Should().Be(await _sales.OptionAsync(R.Workorder, "狀態", "草稿"));

            var shipment = await ShipAsync(s, orderId, line, 10);
            await ShipAsync(s, orderId, lines[1], 1);
            await ShipAsync(s, orderId, lines[2], 1);
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(10m);
            await _sales.MoveAsync(orderId, R.Order, "狀態", "已出貨");
            await _sales.MoveAsync(orderId, R.Order, "狀態", "已完成");

            var planner = _app.AsUser(Planner);
            var manager = _app.AsUser(Manager);

            async Task AssertLockedAsync(HttpResponseMessage res, string what)
            {
                var body = await BodyOf(res);
                res.StatusCode.Should().Be(HttpStatusCode.Conflict, what + "：" + body);
                body.Should().Contain("上游單據已結案：").And.Contain(orderNo, what).And.Contain("（已完成）");
            }

            // (1) 取消已過帳出貨單（只有庫存主管能轉到已取消，倉管沒有這條轉移，所以用主管）
            await AssertLockedAsync(await s.Rig!.TransitionAsync(manager, await s.Rig.GetAsync(Id(shipment)), "shipment", "已取消"), "取消出貨單");
            // (2) 取消暫停中的工令
            await AssertLockedAsync(await _sales.PutAsync(planner, R.Id(holdWo), new Dictionary<string, object?>
            {
                [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", "已取消")
            }), "取消暫停工令");
            // (3) 刪除草稿工令 B
            var rowVersion = (await _sales.GetAsync(R.Id(draftB))).GetProperty("rowVersion").GetString();
            await AssertLockedAsync(await planner.DeleteAsync($"{Base}/records/{R.Id(draftB)}?rowVersion={rowVersion}"), "刪除草稿工令");
            // (4) 草稿工令 C 改掛另一張已確認訂單的列
            await AssertLockedAsync(await _sales.PutAsync(planner, R.Id(draftC), new Dictionary<string, object?> { [w["來源訂單明細"]] = otherLine }), "改掛來源明細");

            // 重開：業務沒有這條轉移、被拒；主管成功
            var denied = await _sales.PutAsync(_app.AsUser(Sales), orderId, new Dictionary<string, object?>
            {
                [(await _sales.KeysAsync(R.Order))["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "已確認")
            });
            new[] { HttpStatusCode.Forbidden, HttpStatusCode.BadRequest }.Should().Contain(denied.StatusCode, await denied.Content.ReadAsStringAsync());
            (await _sales.GetAsync(orderId)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Order))["狀態"]).GetString()
                .Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已完成"), "業務重開被拒，訂單仍是已完成");
            await _sales.MoveAsync(orderId, R.Order, "狀態", "已確認", manager);

            // 重開後取消出貨單成功，已出貨量減少
            await s.Rig.TransitionOk(manager, await s.Rig.GetAsync(Id(shipment)), "shipment", "已取消");
            (await LineQtyAsync(orderId, "已出貨量")).Should().Be(0m);
            (await RemainingAsync(orderId, line)).Should().Be(10m);
            _ = other;
        }
    }
}
