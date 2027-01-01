using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 內建銷售訂單「變更中」與生產「訂單確認建工令」的變更調和（s2f 設計 §6.2、§9.2）。
/// </summary>
public class OrderAmendTests : OrderWorkorderKit
{
    private async Task<string> StatusValueAsync(string label) => await _sales.OptionAsync(R.Order, "狀態", label);

    /// <summary>把訂單轉成變更中（帶變更原因）；回傳回應。</summary>
    protected async Task<HttpResponseMessage> EnterChangingAsync(long order, string reason = "客戶要求", HttpClient? c = null)
    {
        var current = await _sales.GetAsync(order);
        return await (c ?? _admin).PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.Order))["狀態"]] = await StatusValueAsync("變更中") },
            rowVersion = current.GetProperty("rowVersion").GetString(),
            amendReason = reason,
        });
    }

    /// <summary>變更中的訂單再確認；回傳回應。</summary>
    protected async Task<HttpResponseMessage> ReconfirmAsync(long order, HttpClient? c = null) => await ConfirmAsync(order, c);

    private async Task<string> OrderStateAsync(long order) =>
        (await _sales.GetAsync(order)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Order))["狀態"]).GetString()!;

    private static async Task<string> CodeAsync(HttpResponseMessage res) =>
        (await JsonOf(res)).TryGetProperty("code", out var c) ? c.GetString() ?? "" : "";

    [Fact]
    public async Task ChangingState_Exists_ReasonRequired()
    {
        await OpenAsync();
        var (order, _) = await DraftOrderAsync(new Line(null, 2, "驅動軸"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var sales = _app.AsUser("sales01");

        var blank = await EnterChangingAsync(order, "  ", sales);
        blank.StatusCode.Should().Be(HttpStatusCode.BadRequest, await blank.Content.ReadAsStringAsync());
        (await CodeAsync(blank)).Should().Be("AmendReasonRequired");

        var ok = await EnterChangingAsync(order, c: sales);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));
        var amendment = (await _sales.GetAsync(order)).GetProperty("amendment");
        amendment.GetProperty("reason").GetString().Should().Be("客戶要求");

        (await ReconfirmAsync(order, sales)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("已確認"));
    }

    [Fact]
    public async Task ShippedOrder_EnterChanging_Ok()
    {
        await OpenAsync();
        var (order, lines) = await DraftOrderAsync(new Line(null, 2, "驅動軸"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        // 手打列記滿已出貨量 → 自動轉已出貨
        var current = await _sales.GetAsync(order);
        var line = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single();
        (await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { id = lines[0], values = new Dictionary<string, object> { [(await _sales.KeysAsync(R.OrderLine))["已出貨量"]] = 2 },
                    rowVersion = line.GetProperty("rowVersion").GetString() }]
            },
            rowVersion = current.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("已出貨"));

        var res = await EnterChangingAsync(order, c: _app.AsUser("sales01"));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));
    }

    // ---- 調和（Task 9，設計 §6.3）----

    private const string NoticeKind = "integrationAmendNotice";

    /// <summary>改訂單明細（值以欄位標籤指定）；回傳回應。</summary>
    private async Task<HttpResponseMessage> EditLinesAsync(long order, params (long Line, Dictionary<string, object?> Values)[] edits)
    {
        var current = await _sales.GetAsync(order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        var rows = current.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().ToDictionary(R.Id);
        return await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = edits.Select(e => (object)new
                {
                    id = e.Line, rowVersion = rows[e.Line].GetProperty("rowVersion").GetString(),
                    values = e.Values.ToDictionary(kv => ol[kv.Key], kv => kv.Value),
                }).ToArray()
            },
        });
    }

    /// <summary>進變更、改明細、再確認，三步都要成功。</summary>
    private async Task AmendAsync(long order, params (long Line, Dictionary<string, object?> Values)[] edits)
    {
        var enter = await EnterChangingAsync(order);
        enter.StatusCode.Should().Be(HttpStatusCode.OK, await enter.Content.ReadAsStringAsync());
        var edit = await EditLinesAsync(order, edits);
        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());
        var reconfirm = await ReconfirmAsync(order);
        reconfirm.StatusCode.Should().Be(HttpStatusCode.OK, await reconfirm.Content.ReadAsStringAsync());
    }

    private static (long, Dictionary<string, object?>) Qty(long line, decimal qty) => (line, new() { ["數量"] = qty });

    /// <summary>已確認、每列一張草稿工令的訂單（自製品項）；回傳（訂單, 明細列, 各列的工令）。</summary>
    private async Task<(long Order, List<long> Lines, List<long> Workorders)> ConfirmedWithWorkordersAsync(params decimal[] qtys)
    {
        await OpenAsync();
        _items = await ItemsAsync();
        var (order, lines) = await DraftOrderAsync(qtys.Select(q => new Line(_items.Make, q)).ToArray());
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var w = await _sales.KeysAsync(R.Workorder);
        var all = Workorders();
        var wos = lines.Select(l => all.Single(x => RefId(x.Values.GetProperty(w["來源訂單明細"])) == l).Id).ToList();
        return (order, lines, wos);
    }

    private (long Make, long Buy, long Service) _items;

    private static long RefId(JsonElement v) => v.ValueKind == JsonValueKind.Number ? v.GetInt64() : long.Parse(v.GetString()!);

    /// <summary>工令發放（發放時必填完工工序序號）。</summary>
    private async Task ReleaseAsync(long wo)
    {
        var w = await _sales.KeysAsync(R.Workorder);
        var res = await _sales.PutAsync(_admin, wo, new()
        {
            [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", "已發放"), [w["完工工序序號"]] = 1,
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> WoAsync(long id) => (await _sales.GetAsync(id)).GetProperty("values");

    private async Task<string> WoStateAsync(long id)
    {
        var w = await _sales.KeysAsync(R.Workorder);
        var value = (await WoAsync(id)).GetProperty(w["狀態"]).GetString();
        foreach (var label in new[] { "草稿", "已發放", "生產中", "暫停", "完工", "已取消" })
            if (await _sales.OptionAsync(R.Workorder, "狀態", label) == value) return label;
        return value ?? "";
    }

    private string TitleOf(long id) => _sales.Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == id).Title ?? "");

    private List<(string User, List<string> Lines)> Notices() => _sales.Db(db => db.Set<Notification>().Where(n => n.Kind == NoticeKind)
        .OrderBy(n => n.Id).ToList()
        .Select(n => (n.UserId, JsonDocument.Parse(n.DataJson!).RootElement.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!).ToList()))
        .ToList());

    [Fact]
    public async Task DraftWorkorder_FollowsQtyAndDue_HistoryCauseAmend()   // T-F13
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await AmendAsync(order, (lines[0], new() { ["數量"] = 12, ["交期"] = "2030-04-15" }));

        var w = await _sales.KeysAsync(R.Workorder);
        var wo = await WoAsync(wos[0]);
        wo.GetProperty(w["工令數量"]).GetDecimal().Should().Be(12);
        wo.GetProperty(w["交期"]).GetString().Should().Be("2030-04-15");
        (await WoStateAsync(wos[0])).Should().Be("草稿");
        var amendmentId = _sales.Db(db => db.Set<RecordAmendment>().Single(a => a.RecordId == order).Id);
        var history = _sales.Db(db => db.Set<RecordHistory>().Where(h => h.RecordId == wos[0] && h.Cause == "amend").ToList());
        history.Should().HaveCount(2);
        history.Should().OnlyContain(h => h.AmendmentId == amendmentId && h.TriggerRecordId == order);
        Notices().Should().BeEmpty("自動調整不通知");
    }

    [Fact]
    public async Task ZeroQty_DraftCancelled_ReleasedNotified()   // T-F14
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10, 10);
        await ReleaseAsync(wos[1]);
        await AmendAsync(order, Qty(lines[0], 0), Qty(lines[1], 0));

        (await WoStateAsync(wos[0])).Should().Be("已取消");
        (await WoStateAsync(wos[1])).Should().Be("已發放");
        var w = await _sales.KeysAsync(R.Workorder);
        (await WoAsync(wos[1])).GetProperty(w["工令數量"]).GetDecimal().Should().Be(10);
        var notice = Notices().Should().ContainSingle().Subject;
        notice.User.Should().Be("planner01");
        notice.Lines.Should().Equal($"{TitleOf(wos[1])}（已發放）：工令數量 10 → 0");
        var title = _sales.Db(db => db.Set<Notification>().Single(n => n.Kind == NoticeKind).TitleSnapshot);
        title.Should().Be($"{TitleOf(order)} 第 1 次變更已確認，以下工令需要人工確認：");
        // 通知清單 API 輸出白名單的 lines，鈴鐺顯示內文（s2f §6.3）
        var list = await JsonOf(await _app.AsUser("planner01").GetAsync($"{Base}/notifications?take=20"));
        var item = list.GetProperty("items").EnumerateArray().Single(n => n.GetProperty("kind").GetString() == NoticeKind);
        item.GetProperty("lines").EnumerateArray().Select(x => x.GetString()).Should().Equal($"{TitleOf(wos[1])}（已發放）：工令數量 10 → 0");
    }

    [Fact]
    public async Task PlannerEdited_NotOverwritten_Notified()   // T-F15
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        var w = await _sales.KeysAsync(R.Workorder);
        (await _sales.PutAsync(_admin, wos[0], new() { [w["工令數量"]] = 6 })).StatusCode.Should().Be(HttpStatusCode.OK);
        await AmendAsync(order, Qty(lines[0], 12));

        (await WoAsync(wos[0])).GetProperty(w["工令數量"]).GetDecimal().Should().Be(6);
        Notices().Should().ContainSingle().Which.Lines.Should().Equal($"{TitleOf(wos[0])}（草稿）：工令數量 10 → 12");
    }

    [Fact]
    public async Task ReleasedAndRunning_OneNoticeTwoLines()   // T-F16a
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10, 8);
        await ReleaseAsync(wos[0]);
        await ReleaseAsync(wos[1]);
        await _sales.MoveAsync(wos[1], R.Workorder, "狀態", "生產中");
        await AmendAsync(order, Qty(lines[0], 12), Qty(lines[1], 9));

        var w = await _sales.KeysAsync(R.Workorder);
        (await WoAsync(wos[0])).GetProperty(w["工令數量"]).GetDecimal().Should().Be(10);
        (await WoAsync(wos[1])).GetProperty(w["工令數量"]).GetDecimal().Should().Be(8);
        Notices().Should().ContainSingle().Which.Lines.Should().Equal(
            $"{TitleOf(wos[0])}（已發放）：工令數量 10 → 12", $"{TitleOf(wos[1])}（生產中）：工令數量 8 → 9");
    }

    [Fact]
    public async Task ZeroThenBack_NotRecreated_ReopenNotice()   // T-F16b
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await AmendAsync(order, Qty(lines[0], 0));
        (await WoStateAsync(wos[0])).Should().Be("已取消");
        Notices().Should().BeEmpty();

        await AmendAsync(order, Qty(lines[0], 5));
        Workorders().Should().ContainSingle("冪等照舊，不自動重建");
        Notices().Should().ContainSingle().Which.Lines.Should().Equal($"#1 原工令 {TitleOf(wos[0])} 已取消，需重新開立");
    }

    [Fact]
    public async Task NotifyGroupEmpty_NoError_DiffMarked()   // T-F16c
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        await ReleaseAsync(wos[0]);
        _sales.Db(db =>
        {
            var groups = db.Set<ModuleEvent>().Single(e => e.Key == Event).Definition.Amend!.NotifyGroupIds!;
            db.Set<UserGroupMapping>().RemoveRange(db.Set<UserGroupMapping>().Where(m => groups.Contains(m.GroupId)));
            return 0;
        });
        await AmendAsync(order, Qty(lines[0], 12));

        Notices().Should().BeEmpty();
        var list = await JsonOf(await _admin.GetAsync($"{Base}/records/{order}/amendments"));
        var item = (list.ValueKind == JsonValueKind.Array ? list : list.GetProperty("items")).EnumerateArray().Single();
        item.GetProperty("diff").GetProperty("notifyGroupsEmpty").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task MoreThanTwentyTargets_TraceListMore()
    {
        var qtys = Enumerable.Repeat(1m, 21).ToArray();
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(qtys);
        foreach (var wo in wos) await ReleaseAsync(wo);
        await AmendAsync(order, lines.Select(l => Qty(l, 2)).ToArray());

        var notice = Notices().Should().ContainSingle().Subject;
        notice.Lines.Should().HaveCount(21);
        notice.Lines.Take(20).Should().OnlyContain(l => l.EndsWith("：工令數量 1 → 2"));
        notice.Lines[20].Should().Be("…共 21 筆");
    }

    // ---- 補建、整合暫停、夥伴版本不符、出貨並行（Task 10，設計 §6.2、§4.4、§4.5、§10.1）----

    /// <summary>變更中的訂單加一列（值以欄位標籤指定）；回傳回應。</summary>
    private async Task<HttpResponseMessage> AddLineAsync(long order, long item, decimal qty, string due = "2030-05-01")
    {
        var current = await _sales.GetAsync(order);
        var ol = await _sales.KeysAsync(R.OrderLine);
        return await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            values = new Dictionary<string, object>(),
            rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = item, [ol["數量"]] = qty, [ol["單價"]] = 100, [ol["交期"]] = due } }]
            },
        });
    }

    private async Task<decimal> WoQtyAsync(long wo) => (await WoAsync(wo)).GetProperty((await _sales.KeysAsync(R.Workorder))["工令數量"]).GetDecimal();

    [Fact]
    public async Task AddedMakeLine_CreatesOneDraft_ExistingNotRecreated()   // T-F17a
    {
        var (order, _, wos) = await ConfirmedWithWorkordersAsync(10);
        var make = _items.Make;
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var add = await AddLineAsync(order, make, 3, "2030-05-01");
        add.StatusCode.Should().Be(HttpStatusCode.OK, await add.Content.ReadAsStringAsync());
        (await ReconfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);

        var all = Workorders();
        all.Should().HaveCount(2);
        var w = await _sales.KeysAsync(R.Workorder);
        var added = all.Single(x => x.Id != wos[0]).Values;
        added.GetProperty(w["工令數量"]).GetDecimal().Should().Be(3);
        added.GetProperty(w["交期"]).GetString().Should().Be("2030-05-01");
        (await WoQtyAsync(wos[0])).Should().Be(10);
        Notices().Should().BeEmpty();
    }

    /// <summary>修正輪 1：外購列改成自製並 10 → 12，再確認只補建一張 12 的工令，補建的不混進既有目標的調和（不誤通知）。</summary>
    [Fact]
    public async Task BuyLineToMake_CatchUpOnly_NoNotice()
    {
        await OpenAsync();
        _items = await ItemsAsync();
        var (order, lines) = await DraftOrderAsync(new Line(_items.Make, 10), new Line(_items.Buy, 10));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        Workorders().Should().ContainSingle();
        await AmendAsync(order, (lines[1], new() { ["品項"] = _items.Make, ["數量"] = 12m }));
        var all = Workorders();
        all.Should().HaveCount(2);
        var w = await _sales.KeysAsync(R.Workorder);
        all.Select(x => x.Values.GetProperty(w["工令數量"]).GetDecimal()).Should().BeEquivalentTo([10m, 12m]);
        Notices().Should().BeEmpty();
    }

    /// <summary>修正輪 1：外購列改成自製並歸零，不補建（不先建再取消、不留事實）；之後再改回 5 照常補建。</summary>
    [Fact]
    public async Task BuyLineToMakeZero_NoCatchUp_LaterCreates()
    {
        await OpenAsync();
        _items = await ItemsAsync();
        var (order, lines) = await DraftOrderAsync(new Line(_items.Make, 10), new Line(_items.Buy, 10));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        await AmendAsync(order, (lines[1], new() { ["品項"] = _items.Make, ["數量"] = 0m }));
        Workorders().Should().ContainSingle();
        await AmendAsync(order, Qty(lines[1], 5));
        var w = await _sales.KeysAsync(R.Workorder);
        Workorders().Select(x => x.Values.GetProperty(w["工令數量"]).GetDecimal()).Should().BeEquivalentTo([10m, 5m]);
        Notices().Should().BeEmpty();
    }

    [Fact]
    public async Task AddedBuyLine_NoWorkorder()   // T-F17b
    {
        var (order, _, _) = await ConfirmedWithWorkordersAsync(10);
        var buy = _items.Buy;
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AddLineAsync(order, buy, 4)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ReconfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        Workorders().Should().ContainSingle();
    }

    [Fact]
    public async Task AddedGoodsLine_NoSupplyType_409()   // T-F17c
    {
        var (order, _, _) = await ConfirmedWithWorkordersAsync(10);
        var c = await ItemAsync(_admin, "未分類零件", no: "C-1");
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AddLineAsync(order, c, 1)).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await ReconfirmAsync(order);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await CodeAsync(res)).Should().Be("EventEachValueMissing");
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));
        Workorders().Should().ContainSingle();
    }

    [Fact]
    public async Task ProductionSuspended_ReconfirmNoAdjustNoCreate_CatchUpCreatesOnly()   // T-F19
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        var make = _items.Make;
        await _sales.CloseAsync("production");
        _sales.IntegrationStatusOf("production", "fromSales").Should().Be(IntegrationStatus.Suspended);

        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditLinesAsync(order, Qty(lines[0], 12))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AddLineAsync(order, make, 3)).StatusCode.Should().Be(HttpStatusCode.OK);
        var reconfirm = await ReconfirmAsync(order);
        reconfirm.StatusCode.Should().Be(HttpStatusCode.OK, await reconfirm.Content.ReadAsStringAsync());
        Workorders().Should().ContainSingle();
        (await WoQtyAsync(wos[0])).Should().Be(10);

        (await _admin.PostAsync($"{R.Apps}/production/reopen", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        var catchUp = await _admin.PostAsJsonAsync($"{Base}/records/{order}/catch-up", new { @event = Event });
        catchUp.StatusCode.Should().Be(HttpStatusCode.OK, await catchUp.Content.ReadAsStringAsync());
        Workorders().Should().HaveCount(2);
        (await WoQtyAsync(wos[0])).Should().Be(10, "補連動只補建，不調和既有工令");
    }

    [Fact]
    public async Task SalesWithoutChanging_ProductionBlocked()   // T-F20
    {
        var dir = Path.Combine(Path.GetTempPath(), $"dm-nochanging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
                File.Copy(file, Path.Combine(dir, Path.GetFileName(file)));
            var path = Path.Combine(dir, "sales.app.json");
            var p = JsonNode.Parse(File.ReadAllText(path))!;
            var order = p["workflows"]!.AsArray().Single(w => (string?)w!["module"] == "order")!;
            var transitions = order["transitions"]!.AsArray();
            foreach (var t in transitions.Where(t => (string?)t!["from"] == "changing" || (string?)t!["to"] == "changing").ToList()) transitions.Remove(t);
            var states = order["states"]!.AsArray();
            states.Remove(states.Single(x => (string?)x!["option"] == "changing"));
            var status = p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "order")!["blocks"]!.AsArray()
                .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "status")!["options"]!.AsArray();
            status.Remove(status.Single(o => (string?)o!["code"] == "changing"));
            // 接單摘要報表的列條件也列了 opt_changing；選項移除後，報表引用已不存在的選項本來就該被拒，所以一併從列條件拿掉（s3b4）
            foreach (var value in p["reports"]!.AsArray().SelectMany(r => r!["definition"]!["layout"]?["lines"]?.AsArray() ?? []).SelectMany(l => l!["filters"]?.AsArray() ?? [])
                         .Select(f => f!["value"]).OfType<JsonArray>())
                foreach (var v in value.Where(v => (string?)v == "opt_changing").ToList()) value.Remove(v);
            File.WriteAllText(path, p.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            // 生產的 MRP 也算變更中的訂單（s4p5），銷售沒有這個狀態時目錄本來就載不進來，一併拿掉
            var productionPath = Path.Combine(dir, "production.app.json");
            var production = JsonNode.Parse(File.ReadAllText(productionPath))!;
            var counted = production["plans"]![0]!["demand"]!.AsArray().Single(d => (string?)d!["code"] == "orders")!["headerStates"]!.AsArray();
            counted.Remove(counted.Single(x => (string?)x == "changing"));
            File.WriteAllText(productionPath, production.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
            var catalog = AppCatalog.Load(dir);

            using var app = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
            var rig = new R(app);
            await rig.OpenAsync("sales");
            await rig.OpenAsync("production");
            rig.IntegrationStatusOf("production", "fromSales").Should().Be(IntegrationStatus.Blocked);
            var reason = rig.Db(db =>
            {
                var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == "production").Id;
                return db.Set<AppIntegration>().AsNoTracking().Single(x => x.AppId == appId && x.Code == "fromSales").Reason;
            });
            reason.Should().Contain("changing");
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    // ---- 庫存（出貨並行、變更中不能轉出貨）----

    private sealed record Stock(InventoryRig Rig, long Main, long Item);

    /// <summary>開銷售、生產、庫存；外購品項 A-100 主倉期初 10。</summary>
    private async Task<Stock> OpenWithInventoryAsync()
    {
        await OpenAsync();
        var rig = await InventoryRig.OpenAsync(_admin, purchase: false);
        var main = await rig.WarehouseAsync("WH-A", "主倉");
        var a100 = await ItemAsync(_admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒", supply: "外購");
        await rig.OpeningAsync(main, a100, 10);
        return new Stock(rig, main, a100);
    }

    private async Task<HttpResponseMessage> ConvertAsync(Stock s, long order, long line, decimal qty) =>
        await _admin.PostAsJsonAsync(R.ConvertUrl(order, "inv-order-to-shipment"), new
        {
            values = new Dictionary<string, object> { [(await s.Rig.F("shipment"))["出庫倉"]] = s.Main },
            lines = new[] { new { sourceLineId = line, quantity = qty } }
        });

    private async Task<decimal> LineValueAsync(long order, long line, string label)
    {
        var key = (await _sales.KeysAsync(R.OrderLine))[label];
        var row = (await _sales.GetAsync(order)).GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single(r => R.Id(r) == line);
        return row.GetProperty("values").TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetDecimal() : 0;
    }

    [Fact]
    public async Task Amending_ShipmentPostedMeanwhile_DeliveredWrites_LowerBoundRises()   // Review Focus 2
    {
        var s = await OpenWithInventoryAsync();
        var (order, lines) = await DraftOrderAsync(new Line(s.Item, 5));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var shipment = await s.Rig.GetAsync(R.Id(await R.OkAsync(await ConvertAsync(s, order, lines[0], 2))));
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);

        await s.Rig.TransitionOk(_admin, shipment, "shipment", "已出貨");
        (await LineValueAsync(order, lines[0], "已出貨量")).Should().Be(2);
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));

        var below = await EditLinesAsync(order, Qty(lines[0], 1));
        below.StatusCode.Should().Be(HttpStatusCode.Conflict, await below.Content.ReadAsStringAsync());
        (await EditLinesAsync(order, Qty(lines[0], 2))).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Amending_CannotConvertToShipment()
    {
        var s = await OpenWithInventoryAsync();
        var (order, lines) = await DraftOrderAsync(new Line(s.Item, 5));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await ConvertAsync(s, order, lines[0], 2);
        res.IsSuccessStatusCode.Should().BeFalse(await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task BuiltIn_Amending_LineWithWorkorder_ChangeItem_409()   // T-F9a 內建版
    {
        var (order, lines, wos) = await ConfirmedWithWorkordersAsync(10);
        var buy = _items.Buy;
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);

        var blocked = await EditLinesAsync(order, (lines[0], new() { ["品項"] = buy }));
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await blocked.Content.ReadAsStringAsync());
        (await CodeAsync(blocked)).Should().Be("TracedLineFieldLocked");

        await _sales.MoveAsync(wos[0], R.Workorder, "狀態", "已取消");
        var ok = await EditLinesAsync(order, (lines[0], new() { ["品項"] = buy }));
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Amending_CancelWithWorkorder_Blocked_AmendmentStaysOpen()   // Review Focus 4 後半
    {
        var (order, _, _) = await ConfirmedWithWorkordersAsync(10);
        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var o = await _sales.KeysAsync(R.Order);
        var res = await _sales.PutAsync(_admin, order, new Dictionary<string, object?>
        {
            [o["狀態"]] = await StatusValueAsync("已取消"), [o["取消原因"]] = "客戶撤單",
        });
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("變更中"));
        _sales.Db(db => db.Set<RecordAmendment>().Single(a => a.RecordId == order).ClosedTime).Should().BeNull();
    }

    [Fact]
    public async Task ReconfirmToConfirmed_AutoTransitionToShipped()   // 設計 §4.5 第 4 條
    {
        await OpenAsync();
        var (order, lines) = await DraftOrderAsync(new Line(null, 2, "驅動軸"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EditLinesAsync(order, (lines[0], new() { ["已出貨量"] = 2 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("已出貨"));

        (await EnterChangingAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await ReconfirmAsync(order);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await OrderStateAsync(order)).Should().Be(await StatusValueAsync("已出貨"), "再確認後自動轉移照常評估");
    }
}
