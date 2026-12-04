using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using static DynamicModules.WebAPITests.Dynamic.InventoryRig;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建採購的變更流程（走原簽核）與銷售、採購明細的超交、超收容許 %（s2f 設計 §5、§8；驗收 T-F12a、T-F12b、T-F21a 內建、T-F22a 內建、
/// T-F24、T-F26b、T-F27b、Review Focus 5）。
/// </summary>
[Trait("Category", "Postgres")]
public class BuiltinAmendToleranceTests : IDisposable
{
    private const string PoToReceipt = "inv-po-to-receipt", OrderToShipment = "inv-order-to-shipment";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public BuiltinAmendToleranceTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    // ---- 共用 ----

    /// <summary>改共用主檔一筆記錄的某個欄位（依 zh-TW 標籤）。</summary>
    private async Task SetMasterAsync(string moduleKey, long id, string label, object? value)
    {
        var keys = await FieldsByLabel(_admin, moduleKey);
        var record = await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{id}", new
        {
            values = new Dictionary<string, object?> { [keys[label]] = value }, rowVersion = record.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private static async Task<JsonElement> OkAsync(HttpResponseMessage res, HttpStatusCode code = HttpStatusCode.OK)
    {
        res.StatusCode.Should().Be(code, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<JsonElement> AmendmentsAsync(long id)
    {
        var list = await JsonOf(await _admin.GetAsync($"{Base}/records/{id}/amendments"));
        return list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("items");
    }

    // ---- 採購變更（T-F12a、T-F12b、Review Focus 5） ----

    private sealed record PoCase(InventoryRig Rig, long Id);

    /// <summary>開採購（不開庫存）、建一張已確認的採購單：單價 price × 數量 100。</summary>
    private async Task<PoCase> ConfirmedPoAsync(decimal price)
    {
        var rig = await InventoryRig.OpenAsync(_admin, inventory: false);
        var supplier = await rig.SupplierAsync("晨曦供應");
        var item = await rig.ItemAsync("六角螺絲", price: price);
        var po = await rig.ConfirmPoAsync(_admin, await rig.PoDraftAsync(supplier, item, 100), _app.AsUser(Manager), Manager);
        return new PoCase(rig, Id(po));
    }

    private async Task<string> PoStatusAsync(PoCase c) =>
        Str(await c.Rig.GetAsync(c.Id), (await c.Rig.F("po"))["狀態"])!;

    /// <summary>以 PUT 改表頭（可帶狀態與變更原因）。</summary>
    private async Task<HttpResponseMessage> PutPoAsync(PoCase c, Dictionary<string, object> byLabel, string? reason = null)
    {
        var f = await c.Rig.F("po");
        var record = await c.Rig.GetAsync(c.Id);
        var values = new Dictionary<string, object>();
        foreach (var (label, value) in byLabel)
            values[f[label]] = label == "狀態" ? await c.Rig.Opt("po", "狀態", (string)value) : value;
        return await _admin.PutAsJsonAsync($"{Base}/records/{c.Id}", new
        {
            values, rowVersion = record.GetProperty("rowVersion").GetString(), amendReason = reason
        });
    }

    private async Task EnterChangingAsync(PoCase c)
    {
        await OkAsync(await PutPoAsync(c, new() { ["狀態"] = "變更中" }, "供應商延後出貨"));
        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "變更中"));
    }

    private async Task ApproveAllAsync(PoCase c)
    {
        for (var guard = 0; guard < 5 && await c.Rig.CurrentApprovalAsync(c.Id) is not null; guard++)
            await OkAsync(await c.Rig.ApprovePoAsync(_app.AsUser(Manager), Manager, c.Id));
    }

    [Fact]
    public async Task PoAmend_DirectReconfirm_NeedsSubmit_ThenApprove()   // T-F12a
    {
        var c = await ConfirmedPoAsync(price: 500);   // 未稅 50000：落在既有金額流程
        await EnterChangingAsync(c);
        await OkAsync(await PutPoAsync(c, new() { ["預定交期"] = "2031-02-01" }));

        var direct = await PutPoAsync(c, new() { ["狀態"] = "已確認" });
        direct.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        R.Text(await direct.Content.ReadAsStringAsync()).Should().Contain("這個狀態需要送出簽核");

        (await c.Rig.SubmitPoAsync(_admin, await c.Rig.GetAsync(c.Id))).StatusCode.Should().Be(HttpStatusCode.Created);
        await ApproveAllAsync(c);

        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "已確認"));
        var amendment = (await AmendmentsAsync(c.Id)).EnumerateArray().Single();
        amendment.GetProperty("closedUserId").GetString().Should().Be(Manager, "觸發同意的使用者");
        amendment.GetProperty("diff").GetProperty("header").EnumerateArray()
            .Select(h => h.GetProperty("fieldLabel").GetString()).Should().Contain("預定交期");
    }

