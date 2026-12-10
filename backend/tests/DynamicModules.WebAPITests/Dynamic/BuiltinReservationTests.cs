using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Mcp;
using FluentAssertions;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4a 內建積木包的預留與可用量（設計 2026-12-03-inventory-enhancement-design.md §18 T-G24～T-G30、T-G33～T-G35）：
/// 訂單確認預留、部分預留與 reject、分倉、出貨釋放、取消與結案釋放、用掉別人預留的警告確認、不計入的倉、關掉預留、併發、可用量報表。
/// 品項「氣泡水」庫存單位瓶、箱＝24；訂單一律以箱下單。資料全部虛構。
/// 可用量走索引的 raw SQL 加總，整個類別進 PostgreSQL 雙跑集。
/// </summary>
[Trait("Category", "Postgres")]
public abstract partial class BuiltinReservationTests : IDisposable
{
    private const string Reserve = "inv-reserve", ReserveEvent = "inv-order-reserve", Conversion = "inv-order-to-shipment";
    private const string ReserveQty = "數量（庫存單位，預留正、釋放負）";
    private readonly TestApp _app = Mcp.McpTestKit.NewApp();
    private readonly R _sales;
    private readonly HttpClient _admin;
    private InventoryRig _rig = null!;
    private long _bottle, _box, _water, _customer;

    public BuiltinReservationTests()
    {
        _sales = new R(_app);
        _admin = _sales.Admin;
    }

    public void Dispose() => _app.Dispose();

    // ---- 準備 ----

    /// <summary>開銷售與庫存（不開採購）；倉管加進銷售查詢（轉出貨要看得到訂單）；建氣泡水與客戶。</summary>
    private async Task SetupAsync()
    {
        await _sales.OpenAsync("sales");
        _rig = await InventoryRig.OpenAsync(_admin, purchase: false);
        await _sales.AddMemberAsync("銷售查詢", Keeper);
        _bottle = await UnitIdAsync(_admin, "BTL");
        _box = await UnitIdAsync(_admin, "BOX");
        _water = await WaterAsync();
        _customer = await PartnerAsync(_admin, "晨曦機械");
    }

