using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using A = DynamicModules.WebAPITests.Dynamic.AppTestPackagesAmend;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 被下游追溯的明細列不能改推得或複製的參照欄位（s2f 設計 §5 第 3 條，驗收 T-F9a、T-F9b）：錯誤碼 TracedLineFieldLocked；
/// 下游取消後可改；數量、交期等非參照欄位照常可改；不分表頭狀態。
/// </summary>
public class TracedLineFieldLockTests : AmendTestKit
{
    private const string Suffix = "；要換品項請把這一列數量改成 0 或取消下游，再新增一列";

    private async Task<(long Doc, List<long> Lines, long OtherRef)> AmendingWithJobAsync()
    {
        await SetupAmendAsync();
        var r1 = await CreateAsync(A.Ref, new() { ["name"] = "甲料" });
        var r2 = await CreateAsync(A.Ref, new() { ["name"] = "乙料" });
        var doc = await DocAsync("SO-1", ("a", 10));
        (await EditAsync(doc.Id, null, new LineEdit(doc.Lines[0], new() { ["ref"] = r1 }))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await SetStatusAsync(A.Doc, doc.Id, "已確認")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await EnterAsync(doc.Id)).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows(A.Job).Should().ContainSingle();
        return (doc.Id, doc.Lines, r2);
    }

    [Fact]
    public async Task Amending_LineWithJob_ChangeRef_409()   // T-F9a 第 1 步
    {
        var (doc, lines, other) = await AmendingWithJobAsync();
        var res = await EditAsync(doc, null, new LineEdit(lines[0], new() { ["ref"] = other }));
        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        (await ErrorCodeAsync(res)).Should().Be("TracedLineFieldLocked");
        body.Should().Contain("#1 已經有下游「作業");
        body.Should().Contain($"，不能改「ref」{Suffix}");
    }

    [Fact]
    public async Task Amending_JobCancelled_ChangeRef_Ok()   // T-F9a 第 2 步
    {
        var (doc, lines, other) = await AmendingWithJobAsync();
        (await SetStatusAsync(A.Job, Rows(A.Job).Single().Id, "已取消")).StatusCode.Should().Be(HttpStatusCode.OK);
        var res = await EditAsync(doc, null, new LineEdit(lines[0], new() { ["ref"] = other }));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Amending_LineWithJob_ChangeQtyAndDue_Ok()   // T-F9a 第 3 步
    {
        var (doc, lines, _) = await AmendingWithJobAsync();
        var res = await EditAsync(doc, null, new LineEdit(lines[0], new() { ["qty"] = 12, ["due"] = "2030-03-01", ["name"] = "改名" }));
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task DownstreamNotReadable_CountedHidden()
    {
        var (doc, lines, other) = await AmendingWithJobAsync();
        // 所有群組收回 am-job 的讀取：sales01 讀不到下游，訊息只寫筆數
        Db(db =>
        {
            var code = db.Set<Module>().Single(m => m.Key == A.Job).ProgramCode;
            foreach (var row in db.Set<GroupProgramPrivilege>().Where(x => x.ProgramCode == code)) row.CanRead = false;
            return 0;
        });
        var sales = App.AsUser("sales01");
        var record = await RecordAsync(doc, sales);
        var lf = await FieldsByLabel(Admin, A.Line);
        var row = record.GetProperty("details").GetProperty(A.Line).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == lines[0]);
        var res = await sales.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object>(), rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [A.Line] = [new { id = lines[0], rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [lf["ref"]] = other } }]
            },
        });
        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("#1 已經有下游「另有 1 筆你無權檢視的下游單據」");
    }

    [Fact]
    public async Task BuiltIn_ConfirmedOrder_ShippedLine_ChangeItem_409()   // T-F9b（s2g4 D-57 起經變更中改）
    {
        var sales = new R(App);
        await sales.OpenAsync("sales");
        var rig = await InventoryRig.OpenAsync(Admin, purchase: false);
        var main = await rig.WarehouseAsync("WH-A", "主倉");
        var a100 = await ItemAsync(Admin, "六角螺絲", no: "A-100", price: 100, cost: 80, unit: "盒");
        var b200 = await ItemAsync(Admin, "平墊圈", no: "B-200", price: 10, cost: 5, unit: "盒");
        await rig.OpeningAsync(main, a100, 10);
        var customer = await PartnerAsync(Admin, "晨曦機械");
        var o = await sales.KeysAsync(R.Order);
        var ol = await sales.KeysAsync(R.OrderLine);
        var created = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = new Dictionary<string, object> { [o["客戶"]] = customer },
            details = new Dictionary<string, object[]>
            {
                [R.OrderLine] = [new { values = new Dictionary<string, object> { [ol["品項"]] = a100, [ol["數量"]] = 5, [ol["單價"]] = 120 } }]
            }
        }));
        var orderId = R.Id(created);
        await sales.MoveAsync(orderId, R.Order, "狀態", "已確認");
        var line = (await sales.GetAsync(orderId)).GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single();
        var h = await rig.F("shipment");
        (await Admin.PostAsJsonAsync(R.ConvertUrl(orderId, "inv-order-to-shipment"), new
        {
            values = new Dictionary<string, object> { [h["出庫倉"]] = main },
            lines = new[] { new { sourceLineId = R.Id(line), quantity = 2m } }
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        async Task<HttpResponseMessage> EditLine(Dictionary<string, object> values)
        {
            var order = await sales.GetAsync(orderId);
            var row = order.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Single();
            return await Admin.PutAsJsonAsync($"{Base}/records/{orderId}", new
            {
                values = new Dictionary<string, object>(), rowVersion = order.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]> { [R.OrderLine] = [new { id = R.Id(row), rowVersion = row.GetProperty("rowVersion").GetString(), values }] },
            });
        }
        // 有預留事實的已確認訂單，明細只能經變更中改（s2g4 D-57）；直接改被事實鎖擋，追溯列的鎖在變更中照樣成立
        var direct = await EditLine(new() { [ol["數量"]] = 6 });
        direct.StatusCode.Should().Be(HttpStatusCode.Conflict, "已確認且有預留的訂單不能直接改明細");
        R.Text(await direct.Content.ReadAsStringAsync()).Should().Contain("已記帳");
        var current = await sales.GetAsync(orderId);
        var enter = await Admin.PutAsJsonAsync($"{Base}/records/{orderId}", new
        {
            values = new Dictionary<string, object> { [o["狀態"]] = await sales.OptionAsync(R.Order, "狀態", "變更中") },
            rowVersion = current.GetProperty("rowVersion").GetString(), amendReason = "客戶改量",
        });
        enter.StatusCode.Should().Be(HttpStatusCode.OK, R.Text(await enter.Content.ReadAsStringAsync()));

        var blocked = await EditLine(new() { [ol["品項"]] = b200 });
        var body = R.Text(await blocked.Content.ReadAsStringAsync());
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        (await ErrorCodeAsync(blocked)).Should().Be("TracedLineFieldLocked");
        body.Should().Contain($"，不能改「品項」{Suffix}");

        var ok = await EditLine(new() { [ol["數量"]] = 6, [ol["交期"]] = "2030-02-01" });
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await ok.Content.ReadAsStringAsync());
    }
}
