using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 生產 fromSales 的夥伴觸發事件「訂單確認建工令」（s2e 設計 §4.10、§4.13、§4.14；驗收 T-S20～T-S22）。
/// </summary>
public class OrderToWorkorderTests : OrderWorkorderKit
{
    [Fact]
    public async Task Confirm_CreatesDraftWorkordersForMakeLines_MissingSupplyBlocks()   // T-S20
    {
        await OpenAsync();
        var (make, buy, service) = await ItemsAsync();
        var (order, lines) = await DraftOrderAsync(new(make, 3), new(buy, 2), new(service, 1), new(null, 1, "手打品名"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);

        var w = await _sales.KeysAsync(R.Workorder);
        var wo = Workorders().Should().ContainSingle().Which.Values;
        wo.GetProperty(w["品項"]).ToString().Should().Contain(make.ToString());
        wo.GetProperty(w["工令數量"]).GetDecimal().Should().Be(3);
        wo.GetProperty(w["交期"]).GetString().Should().Be("2030-03-01");
        wo.GetProperty(w["來源訂單明細"]).ToString().Should().Contain(lines[0].ToString());
        wo.GetProperty(w["狀態"]).GetString().Should().Be(await _sales.OptionAsync(R.Workorder, "狀態", "草稿"));

        // 實物品項沒填供應方式 → 409，訂單仍是草稿
        var c = await ItemAsync(_admin, "未分類零件", no: "C-1");
        var (second, _) = await DraftOrderAsync(new Line(c, 1));
        var res = await ConfirmAsync(second);
        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("EventEachValueMissing").And.Contain("#1：品項的「供應方式」沒有設定");
        (await _sales.GetAsync(second)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Order))["狀態"]).GetString()
            .Should().Be(await _sales.OptionAsync(R.Order, "狀態", "草稿"));
        Workorders().Should().HaveCount(1);
    }

    [Fact]
    public async Task OrderWithWorkorder_Locked_ManualDeliveredStillAllowed_AutoShipped()   // T-S21
    {
        await OpenAsync();
        var (make, buy, service) = await ItemsAsync();
        var (order, lines) = await DraftOrderAsync(new(make, 3), new(buy, 2), new(service, 1), new(null, 1, "手打品名"));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);

        var remark = (await _sales.PutAsync(_admin, order, new() { [(await _sales.KeysAsync(R.Order))["備註"]] = "改" }));
        remark.StatusCode.Should().Be(HttpStatusCode.Conflict, await remark.Content.ReadAsStringAsync());

        var delivered = (await _sales.KeysAsync(R.OrderLine))["已出貨量"];
        var qty = new[] { 3m, 2m, 1m, 1m };
        for (var i = 0; i < lines.Count; i++)
        {
            var rec = await _sales.GetAsync(order);
            var row = rec.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single(r => R.Id(r) == lines[i]);
            var res = await _admin.PutAsJsonAsync($"{Base}/records/{order}", new
            {
                values = new Dictionary<string, object?>(), rowVersion = rec.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [R.OrderLine] = [new { id = lines[i], rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?> { [delivered] = qty[i] } }]
                }
            });
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        }
        (await _sales.GetAsync(order)).GetProperty("values").GetProperty((await _sales.KeysAsync(R.Order))["狀態"]).GetString()
            .Should().Be(await _sales.OptionAsync(R.Order, "狀態", "已出貨"));
    }

    [Fact]
    public async Task OrderWithWorkorder_CancelAfterWorkorderCancelled_ReasonPassesLock()   // §7.1 b2「取消前先取消工令」
    {
        await OpenAsync();
        var (make, _, _) = await ItemsAsync();
        var (order, _) = await DraftOrderAsync(new Line(make, 2));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var o = await _sales.KeysAsync(R.Order);
        async Task<HttpResponseMessage> CancelAsync(string? extraKey = null) => await _sales.PutAsync(_admin, order, new Dictionary<string, object?>
        {
            [o["狀態"]] = await _sales.OptionAsync(R.Order, "狀態", "已取消"), [o["取消原因"]] = "客戶撤單",
            [extraKey ?? o["取消原因"]] = extraKey is null ? "客戶撤單" : "順手改"
        });

        // 工令還沒取消 → 追溯守衛擋下
        (await CancelAsync()).StatusCode.Should().Be(HttpStatusCode.Conflict);
        var w = await _sales.KeysAsync(R.Workorder);
        var wo = Workorders().Single().Id;
        var woRec = await _sales.GetAsync(wo);
        (await _admin.PutAsJsonAsync($"{Base}/records/{wo}", new
        {
            values = new Dictionary<string, object?> { [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", "已取消") },
            rowVersion = woRec.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        // 已記帳：取消時順手改備註仍被事實鎖擋；只帶狀態與因取消才必填的取消原因 → 成功
        var extra = await CancelAsync(o["備註"]);
        extra.StatusCode.Should().Be(HttpStatusCode.Conflict);
        R.Text(await extra.Content.ReadAsStringAsync()).Should().Contain("只能變更狀態");
        var ok = await CancelAsync();
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        var after = (await _sales.GetAsync(order)).GetProperty("values");
        after.TryGetProperty(o["取消原因"], out var reason).Should().BeTrue(after.ToString());
        reason.GetString().Should().Be("客戶撤單");
    }

    [Fact]
    public async Task OrderWithWorkorder_Cancel_StoredReasonNotOverwritten()   // 代做 #8 主控裁決：只放行保存值為空的新必填欄位
    {
        await OpenAsync();
        var (make, _, _) = await ItemsAsync();
        var (order, _) = await DraftOrderAsync(new Line(make, 2));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        var o = await _sales.KeysAsync(R.Order);
        // 保存值裡已經有取消原因（例：先前填過又改回）；用 ASCII，直接寫 ValuesJson 不受序列化跳脫差異影響
        _sales.Db(db =>
        {
            var r = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(x => x.Id == order);
            r.ValuesJson = r.ValuesJson.TrimEnd('}') + $",\"{o["取消原因"]}\":\"old-reason\"}}";
            db.SaveChanges();
            return 0;
        });
        var w = await _sales.KeysAsync(R.Workorder);
        var wo = Workorders().Single().Id;
        var woRec = await _sales.GetAsync(wo);
        (await _admin.PutAsJsonAsync($"{Base}/records/{wo}", new
        {
            values = new Dictionary<string, object?> { [w["狀態"]] = await _sales.OptionAsync(R.Workorder, "狀態", "已取消") },
            rowVersion = woRec.GetProperty("rowVersion").GetString()
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var cancelled = await _sales.OptionAsync(R.Order, "狀態", "已取消");

        // 已有值 → 照擋（只能變更狀態）
        var overwrite = await _sales.PutAsync(_admin, order, new Dictionary<string, object?> { [o["狀態"]] = cancelled, [o["取消原因"]] = "新原因" });
        overwrite.StatusCode.Should().Be(HttpStatusCode.Conflict, await overwrite.Content.ReadAsStringAsync());
        R.Text(await overwrite.Content.ReadAsStringAsync()).Should().Contain("只能變更狀態");
        // 只帶狀態：保存的取消原因滿足必填 → 成功、值不變
        var ok = await _sales.PutAsync(_admin, order, new Dictionary<string, object?> { [o["狀態"]] = cancelled });
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
        (await _sales.GetAsync(order)).GetProperty("values").GetProperty(o["取消原因"]).GetString().Should().Be("old-reason");
    }

    [Fact]
    public async Task ProductionClosed_ConfirmSkips_CatchUpLater()   // T-S22
    {
        await OpenAsync();
        var (make, _, _) = await ItemsAsync();
        await _sales.CloseAsync("production");
        var (order, _) = await DraftOrderAsync(new Line(make, 2));
        (await ConfirmAsync(order)).StatusCode.Should().Be(HttpStatusCode.OK);
        Workorders().Should().BeEmpty();
        (await _admin.PostAsync($"{R.Apps}/production/reopen", null)).StatusCode.Should().Be(HttpStatusCode.OK);

        // 生管（沒有訂單的修改權，不能確認）：記錄回應沒有補連動、補連動被拒
        var plannerRead = await _app.AsUser("planner01").GetAsync($"{Base}/records/{order}");
        if (plannerRead.StatusCode == HttpStatusCode.OK)
            (await JsonOf(plannerRead)).TryGetProperty("catchUp", out var none).Should().BeFalse(none.ToString());
        (await _app.AsUser("planner01").PostAsJsonAsync($"{Base}/records/{order}/catch-up", new { @event = Event }))
            .StatusCode.Should().BeOneOf(HttpStatusCode.Forbidden, HttpStatusCode.NotFound);

        // 業務（有確認權）補連動
        (await _sales.GetAsync(order)).GetProperty("catchUp").EnumerateArray().Select(x => x.GetProperty("event").GetString()).Should().Equal(Event);
        (await _admin.PostAsJsonAsync($"{Base}/records/{order}/catch-up", new { @event = Event })).StatusCode.Should().Be(HttpStatusCode.OK);
        Workorders().Should().HaveCount(1);
        var history = await JsonOf(await _admin.GetAsync($"{Base}/records/{order}/history?pagesSize=100"));
        history.GetProperty("items").EnumerateArray().Should().ContainSingle(h => h.GetProperty("operation").GetString() == "note")
            .Which.GetProperty("newText").GetString().Should().Be("訂單確認建工令");
        var again = await _admin.PostAsJsonAsync($"{Base}/records/{order}/catch-up", new { @event = Event });
        again.StatusCode.Should().Be(HttpStatusCode.Conflict);
        R.Text(await again.Content.ReadAsStringAsync()).Should().Contain("已經連動過");
        Workorders().Should().HaveCount(1);
    }
}
