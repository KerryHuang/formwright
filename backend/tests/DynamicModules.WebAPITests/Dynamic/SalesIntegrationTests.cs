using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using R = DynamicModules.WebAPITests.Dynamic.SalesRig;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// pb2 銷售積木包的整合（設計 D-06、D-07、TD-04、Review Focus 2、3、6）：銷售 from-crm 宣告商機轉報價（整合轉換、追溯欄位「來源商機」），
/// 生產 from-sales 讓工令參照銷售訂單（整合欄位，不帶值；pb4 起品質異常的訂單由品質管理的整合提供，見 QualityPackageTests）。整合不代授權限；夥伴關閉時轉換消失、已存的參照保留。
/// </summary>
public class SalesIntegrationTests : IDisposable
{
    private readonly TestApp _app = new();
    private readonly R _rig;

    public SalesIntegrationTests() => _rig = new R(_app);

    public void Dispose() => _app.Dispose();

    private HttpClient Admin => _rig.Admin;

    // ---- 商機轉報價（C＋S）----

    private async Task<(long Customer, long Opportunity)> CrmAndSalesAsync(string stage = "提案報價")
    {
        await _rig.OpenAsync("crm");
        await _rig.OpenAsync("sales");
        _rig.IntegrationStatusOf("sales", "fromCrm").Should().Be(IntegrationStatus.Active);
        var customer = await PartnerAsync(Admin, "晨曦機械");
        return (customer, await _rig.OpportunityAsync("晨曦機械 產線擴充", customer, stage));
    }

    private async Task<HttpResponseMessage> DeleteAsync(long id) =>
        await Admin.DeleteAsync($"{Base}/records/{id}?rowVersion={(await _rig.GetAsync(id)).GetProperty("rowVersion").GetString()}");

    /// <summary>
    /// hr1b 寫入範圍（HRM 設計 §8.3，主控裁決）：手動轉換以操作者自己的權限建單，照樣檢查寫入範圍。
    /// 商機的負責業務是 sales01，但客戶的負責人是 sales02：sales01 轉出的報價單不在自己的範圍內，回 400 指向客戶欄位、沒建單；
    /// 業務部主管 manager01（本部門含下級）轉得過。
    /// </summary>
    [Fact]
    public async Task ManualConversion_OutOfTheOperatorsScope_IsRejected_ManagerCanConvert()
    {
        await _rig.OpenAsync("crm");
        await _rig.OpenAsync("sales");
        var customer = await PartnerAsync(Admin, "遠見電子", owner: "sales02");
        var opp = await _rig.OpportunityAsync("遠見電子 擴線", customer, "提案報價");
        var customerKey = (await _rig.KeysAsync(R.Quote))["客戶"];
        var quotes = _rig.Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count());