    private async Task<long> WaterAsync()
    {
        var i = await _sales.KeysAsync(ItemModule);
        var u = await _sales.KeysAsync("master-item-uom");
        return R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records", new
        {
            values = new Dictionary<string, object>
            {
                [i["品號"]] = "W-1", [i["名稱"]] = "氣泡水", [i["庫存單位"]] = _bottle, [i["參考售價（每預設銷售單位）"]] = 480, [i["預設銷售單位"]] = _box
            },
            details = new Dictionary<string, object[]>
            {
                ["master-item-uom"] = [new { values = new Dictionary<string, object> { [u["單位"]] = _box, [u["換算率"]] = 24 } }]
            }
        })));
    }

    /// <summary>倉庫；<paramref name="counts"/> 為 false 時不計入可用量。</summary>
    private async Task<long> WarehouseAsync(string code, string name, bool counts = true)
    {
        var id = await _rig.WarehouseAsync(code, name);
        if (!counts) await SetCountsAsync(id, false);
        return id;
    }

    private async Task SetCountsAsync(long warehouse, bool counts)
    {
        var res = await _sales.PutAsync(_admin, warehouse, new() { [(await _rig.F("warehouse"))["計入可用量"]] = counts });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<long> OrderAsync(decimal boxes, long? shipWarehouse = null)
    {
        var o = await _sales.KeysAsync(R.Order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var values = new Dictionary<string, object> { [o["客戶"]] = _customer };
        if (shipWarehouse is { } w) values[o["出貨倉"]] = w;
        return R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values,
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = _water, [ol["單位"]] = _box, [ol["數量"]] = boxes, [ol["單價"]] = 480 } }]
            }
        })));
    }

    private async Task<HttpResponseMessage> MoveOrderAsync(long order, string status, Dictionary<string, object?>? extra = null)
    {
        var o = await _sales.KeysAsync(R.Order);
        var values = new Dictionary<string, object?>(extra ?? new()) { [o["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", status) };
        return await _sales.PutAsync(_admin, order, values);
    }

    private async Task<long> ConfirmedOrderAsync(decimal boxes, long? shipWarehouse = null)
    {
        var order = await OrderAsync(boxes, shipWarehouse);
        var res = await MoveOrderAsync(order, "已確認");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
        return order;
    }

    private async Task<string> StatusOfAsync(long order) =>
        (await _sales.GetAsync(order)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Order))["狀態"]).GetString()!;

    /// <summary>訂單第 1 列某數字欄位；沒存過值回 null。</summary>
    private async Task<decimal?> LineNumAsync(long order, string label)
    {
        var line = (await _sales.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine)[0].GetProperty("values");
        return line.TryGetProperty((await _sales.KeysAsync(R.OrderLine))[label], out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : null;
    }

    /// <summary>訂單轉出貨（箱）並由倉管過帳。</summary>
    private async Task<JsonElement> ShipAsync(long order, decimal boxes, long warehouse)
    {
        var keeper = _app.AsUser(Keeper);
        var line = await _sales.FirstOrderLineAsync(order);
        var converted = await keeper.PostAsJsonAsync(R.ConvertUrl(order, Conversion), new
        {
            values = new Dictionary<string, object> { [(await _rig.F("shipment"))["出庫倉"]] = warehouse },
            lines = new[] { new { sourceLineId = line, quantity = boxes } }
        });
        var shipment = await _rig.GetAsync(Id(await R.OkAsync(converted)));
        return await _rig.TransitionOk(keeper, shipment, "shipment", "已出貨");
    }

    /// <summary>手動出貨單（不從訂單轉），以瓶出貨，草稿。</summary>
    private async Task<JsonElement> ManualShipmentAsync(long warehouse, decimal bottles)
    {
        var h = await _rig.F("shipment");
        var l = await _rig.F("shipment-line");
        return await PostOk(_admin, $"{Base}/modules/{_rig.Key("shipment")}/records", new
        {
            values = new Dictionary<string, object> { [h["客戶"]] = _customer, [h["出庫倉"]] = warehouse },
            details = new Dictionary<string, object[]>
            {
                [_rig.Key("shipment-line")] = [new { values = new Dictionary<string, object> { [l["品項"]] = _water, [l["單位"]] = _bottle, [l["數量"]] = bottles, [l["單價"]] = 20 } }]
            }
        });
    }

    private async Task<HttpResponseMessage> PostShipmentAsync(JsonElement shipment, string? acknowledge = null)
    {
        var f = await _rig.F("shipment");
        var req = new HttpRequestMessage(HttpMethod.Put, $"{Base}/records/{Id(shipment)}")
        {
            Content = JsonContent.Create(new
            {
                values = new Dictionary<string, object> { [f["狀態"]] = await _rig.Opt("shipment", "狀態", "已出貨") },
                rowVersion = shipment.GetProperty("rowVersion").GetString()
            })
        };
        if (acknowledge is not null) req.Headers.Add("X-Acknowledge", acknowledge);
        return await _admin.SendAsync(req);
    }

    /// <summary>預留帳合計（瓶）；指定倉庫時只算那個倉，<paramref name="noWarehouse"/> 只算沒指定倉的。</summary>
    private async Task<decimal> ReservedAsync(long? warehouse = null, bool noWarehouse = false)
    {
        var f = await _rig.F("reserve");
        var res = await _admin.GetAsync($"{Base}/modules/{Reserve}/records/paged?currentPage=1&pagesSize=200");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("items").EnumerateArray()
            .Where(x => Ref(x, f["品項"]) == _water)
            .Where(x => noWarehouse ? Ref(x, f["倉庫"]) is null : warehouse is null || Ref(x, f["倉庫"]) == warehouse)
            .Sum(x => Num(x, f[ReserveQty]) ?? 0);
    }

    private async Task<JsonElement> AvailableAsync(params long[] dims)
    {
        var res = await _admin.GetAsync($"{Base}/allocations/{Reserve}/available?dims={string.Join(",", dims)}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<decimal> AvailableQtyAsync(params long[] dims) => (await AvailableAsync(dims)).GetProperty("available").GetDecimal();

    private async Task<List<JsonElement>> ReportRowsAsync()
    {
        var res = await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability?first={_water}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("rows").EnumerateArray().ToList();
    }

    private static long? WarehouseOf(JsonElement row) =>
        row.GetProperty("dims")[1] is { ValueKind: JsonValueKind.Object } d ? d.GetProperty("id").GetInt64() : null;

    private static JsonElement RowOf(List<JsonElement> rows, long? warehouse) => rows.Single(r => WarehouseOf(r) == warehouse);

    private static decimal N(JsonElement row, string name) => row.GetProperty(name).GetDecimal();

    private static async Task<string> Body(HttpResponseMessage res) => R.Text(await res.Content.ReadAsStringAsync());

    /// <summary>改預留事件第一個效果的某個鍵，或整個事件的啟用（設計器同一個 PUT）。</summary>
    private async Task UpdateReserveEventAsync(Action<JsonObject> change)
    {
        var current = JsonNode.Parse((await JsonOf(await _admin.GetAsync($"{Base}/events/{ReserveEvent}"))).GetRawText())!.AsObject();
        var input = new JsonObject
        {
            ["key"] = ReserveEvent, ["name"] = current["name"]!.DeepClone(), ["sourceModuleKey"] = current["sourceModuleKey"]!.DeepClone(),
            ["active"] = current["active"]!.DeepClone(), ["definition"] = current["definition"]!.DeepClone()
        };
        change(input);
        var res = await _admin.PutAsJsonAsync($"{Base}/events/{ReserveEvent}", input);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Trait("Category", "Postgres")]
    public sealed class Part1 : BuiltinReservationTests
    {
        // ---- T-G24 ----

        [Fact]
        public async Task TG24_Confirm_Reserves240_Line10Boxes_ShortZero()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 300);

            var order = await ConfirmedOrderAsync(10);

            (await ReservedAsync()).Should().Be(240m);
            (await LineNumAsync(order, "已預留")).Should().Be(10m);
            (await LineNumAsync(order, "缺量")).Should().Be(0m);
            (await AvailableQtyAsync(_water)).Should().Be(60m);
        }

        // ---- T-G25 ----

        [Fact]
        public async Task TG25_Short_PartialReserves100_ShortShown_RejectMode409OrderStaysDraft()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 100);

            var order = await ConfirmedOrderAsync(10);

            (await ReservedAsync()).Should().Be(100m);
            (await LineNumAsync(order, "已預留")).Should().Be(4.167m, "100 ÷ 24 取 3 位");
            (await LineNumAsync(order, "缺量")).Should().Be(5.833m);

            await UpdateReserveEventAsync(e => e["definition"]!["effects"]![0]!["onShort"] = "reject");
            var second = await OrderAsync(10);
            var rejected = await MoveOrderAsync(second, "已確認");

            var body = await Body(rejected);
            rejected.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("AllocationShort").And.Contain("可用量不足");
            (await StatusOfAsync(second)).Should().Be(await _sales.OptionAsync(R.Order, "狀態", "草稿"));
            (await ReservedAsync()).Should().Be(100m, "被擋的那張沒有留下預留");
        }

        // ---- T-G26 ----

        [Fact]
        public async Task TG26_ShipWarehouse_ReservesTaichung50_CompanyDrops50_ShipFromTaipeiReleases48()
        {
            await SetupAsync();
            var taipei = await WarehouseAsync("WH-TP", "台北倉");
            var taichung = await WarehouseAsync("WH-TC", "台中倉");
            await _rig.OpeningAsync(taipei, _water, 200);
            await _rig.OpeningAsync(taichung, _water, 50);

            var order = await ConfirmedOrderAsync(10, taichung);

            (await ReservedAsync(taichung)).Should().Be(50m, "台中只有 50，部分預留");
            (await AvailableQtyAsync(_water)).Should().Be(200m, "全公司 250 − 50");
            (await AvailableQtyAsync(_water, taichung)).Should().Be(0m);

            await ShipAsync(order, 2, taipei);

            (await ReservedAsync()).Should().Be(2m, "依訂單列釋放 48");
            (await AvailableQtyAsync(_water)).Should().Be(200m, "現量少 48、預留也少 48");
        }

        // ---- T-G27 ----

        [Fact]
        public async Task TG27_ShipReleases192_CancelShipmentDoesNotReReserve()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 300);
            var order = await ConfirmedOrderAsync(10, main);
            (await ReservedAsync()).Should().Be(240m);

            var shipment = await ShipAsync(order, 8, main);

            (await ReservedAsync()).Should().Be(48m, "釋放 192");
            (await LineNumAsync(order, "已預留")).Should().Be(2m);
            (await LineNumAsync(order, "缺量")).Should().Be(0m, "未出 2 箱、已預留 2 箱");

            await _rig.TransitionOk(_admin, await _rig.GetAsync(Id(shipment)), "shipment", "已取消");

            (await ReservedAsync()).Should().Be(48m, "出貨取消不自動補預留（D-13）");
            (await LineNumAsync(order, "缺量")).Should().Be(8m, "退回未出 10 箱、已預留 2 箱");
        }

        // ---- T-G28 ----

        [Fact]
        public async Task TG28_CancelReleasesAll_NotBlockedByReserveLedger_ShortCloseReleasesAll()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 600);
            var cancelled = await ConfirmedOrderAsync(10, main);
            var closed = await ConfirmedOrderAsync(10, main);
            (await ReservedAsync()).Should().Be(480m);

            var cancel = await MoveOrderAsync(cancelled, "已取消", new() { [(await _sales.KeysAsync(R.Order))["取消原因"]] = "客戶取消" });
            cancel.StatusCode.Should().Be(HttpStatusCode.OK, await Body(cancel));
            (await ReservedAsync()).Should().Be(240m, "取消全釋放，預留帳不算下游單據（C-15）");

            await ShipAsync(closed, 4, main);
            var close = await MoveOrderAsync(closed, "已完成");
            close.StatusCode.Should().Be(HttpStatusCode.OK, await Body(close));
            (await ReservedAsync()).Should().Be(0m, "短交結案釋放剩下的 144");
        }

        // ---- T-G29 ----

        [Fact]
        public async Task TG29_UseOthersReservation_Warn409_AcknowledgeOk_BlockIgnoresAcknowledge()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 240);
            await ConfirmedOrderAsync(10, main);
            (await AvailableQtyAsync(_water)).Should().Be(0m);

            var first = await ManualShipmentAsync(main, 24);
            var warned = await PostShipmentAsync(first);

            var body = await Body(warned);
            warned.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("AllocationGuardWarning").And.Contain($"allocation:{Reserve}").And.Contain("已佔用");
            (await _rig.BalanceAsync(_water, main)).Should().Be(240m, "沒確認就不過帳");

            var acknowledged = await PostShipmentAsync(first, $"allocation:{Reserve}");
            acknowledged.StatusCode.Should().Be(HttpStatusCode.OK, await Body(acknowledged));
            (await _rig.BalanceAsync(_water, main)).Should().Be(216m);

            var policies = await _admin.PutAsJsonAsync($"{Base}/modules/{Reserve}/ledger/policies", new { guardSeverity = "block" });
            policies.StatusCode.Should().Be(HttpStatusCode.OK, await policies.Content.ReadAsStringAsync());
            var second = await ManualShipmentAsync(main, 24);
            var blocked = await PostShipmentAsync(second, $"allocation:{Reserve}");

            body = await Body(blocked);
            blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
            body.Should().Contain("AllocationGuardBlocked");
            (await _rig.BalanceAsync(_water, main)).Should().Be(216m);
        }

        [Fact]
        public async Task TG29_Mcp_WithoutAcknowledge_Blocked()
        {
            await SetupAsync();
            Mcp.McpTestKit.EnableMcp(_app);
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 240);
            await ConfirmedOrderAsync(10, main);
            var shipment = await ManualShipmentAsync(main, 24);
            var token = Mcp.McpTestKit.IssueToken(_app, "admin", McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw;
            await using var mcp = await Mcp.McpTestKit.ConnectAsync(_app, token);
            var f = await _rig.F("shipment");

            var args = new Dictionary<string, object?>
            {
                ["recordId"] = Id(shipment), ["rowVersion"] = shipment.GetProperty("rowVersion").GetString(), ["idempotencyKey"] = "k-" + Guid.NewGuid().ToString("N"),
                ["values"] = new Dictionary<string, object> { [f["狀態"]] = await _rig.Opt("shipment", "狀態", "已出貨") }
            };
            var result = (await mcp.CallToolAsync("update_record", JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args)))).StructuredContent!.Value;

            result.TryGetProperty("error", out var error).Should().BeTrue(result.GetRawText());
            error.GetRawText().Should().Contain($"allocation:{Reserve}");
            (await _rig.BalanceAsync(_water, main)).Should().Be(240m, "MCP 沒帶 acknowledge 一律擋");
        }
    }

    [Trait("Category", "Postgres")]
    public sealed class Part2 : BuiltinReservationTests
    {
        // ---- T-G30 ----

        [Fact]
        public async Task TG30_UncountedWarehouse_NotAvailable_FlipWithReservation_NotBlocked_ReportShowsOverReserved()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            var defective = await WarehouseAsync("WH-NG", "不良品倉", counts: false);
            await _rig.OpeningAsync(main, _water, 100);
            await _rig.OpeningAsync(defective, _water, 50);

            (await AvailableQtyAsync(_water)).Should().Be(100m, "不良品倉不計入");
            var ng = RowOf(await ReportRowsAsync(), defective);
            N(ng, "onHand").Should().Be(0m);
            N(ng, "excluded").Should().Be(50m);

            await ConfirmedOrderAsync(2, main);
            await SetCountsAsync(main, false);

            var row = RowOf(await ReportRowsAsync(), main);
            N(row, "onHand").Should().Be(0m);
            N(row, "excluded").Should().Be(100m);
            N(row, "allocated").Should().Be(48m);
            N(row, "available").Should().Be(-48m, "超額預留");
            (await AvailableQtyAsync(_water)).Should().Be(-48m);
        }

        // ---- T-G33 ----

        [Fact]
        public async Task TG33_ReserveEventOff_ConfirmNoReserve_ShipNoErrors_AvailableEqualsOnHand()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 300);
            await UpdateReserveEventAsync(e => e["active"] = false);

            var order = await ConfirmedOrderAsync(10, main);
            (await ReservedAsync()).Should().Be(0m);
            await ShipAsync(order, 2, main);

            (await ReservedAsync()).Should().Be(0m);
            (await AvailableQtyAsync(_water)).Should().Be(252m, "現有 300 − 出貨 48");
            (await LineNumAsync(order, "缺量")).Should().Be(8m, "沒有預留，未出的都是缺量");
        }

        /// <summary>⚠️ 查證 1（D-45）：預留事件的啟用屬客戶。停用不讓整合變成 Blocked，銷售關閉再重開（暫停後恢復）也不會把它打開。</summary>
        [Fact]
        public async Task ActiveIsPolicy_CustomerDisablesReserve_IntegrationStaysActive_ResumeKeepsItOff()
        {
            await SetupAsync();
            await UpdateReserveEventAsync(e => e["active"] = false);

            _sales.IntegrationStatusOf("inventory", "fromSales").Should().Be(Application.Dynamic.AppService.Integrations.IntegrationStatus.Active);

            await _sales.CloseAsync("sales");
            (await _admin.PostAsync($"{Apps}/sales/reopen", null)).EnsureSuccessStatusCode();

            _sales.IntegrationStatusOf("inventory", "fromSales").Should().Be(Application.Dynamic.AppService.Integrations.IntegrationStatus.Active);
            (await JsonOf(await _admin.GetAsync($"{Base}/events/{ReserveEvent}"))).GetProperty("active").GetBoolean()
                .Should().BeFalse("恢復時不替客戶打開");
        }

        /// <summary>審查 R10：關預留 → 關銷售 → 管理員重試整合 → 重開銷售，預留仍維持客戶關掉的狀態（D-45 不得有例外）。</summary>
        [Fact]
        public async Task ActiveIsPolicy_RetryWhilePartnerClosed_DoesNotReopenCustomerDisabledReserve()
        {
            await SetupAsync();
            await UpdateReserveEventAsync(e => e["active"] = false);
            await _sales.CloseAsync("sales");

            var retry = await _admin.PostAsync($"{Apps}/inventory/integrations/fromSales/retry", null);
            ((int)retry.StatusCode).Should().BeLessThan(500, await retry.Content.ReadAsStringAsync());
            (await _admin.PostAsync($"{Apps}/sales/reopen", null)).EnsureSuccessStatusCode();

            _sales.IntegrationStatusOf("inventory", "fromSales").Should().Be(Application.Dynamic.AppService.Integrations.IntegrationStatus.Active);
            (await JsonOf(await _admin.GetAsync($"{Base}/events/{ReserveEvent}"))).GetProperty("active").GetBoolean()
                .Should().BeFalse("重試不能以出廠值重建恢復清單，把客戶關掉的預留打開");
        }

        // ---- T-G34 ----

        [Fact]
        public async Task TG34_TwoConfirmsAtOnce_TotalNeverExceedsAvailable()
        {
            await SetupAsync();
            var main = await WarehouseAsync("WH-A", "主倉");
            await _rig.OpeningAsync(main, _water, 240);
            var a = await OrderAsync(10);
            var b = await OrderAsync(10);

            var results = await Task.WhenAll(MoveOrderAsync(a, "已確認"), MoveOrderAsync(b, "已確認"));

            results.Should().OnlyContain(r => r.StatusCode == HttpStatusCode.OK || r.StatusCode == HttpStatusCode.Conflict);
            var reserved = await ReservedAsync();
            reserved.Should().BeLessThanOrEqualTo(240m);
            if (results.All(r => r.StatusCode == HttpStatusCode.OK)) reserved.Should().Be(240m, "部分預留：先到的拿 240，後到的拿 0");
            (await AvailableQtyAsync(_water)).Should().BeGreaterThanOrEqualTo(0m);
        }

        // ---- T-G35 ----

        [Fact]
        public async Task TG35_Report_MatchesApi_ByWarehouseAndUnspecified()
        {
            await SetupAsync();
            var taipei = await WarehouseAsync("WH-TP", "台北倉");
            var taichung = await WarehouseAsync("WH-TC", "台中倉");
            var defective = await WarehouseAsync("WH-NG", "不良品倉", counts: false);
            await _rig.OpeningAsync(taipei, _water, 200);
            await _rig.OpeningAsync(taichung, _water, 50);
            await _rig.OpeningAsync(defective, _water, 30);
            await ConfirmedOrderAsync(1, taichung);
            await ConfirmedOrderAsync(2);

            var rows = await ReportRowsAsync();

            rows.Should().HaveCount(4);
            (N(RowOf(rows, taipei), "onHand"), N(RowOf(rows, taipei), "allocated")).Should().Be((200m, 0m));
            (N(RowOf(rows, taichung), "onHand"), N(RowOf(rows, taichung), "allocated"), N(RowOf(rows, taichung), "available")).Should().Be((50m, 24m, 26m));
            (N(RowOf(rows, defective), "onHand"), N(RowOf(rows, defective), "excluded")).Should().Be((0m, 30m));
            (N(RowOf(rows, null), "onHand"), N(RowOf(rows, null), "allocated")).Should().Be((0m, 48m), "沒指定倉的預留");
            RowOf(rows, taipei).GetProperty("unit").GetString().Should().NotBeNullOrEmpty();

            var company = await AvailableAsync(_water);
            company.GetProperty("onHand").GetDecimal().Should().Be(rows.Sum(r => N(r, "onHand")));
            company.GetProperty("allocated").GetDecimal().Should().Be(rows.Sum(r => N(r, "allocated")));
            company.GetProperty("available").GetDecimal().Should().Be(178m);
            (await AvailableQtyAsync(_water, taichung)).Should().Be(26m, "台中這一層較少");
            (await AvailableQtyAsync(_water, taipei)).Should().Be(178m, "台北這一層 200，被全公司 178 壓住");
            // 報表的可用與單點 API 同義（審查 R7）：各層取最小值
            N(RowOf(rows, taipei), "available").Should().Be(178m, "報表台北列和單點 API 一樣被全公司壓住");
            N(RowOf(rows, taichung), "available").Should().Be(26m);
            N(RowOf(rows, defective), "available").Should().Be(0m);
            N(RowOf(rows, null), "available").Should().Be(178m, "沒指定倉的列只看全公司這一層");

            // 合計與篩選（審查 S2，§9.7）：合計＝列出的列加總，可用＝現量－已佔用（＝全公司 178）；篩選項有品項與品項主檔上的分類
            var report = await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability?first={_water}"));
            var totals = report.GetProperty("totals");
            (totals.GetProperty("onHand").GetDecimal(), totals.GetProperty("allocated").GetDecimal(), totals.GetProperty("excluded").GetDecimal(), totals.GetProperty("available").GetDecimal())
                .Should().Be((250m, 72m, 30m, 178m));
            totals.GetProperty("mixedUnits").GetBoolean().Should().BeFalse("只有一個品項，單位相同");
            totals.GetProperty("unit").GetString().Should().Be(RowOf(rows, taipei).GetProperty("unit").GetString());
            var filters = report.GetProperty("filters").EnumerateArray().ToList();
            filters[0].GetProperty("key").GetString().Should().Be("first");
            filters[0].GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()).Should().Contain(_water.ToString());
            var category = filters.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "分類");
            var categoryKey = category.GetProperty("key").GetString();
            foreach (var option in category.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("value").GetString()))
            {
                var only = await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability?where[{categoryKey}]={option}"));
                only.GetProperty("rows").GetArrayLength().Should().BeGreaterThan(0);
            }
            var none = await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability?where[{categoryKey}]=opt_0"));
            none.GetProperty("rows").GetArrayLength().Should().Be(0);
            none.GetProperty("totals").GetProperty("onHand").GetDecimal().Should().Be(0m);
            (await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability?where[1]=x")).StatusCode.Should().Be(HttpStatusCode.BadRequest, "不是篩選欄位");

            // 前端入口：佔用帳的 schema 帶 allocation 旗標（清單頁的可用量按鈕），一般模組不帶；訂單明細有提示描述，第一維度是列上的品項
            var schema = await (await _admin.GetAsync($"{Base}/modules/{Reserve}/schema")).Content.ReadFromJsonAsync<JsonElement>();
            schema.GetProperty("allocation").GetBoolean().Should().BeTrue();
            var order = await (await _admin.GetAsync($"{Base}/modules/sales-order/schema")).Content.ReadFromJsonAsync<JsonElement>();
            order.TryGetProperty("allocation", out _).Should().BeFalse();
            var hints = await (await _admin.GetAsync($"{Base}/modules/sales-order-line/availability-hints")).Content.ReadFromJsonAsync<JsonElement>();
            var hint = hints.EnumerateArray().Should().ContainSingle().Subject;
            hint.GetProperty("allocationModuleKey").GetString().Should().Be(Reserve);
            hint.GetProperty("dims")[0].GetProperty("side").GetString().Should().Be("line");

            // 出貨明細也有提示（審查 S1，§9.7）：釋放效果的 each，維度依參照目標對應到列上的品項、表頭的倉庫
            var shipHints = await (await _admin.GetAsync($"{Base}/modules/{_rig.Key("shipment-line")}/availability-hints")).Content.ReadFromJsonAsync<JsonElement>();
            var shipHint = shipHints.EnumerateArray().Should().ContainSingle().Subject;
            shipHint.GetProperty("allocationModuleKey").GetString().Should().Be(Reserve);
            shipHint.GetProperty("dims").EnumerateArray().Select(d => d.GetProperty("side").GetString()).Should().Equal("line", "header");
        }

        /// <summary>複審 N4：列出的列單位不同時，合計不加總數量（回 null 並標 mixedUnits），畫面改顯示「單位不同，不合計」。</summary>
        [Fact]
        public async Task N4_Report_MixedUnits_NoQuantityTotals()
        {
            await SetupAsync();
            var taipei = await WarehouseAsync("WH-TP", "台北倉");
            var i = await _sales.KeysAsync(ItemModule);
            var juice = R.Id(await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{ItemModule}/records", new
            {
                values = new Dictionary<string, object> { [i["品號"]] = "J-1", [i["名稱"]] = "果汁禮盒", [i["庫存單位"]] = _box, [i["參考售價（每預設銷售單位）"]] = 300 }
            })));
            await _rig.OpeningAsync(taipei, _water, 10);
            await _rig.OpeningAsync(taipei, juice, 5);

            var mixed = (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability"))).GetProperty("totals");
            mixed.GetProperty("mixedUnits").GetBoolean().Should().BeTrue();
            foreach (var key in new[] { "onHand", "excluded", "allocated", "available", "unit" })
                (mixed.TryGetProperty(key, out var v) ? v.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, $"單位不同不合計 {key}，不能顯示 10 + 5 = 15");

            var single = (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Reserve}/availability?first={juice}"))).GetProperty("totals");
            (single.GetProperty("mixedUnits").GetBoolean(), single.GetProperty("onHand").GetDecimal()).Should().Be((false, 5m), "篩到單一品項就照常合計");
        }
    }
}
