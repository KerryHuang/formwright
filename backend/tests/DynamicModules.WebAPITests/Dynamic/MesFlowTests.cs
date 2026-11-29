using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>生產以 Demo 的群組與帳號開啟（planner01、floor01、sales01、manager01…）：工令、報工的權限與列印；訂單在銷售積木包（pb2），需要時另開。</summary>
public class MesFlowTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new(fileDatabase: true);
    private readonly HttpClient _admin;
    private JsonElement _opened;
    private long _customer;
    private readonly Dictionary<string, (Dictionary<string, string> Keys, Dictionary<string, string> Options)> _layouts = new();

    public MesFlowTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private async Task OpenMes()
    {
        Dictionary<string, long> ids;
        using (var scope = _app.Services.CreateScope())
            ids = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id);
        var map = new Dictionary<string, object>
        {
            ["sales"] = new { mode = "map", groupId = ids["sales"] }, ["salesManager"] = new { mode = "map", groupId = ids["sales-manager"] },
            ["floor"] = new { mode = "map", groupId = ids["floor"] }, ["maint"] = new { mode = "map", groupId = ids["maint"] },
            ["qa"] = new { mode = "map", groupId = ids["qa"] }, ["planner"] = new { mode = "map", groupId = ids["planner"] }
        };
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/production/open", new { groupMap = map });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        _opened = await JsonOf(res);
        _customer = await PartnerAsync(_admin, "宏達科技");
    }

    private string Key(string code) =>
        _opened.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == code).GetProperty("key").GetString()!;

    private async Task<(Dictionary<string, string> Keys, Dictionary<string, string> Options)> Layout(string code)
    {
        if (_layouts.TryGetValue(code, out var cached)) return cached;
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Key(code)}"));
        string Label(JsonElement e) => e.GetProperty("label").GetProperty("zh-TW").GetString()!;
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        var keys = fields.ToDictionary(Label, f => f.GetProperty("key").GetString()!);
        var options = fields.Where(f => f.TryGetProperty("options", out _))
            .SelectMany(f => f.GetProperty("options").EnumerateArray().Select(o => (Field: Label(f), Option: o)))
            .ToDictionary(x => $"{x.Field}/{Label(x.Option)}", x => x.Option.GetProperty("value").GetString()!);
        return _layouts[code] = (keys, options);
    }

    /// <summary>工令必填的品項（共用主檔品項，隨 MES 開啟）；同一個測試共用一筆。</summary>
    private long? _woItem;

    private async Task<long> WoItem() => _woItem ??= await ItemAsync(_admin, "傳動軸");

    private static long Id(JsonElement rec) => rec.GetProperty("id").GetInt64();

    private async Task<HttpResponseMessage> TryCreate(HttpClient c, string module, Dictionary<string, object?> values, object? details = null) =>
        await c.PostAsJsonAsync($"{Base}/modules/{Key(module)}/records", new { values, details });

    private async Task<JsonElement> Create(HttpClient c, string module, Dictionary<string, object?> values, object? details = null)
    {
        var res = await TryCreate(c, module, values, details);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> TryMove(HttpClient c, JsonElement rec, string module, string statusLabel, Dictionary<string, object?>? extra = null)
    {
        var (keys, options) = await Layout(module);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(rec)}"));
        var values = extra ?? new Dictionary<string, object?>();
        values[keys["狀態"]] = options[$"狀態/{statusLabel}"];
        return await c.PutAsJsonAsync($"{Base}/records/{Id(rec)}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<JsonElement> Move(HttpClient c, JsonElement rec, string module, string statusLabel, Dictionary<string, object?>? extra = null)
    {
        var res = await TryMove(c, rec, module, statusLabel, extra);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    /// <summary>
    /// 再開銷售（pb2：訂單只在銷售積木包）：照 Demo 對應，業務、主管對到 sales、sales-manager，銷售查詢對到生管組；
    /// 生產的整合 fromSales 因此 Active，工令有「來源訂單」。
    /// </summary>
    private async Task<JsonElement> OpenSales()
    {
        Dictionary<string, long> ids;
        using (var scope = _app.Services.CreateScope())
            ids = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<PermissionGroup>().ToDictionary(g => g.Key, g => g.Id);
        var map = new Dictionary<string, object>
        {
            ["sales"] = new { mode = "map", groupId = ids["sales"] }, ["manager"] = new { mode = "map", groupId = ids["sales-manager"] },
            ["viewer"] = new { mode = "map", groupId = ids["planner"] }
        };
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/sales/open", new { groupMap = map });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private const string SalesOrder = "sales-order";

    private async Task<Dictionary<string, string>> SalesOrderKeys() => await FieldsByLabel(_admin, SalesOrder);

    private async Task<HttpResponseMessage> TryMoveOrder(HttpClient c, long id, string statusLabel, Dictionary<string, object?>? extra = null)
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{SalesOrder}"));
        var status = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "狀態");
        var option = status.GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == statusLabel)
            .GetProperty("value").GetString();
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"));
        var values = extra ?? new Dictionary<string, object?>();
        values[status.GetProperty("key").GetString()!] = option;
        return await c.PutAsJsonAsync($"{Base}/records/{id}", new { values, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    private async Task<JsonElement> MoveOrder(HttpClient c, long id, string statusLabel)
    {
        var res = await TryMoveOrder(c, id, statusLabel);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    [Fact]
    public async Task WorkOrder_SourceOrder_DoesNotFillTheDueDate()
    {
        // pb2 D-08：來源訂單是整合欄位，不帶值；交期由生管自己填
        await OpenMes();
        await OpenSales();
        var manager = _app.AsUser("manager01"); var planner = _app.AsUser("planner01");
        var o = await SalesOrderKeys(); var (w, _) = await Layout("workorder");
        var order = await JsonOf(await manager.PostAsJsonAsync($"{Base}/modules/{SalesOrder}/records",
            new { values = new Dictionary<string, object?> { [o["客戶"]] = _customer, [o["交期"]] = "2026-12-20" } }));

        var wo = await Create(planner, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "傳動軸", [w["工令數量"]] = 5, [w["來源訂單"]] = Id(order) });
        wo.GetProperty("values").GetProperty(w["來源訂單"]).GetInt64().Should().Be(Id(order));
        (wo.GetProperty("values").TryGetProperty(w["交期"], out var due) ? due.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
        var custom = await Create(planner, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "定位銷", [w["工令數量"]] = 5, [w["來源訂單"]] = Id(order), [w["交期"]] = "2026-12-25" });
        custom.GetProperty("values").GetProperty(w["交期"]).GetString().Should().Be("2026-12-25");
    }

    [Fact]
    public async Task Permissions_PlannerRunsProduction_FloorOnlyReportsAndReverses_SalesCannotTouchWorkOrders()
    {
        await OpenMes();
        var planner = _app.AsUser("planner01"); var floor = _app.AsUser("floor01"); var sales = _app.AsUser("sales01");
        var (w, _) = await Layout("workorder"); var (r, _) = await Layout("report");

        (await TryCreate(floor, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "x", [w["工令數量"]] = 1 })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await TryCreate(sales, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "x", [w["工令數量"]] = 1 })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var draft = await Create(planner, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "傳動軸", [w["工令數量"]] = 50, [w["末道工序序號"]] = 2 });
        (await TryMove(floor, draft, "workorder", "已發放")).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        var released = await Move(planner, draft, "workorder", "已發放");

        var rep = await Create(floor, "report", new()
        {
            [r["工令"]] = Id(released), [r["工序序號"]] = 2, [r["工序"]] = await ProcessAsync(_admin, "精加工"), [r["良品數"]] = 20, [r["不良數"]] = 0
        });
        (await floor.PostAsJsonAsync($"{Base}/records/{Id(rep)}/reverse", new { })).IsSuccessStatusCode.Should().BeTrue("現場有新增權限，可以沖銷");
        (await _app.AsUser("planner01").GetAsync($"{Base}/records/{Id(released)}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Order_StatusMachine_PlannerCannotAdvance_CompletedOrdersAreLocked()
    {
        // pb2：訂單在銷售積木包；生管經銷售查詢只讀
        await OpenMes();
        await OpenSales();
        var manager = _app.AsUser("manager01"); var planner = _app.AsUser("planner01");
        var o = await SalesOrderKeys();
        var order = await JsonOf(await manager.PostAsJsonAsync($"{Base}/modules/{SalesOrder}/records",
            new { values = new Dictionary<string, object?> { [o["客戶"]] = _customer } }));
        (await TryMoveOrder(planner, Id(order), "已確認")).StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.BadRequest);
        await MoveOrder(manager, Id(order), "已確認");
        await MoveOrder(manager, Id(order), "已出貨");
        var closed = await MoveOrder(manager, Id(order), "已完成");
        var edit = await manager.PutAsJsonAsync($"{Base}/records/{Id(closed)}", new
        {
            values = new Dictionary<string, object?> { [o["交期"]] = "2027-01-01" }, rowVersion = closed.GetProperty("rowVersion").GetString()
        });
        edit.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
        var now = await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(closed)}"));
        var hasDue = now.GetProperty("values").TryGetProperty(o["交期"], out var due);
        (!hasDue || due.ValueKind == JsonValueKind.Null).Should().BeTrue("唯讀狀態：表頭欄位的變更不生效（審查第二輪 #7）");
    }

    [Fact]
    public async Task WorkOrderSheet_PrintsTheOperationsAndEscapesValues()
    {
        await OpenMes();
        var planner = _app.AsUser("planner01");
        var (w, _) = await Layout("workorder"); var (p, _) = await Layout("wo-op");
        var wo = await Create(planner, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "<script>alert(1)</script>傳動軸", [w["工令數量"]] = 5 },
            new Dictionary<string, object[]>
            {
                [Key("wo-op")] =
                [
                    new { values = new Dictionary<string, object?> { [p["工序"]] = await ProcessAsync(_admin, "表面處理"), [p["工作站"]] = "SUR-3", [p["預計工時"]] = 6.5 } },
                    new { values = new Dictionary<string, object?> { [p["工序"]] = await ProcessAsync(_admin, "組裝"), [p["工作站"]] = "ASM-1" } }
                ]
            });
        var res = await planner.GetAsync($"{Base}/records/{Id(wo)}/print/mes-wo-sheet?locale=zh-TW");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var html = await res.Content.ReadAsStringAsync();
        html.Should().Contain("表面處理").And.Contain("SUR-3").And.Contain("組裝").And.Contain("ASM-1").And.Contain("6.5");
        html.Should().NotContain("<script>alert(1)</script>").And.Contain("&lt;script&gt;");
        (await _app.AsUser("sales01").GetAsync($"{Base}/records/{Id(wo)}/print/mes-wo-sheet?locale=zh-TW")).StatusCode
            .Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound, HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task OverdueWorkOrderReport_ListsOnlyUnfinishedWorkOrdersPastTheirDueDate()
    {
        await OpenMes();
        var planner = _app.AsUser("planner01");
        var (w, _) = await Layout("workorder");
        async Task<JsonElement> Wo(string name, string due, bool release)
        {
            var draft = await Create(planner, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = name, [w["工令數量"]] = 5, [w["交期"]] = due, [w["末道工序序號"]] = 1 });
            return release ? await Move(planner, draft, "workorder", "已發放") : draft;
        }
        await Wo("逾期傳動軸", "2026-01-05", release: true);
        await Wo("未到期定位銷", "2099-01-05", release: true);
        await Wo("逾期但還是草稿", "2026-01-06", release: false);

        var list = await JsonOf(await planner.GetAsync($"{Base}/reports"));
        var report = list.EnumerateArray().Single(r => r.GetProperty("name").GetProperty("zh-TW").GetString() == "逾期未完工工令");
        var run = await planner.PostAsJsonAsync($"{Base}/reports/{report.GetProperty("id").GetInt64()}/run", new { range = (object?)null });
        run.StatusCode.Should().Be(HttpStatusCode.OK, await run.Content.ReadAsStringAsync());
        var body = await run.Content.ReadAsStringAsync();
        body.Should().Contain("逾期傳動軸").And.NotContain("未到期定位銷").And.NotContain("逾期但還是草稿");
    }

    [Fact]
    public async Task ShipmentSheet_Prints()
    {
        await OpenMes();
        var planner = _app.AsUser("planner01");
        var (w, _) = await Layout("workorder"); var (r, _) = await Layout("report"); var (s, _) = await Layout("shipment");
        var draft = await Create(planner, "workorder", new() { [w["品項"]] = await WoItem(), [w["品名"]] = "傳動軸", [w["工令數量"]] = 10, [w["末道工序序號"]] = 1 });
        var wo = await Move(planner, draft, "workorder", "已發放");
        await Create(planner, "report", new() { [r["工令"]] = Id(wo), [r["工序序號"]] = 1, [r["工序"]] = await ProcessAsync(_admin), [r["良品數"]] = 10 });
        await Move(planner, wo, "workorder", "完工");
        var ship = await Create(planner, "shipment", new() { [s["工令"]] = Id(wo), [s["客戶"]] = _customer, [s["出貨數量"]] = 10, [s["運送方式"]] = "貨運" });
        var html = await (await planner.GetAsync($"{Base}/records/{Id(ship)}/print/mes-ship-sheet?locale=zh-TW")).Content.ReadAsStringAsync();
        html.Should().Contain("出貨單").And.Contain("貨運").And.Contain("10");
    }

    [Fact]
    public async Task MesAlone_EquipmentIsItsOwnModule_RepairAndCarePickEquipmentRecords()
    {
        // s2d-0：設備歸 MES 自己的模組 mes-equipment，報修與保養的設備參照指向它
        await OpenMes();
        Key("equipment").Should().Be("mes-equipment");
        var maint = _app.AsUser("maint01"); var floor = _app.AsUser("floor01");
        var (m, _) = await Layout("equipment");
        var equip = await Create(maint, "equipment", new() { [m["設備編號"]] = "EQ-01", [m["名稱"]] = "測試車床", [m["保養週期（天）"]] = 30 });
        (await TryCreate(maint, "equipment", new() { [m["名稱"]] = "缺編號", [m["保養週期（天）"]] = 30 })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        foreach (var (module, user) in new[] { ("repair", floor), ("care", maint) })
        {
            var schema = await JsonOf(await user.GetAsync($"{Base}/modules/{Key(module)}/schema"));
            var reference = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "設備").GetProperty("reference");
            reference.GetProperty("kind").GetString().Should().Be("module");
            reference.GetProperty("key").GetString().Should().Be("mes-equipment");
            // 標題樣板 {no} {name}：用編號或名稱都找得到
            foreach (var keyword in new[] { "車床", "EQ-01" })
            {
                var light = await JsonOf(await user.GetAsync($"{Base}{reference.GetProperty("lightUrl").GetString()}?keyword={keyword}"));
                light.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("key").GetString()).Should().Equal(Id(equip).ToString());
                light.GetProperty("items")[0].GetProperty("title").GetString().Should().Be("EQ-01 測試車床");
            }
        }

        var (r, _) = await Layout("repair");
        var repair = await Create(floor, "repair", new() { [r["設備"]] = Id(equip), [r["申請人"]] = "floor01", [r["故障說明"]] = "油壓管漏油" });
        var info = (await JsonOf(await floor.GetAsync($"{Base}/records/{Id(repair)}"))).GetProperty("references").GetProperty(r["設備"]);
        info.GetProperty("title").GetString().Should().Be("EQ-01 測試車床");
        var (c, _) = await Layout("care");
        await Create(maint, "care", new() { [c["設備"]] = Id(equip), [c["保養日期"]] = "2026-11-01", [c["保養週期（天）"]] = 30 });

        // 被報修參照的設備不能刪（參照預設 restrict）
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{Id(equip)}"));
        (await _admin.SendAsync(new HttpRequestMessage(HttpMethod.Delete, $"{Base}/records/{Id(equip)}?rowVersion={Uri.EscapeDataString(current.GetProperty("rowVersion").GetString()!)}")))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task Open_WhenACustomerExtensionModuleAlreadyExists_StillWorks_BecauseMesNoLongerExtendsTheCoreCustomer()
    {
        // s2d-1f：MES 的客戶改用共用主檔往來對象，不再擴充任何既有實體，自建的客戶擴充不再擋下開啟
        var res = await _admin.PostAsJsonAsync($"{Base}/modules", new
        {
            key = "my-customer-ext", kind = "extension", hostEntityKey = "test.entity", name = new Dictionary<string, string> { ["zh-TW"] = "自建客戶擴充" }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());

        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/production/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        (await _admin.GetAsync($"{Base}/modules/mes-customer-info")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