        var res = await _app.AsUser("sales01").PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { });
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(customerKey).And.Contain("dynamic.scope.outOfScope");
        _rig.Db(db => db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Count()).Should().Be(quotes, "整筆回滾，沒有建出報價單");

        await R.OkAsync(await _app.AsUser("manager01").PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { }));
    }

    [Fact]
    public async Task DeleteUpstreamWithDownstream_ConflictListsDownstream_ThenAllowed()   // s2e T-S13
    {
        var (_, opp) = await CrmAndSalesAsync();
        var quote = await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { }));
        var blocked = await DeleteAsync(opp);
        var body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("還有下游單據").And.Contain(quote.GetProperty("title").GetString()!);
        (await DeleteAsync(R.Id(quote))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DeleteAsync(opp)).StatusCode.Should().Be(HttpStatusCode.OK);

        var (approved, line) = await _rig.ApprovedQuoteAsync(await _rig.A100Async(), 5);
        var order = await _rig.QuoteToOrderAsync(approved, line, 5);
        // 已轉出訂單的報價一定是已核准（唯讀狀態、沒有出口）：既有的唯讀刪除守衛先擋，追溯守衛走不到；訂單刪了也一樣不能刪（設計 T-S13 依實作改寫）
        blocked = await DeleteAsync(approved);
        body = await blocked.Content.ReadAsStringAsync();
        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("此狀態的單據不可刪除");
        (await DeleteAsync(R.Id(order))).StatusCode.Should().Be(HttpStatusCode.OK);
        (await DeleteAsync(approved)).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task OpportunityToQuote_FromProposal_CreatesDraftQuote()
    {
        // PB2-03 後端
        var (customer, opp) = await CrmAndSalesAsync();
        var sales = _app.AsUser("sales01");

        var quote = await R.OkAsync(await sales.PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { }));

        var q = await _rig.KeysAsync(R.Quote);
        var values = (await _rig.GetAsync(R.Id(quote))).GetProperty("values");
        values.GetProperty(q["狀態"]).GetString().Should().Be(await _rig.OptionAsync(R.Quote, "狀態", "草稿"));
        values.GetProperty(q["客戶"]).GetInt64().Should().Be(customer);
        values.GetProperty(q["負責業務"]).GetString().Should().Be("sales01");
        values.GetProperty(q["來源商機"]).GetInt64().Should().Be(opp);
        (await _rig.RelatedTabsAsync(opp)).Should().Contain(("報價單", "來源商機"));
    }

    [Fact]
    public async Task OpportunityToQuote_FromQualification_NotConvertible()
    {
        // PB2-04 後端
        var (_, opp) = await CrmAndSalesAsync(stage: "需求確認");

        var list = await R.OkAsync(await Admin.GetAsync($"{Base}/records/{opp}/conversions"), HttpStatusCode.OK);

        var conversion = list.EnumerateArray().Single(c => c.GetProperty("key").GetString() == R.OppToQuote);
        conversion.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("商機轉報價單");
        conversion.GetProperty("allowed").GetBoolean().Should().BeFalse();
        conversion.GetProperty("reason").GetString().Should().Be("來源單據目前的狀態不能轉換");
    }

    [Fact]
    public async Task OpportunityToQuote_WithoutOpportunityRead_NotFound()
    {
        // Review Focus 2：整合不代授權限
        var (_, opp) = await CrmAndSalesAsync();
        await _rig.RevokeAsync(R.Opportunity, "sales", "read", "add");

        var res = await _app.AsUser("sales01").PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { });

        res.StatusCode.Should().Be(HttpStatusCode.NotFound, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OpportunityToQuote_WithoutQuoteAdd_Forbidden()
    {
        // Review Focus 2
        var (_, opp) = await CrmAndSalesAsync();
        await _rig.RevokeAsync(R.Quote, "sales", "add");

        var res = await _app.AsUser("sales01").PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { });

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task CrmClosed_ConversionNotFound_FromOpportunityKept()
    {
        // PB2-05
        var (_, opp) = await CrmAndSalesAsync();
        var quote = R.Id(await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { })));

        await _rig.CloseAsync("crm");

        _rig.IntegrationStatusOf("sales", "fromCrm").Should().Be(IntegrationStatus.Suspended);
        var q = await _rig.KeysAsync(R.Quote);
        (await _rig.GetAsync(quote)).GetProperty("values").GetProperty(q["來源商機"]).GetInt64().Should().Be(opp);
        var res = await Admin.PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { });
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, await res.Content.ReadAsStringAsync());
    }

    // ---- 報價轉訂單：聯絡人已換公司（D-15、D-16）----

    private const string ContactModule = "master-contact";

    private async Task<long> ContactAsync(string name, long company)
    {
        var c = await _rig.KeysAsync(ContactModule);
        return R.Id(await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{ContactModule}/records",
            new { values = new Dictionary<string, object> { [c["姓名"]] = name, [c["目前公司"]] = company } })));
    }

    /// <summary>只開銷售：已核准報價（客戶晨曦機械、聯絡人王雅婷、A-100 數量 1），之後王雅婷改屬遠見電子。</summary>
    private async Task<(long Quote, long Line, long NewCompany)> QuoteWithMovedContactAsync()
    {
        await _rig.OpenAsync("sales");
        var chenxi = await PartnerAsync(Admin, "晨曦機械");
        var yuanjian = await PartnerAsync(Admin, "遠見電子");
        var contact = await ContactAsync("王雅婷", chenxi);
        var item = await _rig.A100Async();
        var q = await _rig.KeysAsync(R.Quote);
        var ql = await _rig.KeysAsync(R.QuoteLine);
        var quote = await R.OkAsync(await Admin.PostAsJsonAsync($"{Base}/modules/{R.Quote}/records", new
        {
            values = new Dictionary<string, object> { [q["客戶"]] = chenxi, [q["聯絡人"]] = contact },
            details = new Dictionary<string, object[]> { [R.QuoteLine] = [new { values = new Dictionary<string, object> { [ql["品項"]] = item, [ql["數量"]] = 1 } }] }
        }));
        await _rig.MoveAsync(R.Id(quote), R.Quote, "狀態", "待核准");
        await _rig.MoveAsync(R.Id(quote), R.Quote, "狀態", "已核准");
        var company = (await _rig.KeysAsync(ContactModule))["目前公司"];
        await R.OkAsync(await _rig.PutAsync(Admin, contact, new() { [company] = yuanjian }), HttpStatusCode.OK);
        return (R.Id(quote), quote.GetProperty("details").GetProperty(R.QuoteLine)[0].GetProperty("id").GetInt64(), yuanjian);
    }

    private async Task<int> OrderCountAsync() =>
        (await R.OkAsync(await Admin.GetAsync($"{Base}/modules/{R.Order}/records/light"), HttpStatusCode.OK)).GetProperty("total").GetInt32();

    [Fact]
    public async Task SalesQuoteToOrder_ContactMovedCompany_BlankWithNotice()
    {
        // PB2-18 後端、PB2-20
        var (quote, line, _) = await QuoteWithMovedContactAsync();

        var order = await R.OkAsync(await Admin.PostAsJsonAsync(R.ConvertUrl(quote, R.QuoteToOrder),
            new { lines = new[] { new { sourceLineId = line, quantity = 1 } } }));

        order.GetProperty("notices").EnumerateArray().Select(x => x.GetString()).Should().Equal("聯絡人王雅婷已不屬於晨曦機械，沒有帶到訂單");
        var contact = (await _rig.KeysAsync(R.Order))["聯絡人"];
        var stored = (await _rig.GetAsync(R.Id(order))).GetProperty("values");
        (stored.TryGetProperty(contact, out var v) && v.ValueKind != JsonValueKind.Null).Should().BeFalse("聯絡人留白");
    }

    [Fact]
    public async Task SalesQuoteToOrder_ExplicitMismatchedContact_Rejected()
    {
        // PB2-19
        var (quote, line, yuanjian) = await QuoteWithMovedContactAsync();
        var lee = await ContactAsync("李家豪", yuanjian);
        var contact = (await _rig.KeysAsync(R.Order))["聯絡人"];
        var before = await OrderCountAsync();

        var res = await Admin.PostAsJsonAsync(R.ConvertUrl(quote, R.QuoteToOrder), new
        {
            values = new Dictionary<string, object> { [contact] = lee },
            lines = new[] { new { sourceLineId = line, quantity = 1 } }
        });

        var body = await R.OkAsync(res, HttpStatusCode.BadRequest);
        body.GetProperty("errors").EnumerateObject().SelectMany(e => e.Value.EnumerateArray().Select(x => x.GetString()))
            .Should().Equal("聯絡人必須屬於本單的客戶");
        body.GetProperty("errors").EnumerateObject().Single().Name.Should().EndWith(contact);
        (await OrderCountAsync()).Should().Be(before);
    }

    // ---- 工令參照訂單（S＋P）----

    private async Task SalesAndProductionAsync()
    {
        await _rig.OpenAsync("sales");
        await _rig.OpenAsync("production");
        _rig.IntegrationStatusOf("production", "fromSales").Should().Be(IntegrationStatus.Active);
    }

    [Fact]
    public async Task SalesAndProduction_OrderHasWorkorderTab()
    {
        // PB2-12 後端
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();

        var wo = await R.OkAsync(await _rig.CreateWorkorderAsync(Admin, order));

        var w = await _rig.KeysAsync(R.Workorder);
        (await _rig.GetAsync(R.Id(wo))).GetProperty("values").GetProperty(w["來源訂單"]).GetInt64().Should().Be(order);
        var tabs = await _rig.RelatedTabsAsync(order);
        tabs.Should().Contain(("工令", "來源訂單"));
        tabs.Select(t => t.Module).Should().NotContain("品質異常", "品質異常在品質管理，沒開就沒有這個分頁");
    }

    [Fact]
    public async Task SalesClosed_WorkorderOrderKept()
    {
        // PB2-14
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();
        var wo = R.Id(await R.OkAsync(await _rig.CreateWorkorderAsync(Admin, order)));

        await _rig.CloseAsync("sales");

        _rig.IntegrationStatusOf("production", "fromSales").Should().Be(IntegrationStatus.Suspended);
        var w = await _rig.KeysAsync(R.Workorder);
        (await _rig.GetAsync(wo)).GetProperty("values").GetProperty(w["來源訂單"]).GetInt64().Should().Be(order);
    }

    [Fact]
    public async Task SalesSuspended_WorkorderOrderNewValue_Rejected()
    {
        // TD-04：銷售關閉後整合欄位留在表單，但選新訂單照「參照目標模組唯讀」規則被擋（現況固定）
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();
        await _rig.CloseAsync("sales");

        var res = await _rig.CreateWorkorderAsync(Admin, order);

        var body = await R.OkAsync(res, HttpStatusCode.BadRequest);
        body.GetProperty("errors").EnumerateObject().Single().Name.Should().EndWith((await _rig.KeysAsync(R.Workorder))["來源訂單明細"], "s2e-a：擋在來源訂單明細，銷售唯讀時不能挑新列");
        await R.OkAsync(await _rig.CreateWorkorderAsync(Admin), HttpStatusCode.Created);
    }

    [Fact]
    public async Task Workorder_OrderPick_RequiresSalesViewer()
    {
        // Review Focus 6：生管（測試種子 planner01）不在銷售查詢 → 選訂單 400；加進去 → 成功、讀得到訂單（pb3 D-12 起銷售查詢含看價）
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();
        var planner = _app.AsUser("planner01");

        var blocked = await R.OkAsync(await _rig.CreateWorkorderAsync(planner, order), HttpStatusCode.BadRequest);
        blocked.GetProperty("errors").EnumerateObject().Single().Name.Should().EndWith((await _rig.KeysAsync(R.Workorder))["來源訂單明細"], "擋在來源訂單明細欄位，不是別的必填");

        await _rig.AddMemberAsync("銷售查詢", "planner01");
        await R.OkAsync(await _rig.CreateWorkorderAsync(planner, order));
        var o = await _rig.KeysAsync(R.Order);
        var read = await R.OkAsync(await planner.GetAsync($"{Base}/records/{order}"), HttpStatusCode.OK);
        var total = read.GetProperty("values").TryGetProperty(o["含稅總計"], out var t) ? t : default;
        total.ValueKind.Should().Be(JsonValueKind.Number, "銷售查詢含看價，倉管轉出貨才複製得到單價（pb3 TD-04）");
        read.GetProperty("values").GetProperty(o["訂單號"]).GetString().Should().StartWith("SO-");
    }
}