    [Fact]
    public async Task PoAmend_BelowThreshold_DirectConfirm()   // T-F12b
    {
        var c = await ConfirmedPoAsync(price: 10);   // 未稅 1000：沒有符合的流程，送簽直接確認
        await EnterChangingAsync(c);
        await OkAsync(await PutPoAsync(c, new() { ["預定交期"] = "2031-02-01" }));

        (await c.Rig.SubmitPoAsync(_admin, await c.Rig.GetAsync(c.Id))).StatusCode.Should().Be(HttpStatusCode.OK);

        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "已確認"));
        (await AmendmentsAsync(c.Id)).EnumerateArray().Single().GetProperty("closedTime").ValueKind.Should().Be(JsonValueKind.String);
    }

    [Fact]
    public async Task PoAmend_RejectedStaysChanging_EditAndResubmit_ClosesOnce()   // Review Focus 5
    {
        var c = await ConfirmedPoAsync(price: 500);
        await EnterChangingAsync(c);
        await OkAsync(await PutPoAsync(c, new() { ["預定交期"] = "2031-02-01" }));
        (await c.Rig.SubmitPoAsync(_admin, await c.Rig.GetAsync(c.Id))).StatusCode.Should().Be(HttpStatusCode.Created);

        (await PutPoAsync(c, new() { ["備註"] = "簽核中改" })).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var current = (await c.Rig.CurrentApprovalAsync(c.Id))!.Value;
        var task = current.GetProperty("stages").EnumerateArray().SelectMany(s => s.GetProperty("tasks").EnumerateArray())
            .First(t => t.GetProperty("status").GetString() == "open" && t.GetProperty("assigneeUserId").GetString() == Manager);
        await OkAsync(await _app.AsUser(Manager).PostAsJsonAsync($"{Base}/approval-tasks/{task.GetProperty("id").GetInt64()}/reject",
            new { rowVersion = current.GetProperty("rowVersion").GetString(), comment = "交期再確認", to = "initiator" }));

        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "變更中"), "內建採購流程沒有駁回目標，留在送簽來源狀態");
        var open = (await AmendmentsAsync(c.Id)).EnumerateArray().Single();
        (open.TryGetProperty("closedTime", out var ct) && ct.ValueKind == JsonValueKind.String).Should().BeFalse("駁回不結束變更紀錄");

        await OkAsync(await PutPoAsync(c, new() { ["預定交期"] = "2031-03-01" }));
        (await c.Rig.SubmitPoAsync(_admin, await c.Rig.GetAsync(c.Id))).StatusCode.Should().Be(HttpStatusCode.Created);
        await ApproveAllAsync(c);

        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "已確認"));
        var closed = (await AmendmentsAsync(c.Id)).EnumerateArray().Single();
        closed.GetProperty("seq").GetInt32().Should().Be(1);
        closed.GetProperty("closedTime").ValueKind.Should().Be(JsonValueKind.String);
        closed.GetProperty("diff").GetProperty("header").EnumerateArray()
            .Single(h => h.GetProperty("fieldLabel").GetString() == "預定交期").GetProperty("newText").GetString().Should().Contain("2031-03-01");
    }

    [Fact]
    public async Task PoAmend_Withdrawn_EditAndResubmit()
    {
        var c = await ConfirmedPoAsync(price: 500);
        await EnterChangingAsync(c);
        await OkAsync(await PutPoAsync(c, new() { ["預定交期"] = "2031-02-01" }));
        (await c.Rig.SubmitPoAsync(_admin, await c.Rig.GetAsync(c.Id))).StatusCode.Should().Be(HttpStatusCode.Created);

        var current = (await c.Rig.CurrentApprovalAsync(c.Id))!.Value;
        await OkAsync(await _admin.PostAsJsonAsync($"{Base}/approval-instances/{current.GetProperty("id").GetInt64()}/withdraw",
            new { rowVersion = current.GetProperty("rowVersion").GetString() }));
        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "變更中"));

        await OkAsync(await PutPoAsync(c, new() { ["預定交期"] = "2031-03-01" }));
        (await c.Rig.SubmitPoAsync(_admin, await c.Rig.GetAsync(c.Id))).StatusCode.Should().Be(HttpStatusCode.Created);
        await ApproveAllAsync(c);

        (await PoStatusAsync(c)).Should().Be(await c.Rig.Opt("po", "狀態", "已確認"));
        (await AmendmentsAsync(c.Id)).EnumerateArray().Should().ContainSingle();
    }

    // ---- 容許比例（T-F21a、T-F22a、T-F24、T-F26b 內建） ----

    private async Task<(R Sales, long Order, long Line)> OrderAsync(long customer, long item, decimal qty, bool confirm = true)
    {
        var sales = new R(_app);
        var o = await sales.KeysAsync(R.Order);
        var ol = await sales.KeysAsync(R.OrderLine);
        var order = await R.OkAsync(await _admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = qty, [ol["單價"]] = 120 } }]
            }
        }));
        if (confirm) await sales.MoveAsync(R.Id(order), R.Order, "狀態", "已確認");
        var line = Id((await sales.GetAsync(R.Id(order))).GetProperty("details").GetProperty(R.OrderLine)[0]);
        return (sales, R.Id(order), line);
    }

    private async Task<decimal?> LineValueAsync(string lineModule, long orderId, string label)
    {
        var key = (await FieldsByLabel(_admin, lineModule))[label];
        var line = (await JsonOf(await _admin.GetAsync($"{Base}/records/{orderId}"))).GetProperty("details").GetProperty(lineModule)[0];
        return Num(line, key);
    }

    [Fact]
    public async Task Order_TolerancePickup_CustomerItemBlank()   // T-F21a 內建版
    {
        var sales = new R(_app);
        await sales.OpenAsync("sales");
        var item = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        await SetMasterAsync(ItemModule, item, "超交容許 %", 10);
        var five = await PartnerAsync(_admin, "晨曦機械");
        await SetMasterAsync(BuiltInMasterTests.Partner, five, "超交容許 %", 5);
        var blank = await PartnerAsync(_admin, "遠山工坊");
        var plain = await ItemAsync(_admin, "墊片", no: "A-200", price: 10, cost: 8, unit: "盒");

        var (_, o1, _) = await OrderAsync(five, item, 10, confirm: false);
        (await LineValueAsync(R.OrderLine, o1, "超交容許 %")).Should().Be(5);
        var (_, o2, _) = await OrderAsync(blank, item, 10, confirm: false);
        (await LineValueAsync(R.OrderLine, o2, "超交容許 %")).Should().Be(10);
        var (_, o3, _) = await OrderAsync(blank, plain, 10, confirm: false);
        (await LineValueAsync(R.OrderLine, o3, "超交容許 %")).Should().BeNull();
    }

    [Fact]
    public async Task OrderToShipment_LinePct5_Over105Blocked()   // T-F22a 內建版
    {
        var sales = new R(_app);
        await sales.OpenAsync("sales");
        var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
        var warehouse = await rig.WarehouseAsync("WH-A", "主倉");
        var item = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        await SetMasterAsync(ItemModule, item, "超交容許 %", 5);
        var (_, order, line) = await OrderAsync(await PartnerAsync(_admin, "晨曦機械"), item, 100);
        var shipHeader = await rig.F("shipment");
        Task<HttpResponseMessage> ShipAsync(decimal qty) => _admin.PostAsJsonAsync(R.ConvertUrl(order, OrderToShipment), new
        {
            values = new Dictionary<string, object> { [shipHeader["出庫倉"]] = warehouse },
            lines = new[] { new { sourceLineId = line, quantity = qty } }
        });

        await ToleranceKit.FieldErrorAsync(await ShipAsync(106), "lines[0].quantity", ToleranceKit.OverLimit);
        await OkAsync(await ShipAsync(105), HttpStatusCode.Created);
    }

    [Fact]
    public async Task PoToReceipt_LinePct3_Receive103()   // T-F24
    {
        var rig = await InventoryRig.OpenAsync(_admin);
        var warehouse = await rig.WarehouseAsync("WH-A", "主倉");
        var supplier = await rig.SupplierAsync("晨曦供應");
        await SetMasterAsync(BuiltInMasterTests.Partner, supplier, "超收容許 %", 3);
        var item = await rig.ItemAsync("六角螺絲", price: 10);
        var po = await rig.ConfirmPoAsync(_admin, await rig.PoDraftAsync(supplier, item, 100), _admin, "admin");
        var poLine = Id(po.GetProperty("details").GetProperty(rig.Key("po-line"))[0]);
        Num(po.GetProperty("details").GetProperty(rig.Key("po-line"))[0], (await rig.F("po-line"))["超收容許 %"]).Should().Be(3);
        var receiptHeader = await rig.F("receipt");
        Task<HttpResponseMessage> ReceiveAsync(decimal qty) => _admin.PostAsJsonAsync($"{Base}/records/{Id(po)}/conversions/{PoToReceipt}/convert", new
        {
            values = new Dictionary<string, object> { [receiptHeader["入庫倉"]] = warehouse },
            lines = new[] { new { sourceLineId = poLine, quantity = qty } }
        });

        await ToleranceKit.FieldErrorAsync(await ReceiveAsync(104), "lines[0].quantity", ToleranceKit.OverLimit);
        await OkAsync(await ReceiveAsync(103), HttpStatusCode.Created);
    }

    [Fact]
    public async Task SalesOnly_ManualDelivered105Ok_106Blocked()   // T-F26b
    {
        var sales = new R(_app);
        await sales.OpenAsync("sales");
        var item = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        await SetMasterAsync(ItemModule, item, "超交容許 %", 5);
        var (_, order, line) = await OrderAsync(await PartnerAsync(_admin, "晨曦機械"), item, 100);
        var key = (await FieldsByLabel(_admin, R.OrderLine))["已出貨量"];

        async Task<HttpResponseMessage> DeliveredAsync(decimal qty)
        {
            var record = await JsonOf(await _admin.GetAsync($"{Base}/records/{order}"));
            var row = record.GetProperty("details").GetProperty(R.OrderLine)[0];
            return await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
            {
                values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [R.OrderLine] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [key] = qty } }]
                }
            });
        }

        await OkAsync(await DeliveredAsync(105));
        (await LineValueAsync(R.OrderLine, order, "已出貨量")).Should().Be(105);
        (await DeliveredAsync(106)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Shipped10_Pct5_ReduceTo9_6_Ok_9_5_409()   // T-F10 內建版（銷售＋庫存；完工量那一步由平台測試 Done10_Pct5_* 涵蓋）
    {
        var sales = new R(_app);
        await sales.OpenAsync("sales");
        var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
        var warehouse = await rig.WarehouseAsync("WH-A", "主倉");
        var item = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "kg");
        await SetMasterAsync(ItemModule, item, "超交容許 %", 5);
        var (_, order, line) = await OrderAsync(await PartnerAsync(_admin, "晨曦機械"), item, 10);
        await OkAsync(await _admin.PostAsJsonAsync(R.ConvertUrl(order, OrderToShipment), new
        {
            values = new Dictionary<string, object> { [(await rig.F("shipment"))["出庫倉"]] = warehouse },
            lines = new[] { new { sourceLineId = line, quantity = 10 } }
        }), HttpStatusCode.Created);
        var qtyKey = (await FieldsByLabel(_admin, R.OrderLine))["數量"];

        async Task<HttpResponseMessage> QtyAsync(decimal qty)
        {
            var record = await JsonOf(await _admin.GetAsync($"{Base}/records/{order}"));
            var row = record.GetProperty("details").GetProperty(R.OrderLine)[0];
            return await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
            {
                values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [R.OrderLine] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [qtyKey] = qty } }]
                }
            });
        }

        await OkAsync(await QtyAsync(9.6m));
        (await QtyAsync(9.5m)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    // ---- 匯入匯出（T-F27b） ----

    [Fact]
    public async Task BuiltInPackages_ImportExportRoundTrip()   // T-F27b 第 1、2 步
    {
        var sales = new R(_app);
        await sales.OpenAsync("sales");
        await InventoryRig.OpenAsync(_admin, inventory: false);

        JsonNode Module(JsonNode package, string code) => package["modules"]!.AsArray().Single(m => (string?)m!["code"] == code)!;
        JsonNode Field(JsonNode module, string code) =>
            module["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == code)!;
        async Task<JsonNode> ExportAsync(string id)
        {
            var exported = JsonNode.Parse(await _admin.GetStringAsync($"{Apps}/{id}/export"))!;
            return exported["package"] ?? exported;
        }

        var s = await ExportAsync("sales");
        var orderLine = Module(s, "order-line");
        ((string?)Field(orderLine, "qty")["config"]!["toleranceField"]).Should().Be("overDeliveryPercent");
        Field(orderLine, "overDeliveryPercent")["config"]!["defaultChain"]!.AsArray().Select(l => (string?)l!["ref"])
            .Should().Equal("$parent.customer", "item");
        s["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "order")!["states"]!.AsArray()
            .Single(st => (string?)st!["option"] == "changing")!["amending"].Should().NotBeNull();

        var p = await ExportAsync("purchase");
        ((string?)Field(Module(p, "po-line"), "qty")["config"]!["toleranceField"]).Should().Be("overReceiptPercent");
        p["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "po")!["states"]!.AsArray()
            .Single(st => (string?)st!["option"] == "changing")!["amending"].Should().NotBeNull();
    }
}
