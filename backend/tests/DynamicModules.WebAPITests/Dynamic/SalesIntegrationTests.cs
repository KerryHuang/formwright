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
/// 生產 from-sales 讓工令、品質異常參照銷售訂單（整合欄位，不帶值）。整合不代授權限；夥伴關閉時轉換消失、已存的參照保留。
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
        _rig.IntegrationStatusOf("fromCrm").Should().Be(IntegrationStatus.Active);
        var customer = await PartnerAsync(Admin, "晨曦機械");
        return (customer, await _rig.OpportunityAsync("晨曦機械 產線擴充", customer, stage));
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
        _rig.SetPrivilege(R.Opportunity, "sales", p => { p!.CanRead = false; p.CanAdd = false; });

        var res = await _app.AsUser("sales01").PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { });

        res.StatusCode.Should().Be(HttpStatusCode.NotFound, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task OpportunityToQuote_WithoutQuoteAdd_Forbidden()
    {
        // Review Focus 2
        var (_, opp) = await CrmAndSalesAsync();
        _rig.SetPrivilege(R.Quote, "sales", p => p!.CanAdd = false);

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

        _rig.IntegrationStatusOf("fromCrm").Should().Be(IntegrationStatus.Suspended);
        var q = await _rig.KeysAsync(R.Quote);
        (await _rig.GetAsync(quote)).GetProperty("values").GetProperty(q["來源商機"]).GetInt64().Should().Be(opp);
        var res = await Admin.PostAsJsonAsync(R.ConvertUrl(opp, R.OppToQuote), new { });
        res.StatusCode.Should().Be(HttpStatusCode.NotFound, await res.Content.ReadAsStringAsync());
    }

    // ---- 工令、品質異常參照訂單（S＋P）----

    private async Task SalesAndProductionAsync()
    {
        await _rig.OpenAsync("sales");
        await _rig.OpenAsync("production");
        _rig.IntegrationStatusOf("fromSales").Should().Be(IntegrationStatus.Active);
    }

    [Fact]
    public async Task SalesAndProduction_OrderHasWorkorderAndQualityTabs()
    {
        // PB2-12 後端
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();

        var wo = await R.OkAsync(await _rig.CreateWorkorderAsync(Admin, order));

        var w = await _rig.KeysAsync(R.Workorder);
        (await _rig.GetAsync(R.Id(wo))).GetProperty("values").GetProperty(w["來源訂單"]).GetInt64().Should().Be(order);
        (await _rig.RelatedTabsAsync(order)).Should().Contain([("工令", "來源訂單"), ("品質異常", "訂單")]);
    }

    [Fact]
    public async Task SalesClosed_WorkorderOrderKept()
    {
        // PB2-14
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();
        var wo = R.Id(await R.OkAsync(await _rig.CreateWorkorderAsync(Admin, order)));

        await _rig.CloseAsync("sales");

        _rig.IntegrationStatusOf("fromSales").Should().Be(IntegrationStatus.Suspended);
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

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        await R.OkAsync(await _rig.CreateWorkorderAsync(Admin), HttpStatusCode.Created);
    }

    [Fact]
    public async Task Workorder_OrderPick_RequiresSalesViewer()
    {
        // Review Focus 6：生管（測試種子 planner01）不在銷售查詢 → 選訂單 400；加進去 → 成功、讀訂單看不到價
        await SalesAndProductionAsync();
        var order = await _rig.ConfirmedOrderAsync();
        var planner = _app.AsUser("planner01");

        var blocked = await _rig.CreateWorkorderAsync(planner, order);
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest, await blocked.Content.ReadAsStringAsync());

        await _rig.AddMemberAsync("銷售查詢", "planner01");
        await R.OkAsync(await _rig.CreateWorkorderAsync(planner, order));
        var o = await _rig.KeysAsync(R.Order);
        var read = await R.OkAsync(await planner.GetAsync($"{Base}/records/{order}"), HttpStatusCode.OK);
        var total = read.GetProperty("values").TryGetProperty(o["含稅總計"], out var t) ? t : default;
        total.ValueKind.Should().BeOneOf([JsonValueKind.Undefined, JsonValueKind.Null], "銷售查詢不看價");
        read.GetProperty("values").GetProperty(o["訂單號"]).GetString().Should().StartWith("SO-");
    }
}
