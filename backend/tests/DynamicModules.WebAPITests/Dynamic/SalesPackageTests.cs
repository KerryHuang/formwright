using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb2 銷售積木包 sales（設計 2026-11-29-pb2-sales-package-design.md D-01～D-10、D-18）：內建目錄、模組代號、群組名稱、
/// 只開一個積木包時的行為（鐵則 4），以及報價、訂單的欄位規則。整合（商機轉報價、工令參照訂單）在 <see cref="SalesIntegrationTests"/>。
/// </summary>
public class SalesPackageTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly R _rig;

    public SalesPackageTests() => _rig = new R(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;

    // ---- 目錄與代號（PB2-28、PB2-02、PB2-27）----

    [Fact]
    public async Task Catalog_ListsCrmSalesProduction_NotOldIds()
    {
        // PB2-28
        var ids = (await JsonOf(await Admin.GetAsync($"{R.Apps}/packages"))).EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();

        ids.Should().Contain(["crm", "sales", "production"]).And.NotContain(["crm-sales", "mes"]);
    }

    [Fact]
    public async Task OpenPreview_CrmSales_Returns404()
    {
        // PB2-28
        var res = await Admin.PostAsJsonAsync($"{R.Apps}/packages/crm-sales/preview", new { groupMap = new Dictionary<string, object>() });

        res.StatusCode.Should().Be(HttpStatusCode.NotFound, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task SalesModuleKeys()
    {
        // PB2-02 後端
        var sales = await _rig.OpenAsync("sales");

        sales.GetProperty("modules").EnumerateArray().Select(m => m.GetProperty("key").GetString()).Should()
            .BeEquivalentTo(["sales-quote", "sales-quote-line", "sales-order", "sales-order-line"]);
        var menu = (await JsonOf(await Admin.GetAsync($"{Base}/menu"))).EnumerateArray().Select(i => i.GetProperty("key").GetString()).ToList();
        menu.Should().Contain([R.Quote, R.Order]);
    }

    [Fact]
    public async Task CrmSalesProduction_MenuHasOneQuoteAndOneOrder()
    {
        // PB2-02：三個積木包全開，業務的選單只有一個報價單、一個訂單（名稱不重複，前端就不顯示所屬積木包的小字）
        foreach (var id in new[] { "crm", "sales", "production" }) await _rig.OpenAsync(id);

        var menu = (await R.OkAsync(await _app.AsUser("sales01").GetAsync($"{Base}/menu"), HttpStatusCode.OK)).EnumerateArray().ToList();

        foreach (var (name, key) in new[] { ("報價單", R.Quote), ("訂單", R.Order) })
        {
            var item = menu.Where(i => i.GetProperty("name").GetProperty("zh-TW").GetString() == name).Should().ContainSingle(name).Subject;
            item.GetProperty("key").GetString().Should().Be(key);
        }
    }

    [Fact]
    public async Task OpenAllThree_CreateGroups_NoNameClash()
    {
        // PB2-27：測試種子群組（品保等）先改名，模擬空資料庫，只看三個積木包彼此會不會撞名
        _rig.Db(db =>
        {
            foreach (var g in db.Set<PermissionGroup>().ToList()) g.NameI18n = new I18nText(new Dictionary<string, string> { ["zh-TW"] = "種子-" + g.Key });
            return 0;
        });
        var names = new List<string>();
        foreach (var id in new[] { "crm", "sales", "production" })
        {
            var preview = await R.OkAsync(await Admin.PostAsJsonAsync($"{R.Apps}/packages/{id}/preview", new { groupMap = new Dictionary<string, object>() }), HttpStatusCode.OK);
            var groups = preview.GetProperty("groups").EnumerateArray().ToList();
            names.AddRange(groups.Select(g => g.GetProperty("name").GetProperty("zh-TW").GetString()!));
            var create = new { groupMap = groups.ToDictionary(g => g.GetProperty("code").GetString()!, _ => (object)new { mode = "create" }) };
            var open = await Admin.PostAsJsonAsync($"{R.Apps}/packages/{id}/open", create);
            var body = R.Text(await open.Content.ReadAsStringAsync());
            open.StatusCode.Should().Be(HttpStatusCode.Created, body);
            body.Should().NotContain("已有同名的群組");
        }

        names.Should().Equal("客戶開發業務", "客戶開發主管", "銷售業務", "銷售主管", "銷售查詢",
            "生產查詢", "現場", "品保", "生管");
    }

    // ---- 只開一個積木包（PB2-06、PB2-13、鐵則 4）----

    [Fact]
    public async Task SalesOnly_OpensAndQuoteHasNoFromOpportunity()
    {
        // PB2-06、PB2-11 後端
        await _rig.OpenAsync("sales");

        (await _rig.FieldsAsync(R.Quote)).Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString()).Should().NotContain("來源商機");
        _rig.IntegrationStatusOf("sales", "fromCrm").Should().Be(IntegrationStatus.Waiting);

        var a100 = await _rig.A100Async();
        var (quote, line) = await _rig.ApprovedQuoteAsync(a100, 2);
        var order = await _rig.QuoteToOrderAsync(quote, line, 2);

        var o = await _rig.KeysAsync(R.Order);
        var ol = await _rig.KeysAsync(R.OrderLine);
        var fresh = await _rig.GetAsync(R.Id(order));
        fresh.GetProperty("values").GetProperty(o["狀態"]).GetString().Should().Be(await _rig.OptionAsync(R.Order, "狀態", "草稿"));
        var row = fresh.GetProperty("details").GetProperty(R.OrderLine).EnumerateArray().Should().ContainSingle().Subject.GetProperty("values");
        row.GetProperty(ol["品項"]).GetInt64().Should().Be(a100);
        row.GetProperty(ol["數量"]).GetDecimal().Should().Be(2m);
        row.GetProperty(ol["來源明細"]).GetInt64().Should().Be(line);

        var confirmed = await _rig.MoveAsync(R.Id(order), R.Order, "狀態", "已確認");
        confirmed.GetProperty("values").GetProperty(o["狀態"]).GetString().Should().Be(await _rig.OptionAsync(R.Order, "狀態", "已確認"));
    }

    [Fact]
    public async Task ProductionOnly_WorkorderHasNoOrder()
    {
        // PB2-13（pb4 品質異常搬到品質管理，只開品質管理的部分見 QualityPackageTests.QualityOnly_NoWorkOrderOrOrder）
        await _rig.OpenAsync("production");

        (await _rig.FieldsAsync(R.Workorder)).Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString()).Should().NotContain(["來源訂單", "訂單"]);
        _rig.IntegrationStatusOf("production", "fromSales").Should().Be(IntegrationStatus.Waiting);
        await R.OkAsync(await _rig.CreateWorkorderAsync(Admin));
    }

    [Fact]
    public async Task CrmOnly_Opens()
    {
        await _rig.OpenAsync("crm");
        var customer = await PartnerAsync(Admin, "晨曦機械");
        var opp = await _rig.OpportunityAsync("晨曦機械 產線擴充", customer, "提案報價");

        var conversions = await R.OkAsync(await Admin.GetAsync($"{Base}/records/{opp}/conversions"), HttpStatusCode.OK);

        conversions.GetArrayLength().Should().Be(0, "商機的轉換只由銷售的整合宣告");
        (await Admin.GetAsync($"{Base}/modules/{R.Quote}")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    // ---- 欄位規則（PB2-07～PB2-10）----

    private async Task<HttpResponseMessage> CreateOrderAsync(Dictionary<string, object> head, Dictionary<string, object>? line = null)
    {
        var o = await _rig.KeysAsync(R.Order);
        head.TryAdd(o["客戶"], await PartnerAsync(Admin, "晨曦機械"));
        return await Admin.PostAsJsonAsync($"{Base}/modules/{R.Order}/records", new
        {
            values = head,
            details = new Dictionary<string, object[]> { [R.OrderLine] = line is null ? [] : [new { values = line }] }
        });
    }

    [Fact]
    public async Task Order_DueDateBeforeOrderDate_Rejected()
    {
        // PB2-09
        await _rig.OpenAsync("sales");
        var o = await _rig.KeysAsync(R.Order);
        var today = DateTime.Today;

        var res = await CreateOrderAsync(new() { [o["訂單日期"]] = today.ToString("yyyy-MM-dd"), [o["交期"]] = today.AddDays(-1).ToString("yyyy-MM-dd") });

        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("交期不得早於訂單日期");
    }

    [Fact]
    public async Task Quote_ValidUntilBeforeQuoteDate_Rejected()
    {
        await _rig.OpenAsync("sales");
        var q = await _rig.KeysAsync(R.Quote);
        var today = DateTime.Today;

        var res = await Admin.PostAsJsonAsync($"{Base}/modules/{R.Quote}/records", new
        {
            values = new Dictionary<string, object>
            {
                [q["客戶"]] = await PartnerAsync(Admin, "晨曦機械"), [q["報價日期"]] = today.ToString("yyyy-MM-dd"), [q["有效期限"]] = today.AddDays(-1).ToString("yyyy-MM-dd")
            }
        });

        var body = R.Text(await res.Content.ReadAsStringAsync());
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("有效期限不得早於報價日期");
    }

    [Fact]
    public async Task Order_CancelWithoutReason_Rejected_ThenWithReason_Saved()
    {
        // PB2-10：以銷售主管（測試種子 manager01 在 sales-manager，對到銷售 manager）
        await _rig.OpenAsync("sales");
        var order = await _rig.ConfirmedOrderAsync();
        var o = await _rig.KeysAsync(R.Order);
        var manager = _app.AsUser("manager01");
        var cancelled = await _rig.OptionAsync(R.Order, "狀態", "已取消");

        var blocked = await _rig.PutAsync(manager, order, new() { [o["狀態"]] = cancelled });
        var text = R.Text(await blocked.Content.ReadAsStringAsync());
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain(o["取消原因"]).And.Contain("此欄位必填");
        (await _rig.GetAsync(order)).GetProperty("values").GetProperty(o["狀態"]).GetString().Should().Be(await _rig.OptionAsync(R.Order, "狀態", "已確認"));

        var saved = await R.OkAsync(await _rig.PutAsync(manager, order, new() { [o["狀態"]] = cancelled, [o["取消原因"]] = "客戶改單" }), HttpStatusCode.OK);
        saved.GetProperty("values").GetProperty(o["狀態"]).GetString().Should().Be(cancelled);
        saved.GetProperty("values").GetProperty(o["取消原因"]).GetString().Should().Be("客戶改單");
    }

    [Fact]
    public async Task OrderLine_NoItemNoName_Rejected_NameOnly_Saved()
    {
        // PB2-07
        await _rig.OpenAsync("sales");
        var ol = await _rig.KeysAsync(R.OrderLine);

        var blocked = await CreateOrderAsync(new(), new() { [ol["數量"]] = 1 });
        var text = R.Text(await blocked.Content.ReadAsStringAsync());
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        text.Should().Contain(ol["品名"]).And.Contain("此欄位必填");

        var saved = await R.OkAsync(await CreateOrderAsync(new(), new() { [ol["數量"]] = 1, [ol["品名"]] = "臨時加工", [ol["單位"]] = await UnitIdAsync(_rig.Admin) }));
        var row = (await _rig.GetAsync(R.Id(saved))).GetProperty("details").GetProperty(R.OrderLine)[0].GetProperty("values");
        row.GetProperty(ol["品名"]).GetString().Should().Be("臨時加工");
        (row.TryGetProperty(ol["品項"], out var item) ? item.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task OrderLine_ItemFillsNoNameUnitPrice()
    {
        // PB2-08
        await _rig.OpenAsync("sales");
        var ol = await _rig.KeysAsync(R.OrderLine);
        var a100 = await _rig.A100Async();

        var saved = await R.OkAsync(await CreateOrderAsync(new(), new() { [ol["品項"]] = a100, [ol["數量"]] = 2 }));

        var row = (await _rig.GetAsync(R.Id(saved))).GetProperty("details").GetProperty(R.OrderLine)[0].GetProperty("values");
        row.GetProperty(ol["品號"]).GetString().Should().Be("A-100");
        row.GetProperty(ol["品名"]).GetString().Should().Be("六角螺絲");
        row.GetProperty(ol["單位"]).GetInt64().Should().Be(await UnitIdAsync(_rig.Admin), "沒設銷售單位時帶庫存單位（出廠沒有「盒」，測試品項用「個」）");
        row.GetProperty(ol["單價"]).GetDecimal().Should().Be(120m);
        row.GetProperty(ol["金額"]).GetDecimal().Should().Be(240m);
    }

    // ---- 往來對象區塊（PB2-26 後端）----

    [Fact]
    public async Task PartnerBlocks_Order()
    {
        foreach (var id in new[] { "crm", "sales", "production" }) await _rig.OpenAsync(id);
        await InventoryRig.OpenAsync(Admin, assignMembers: false);

        var blocks = (await JsonOf(await Admin.GetAsync($"{Base}/modules/{BuiltInMasterTests.Partner}"))).GetProperty("blocks").EnumerateArray().ToList();

        // InventoryRig 預設先開採購：採購貢獻超收容許 %、銷售貢獻超交容許 %（s2f §8），貢獻區塊依應用程式 id 排序
        blocks.Select(b => b.GetProperty("label").GetProperty("zh-TW").GetString()).Should().Equal("基本資料", "客戶開發", "採購", "銷售");
        blocks[2].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString())
            .Should().Equal("超收容許 %", "預設進項稅別", "預設採購幣別");
        blocks[^1].GetProperty("fields").EnumerateArray().Select(f => f.GetProperty("label").GetProperty("zh-TW").GetString())
            .Should().Equal("信用等級", "超交容許 %", "預設銷項稅別", "預設銷售幣別");
    }
}
