using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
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
        var (make, _, _) = await ItemsAsync();
        var (order, lines) = await DraftOrderAsync(qtys.Select(q => new Line(make, q)).ToArray());
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var w = await _sales.KeysAsync(R.Workorder);
        var all = Workorders();
        var wos = lines.Select(l => all.Single(x => RefId(x.Values.GetProperty(w["來源訂單明細"])) == l).Id).ToList();
        return (order, lines, wos);
    }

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
}
