using System.Net;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// txh：內建銷售套件的稅別（tax-currency 設計 §4、T-TX1～T-TX8）。虛構情境：報價單依客戶預設稅別或主檔預設旗標帶稅別，
/// 選定時固定稅率與含稅旗標；外加與內含的稅額算法；停用的稅別不能新選。
/// </summary>
[Trait("Category", "Postgres")]
public class SalesTaxTests : TaxCurrencyKit
{
    private async Task<long> NewQuote(long customer, decimal price = 100, decimal qty = 1, Dictionary<string, object?>? extra = null)
    {
        var values = new Dictionary<string, object?> { ["客戶"] = customer };
        foreach (var (k, v) in extra ?? []) values[k] = v;
        return await Create(Quote, values, new() { [QuoteLine] = [new() { ["品名"] = "零件", ["單位"] = await UnitIdAsync(Admin), ["數量"] = qty, ["單價"] = price }] });
    }

    private async Task<long> Open_AndCustomer(string name = "甲客戶", long? tax = null)
    {
        await OpenSalesAsync();
        return await Customer(name, tax);
    }

    [Fact]
    public async Task FactoryTaxCodes_AndTheSalesDefault_AreBroughtIn()   // T-TX1
    {
        var customer = await Open_AndCustomer();
        var taxes = await All(Tax);
        var name = await K(Tax, "名稱");
        taxes.Select(t => t.GetProperty("values").GetProperty(name).GetString()).Should()
            .BeEquivalentTo("應稅 5%（外加）", "應稅 5%（內含）", "零稅率", "免稅");

        var q = await NewQuote(customer);
        (await Ref(q, Quote, "稅別")).Should().Be(await TaxId("應稅 5%（外加）"));
        (await Num(q, Quote, "稅率")).Should().Be(5m);
        (await Value(q, Quote, "含稅價"))?.GetBoolean().Should().NotBe(true);
    }

    [Fact]
    public async Task CustomerDefault_WinsOverTheMasterDefault_AndFallsBackWhenEmpty()   // T-TX2
    {
        await OpenSalesAsync();
        var zero = await TaxId("零稅率");
        var a = await Customer("客戶 A", zero);
        var b = await Customer("客戶 B");

        var q = await NewQuote(a);
        (await Ref(q, Quote, "稅別")).Should().Be(zero);
        (await Num(q, Quote, "稅率")).Should().Be(0m);

        var changed = await Update(q, Quote, new() { ["客戶"] = b });
        (await Ref(q, Quote, "稅別", changed)).Should().Be(await TaxId("應稅 5%（外加）"), "改選沒有預設的客戶：重新求值為主檔預設");
        (await Num(q, Quote, "稅率", changed)).Should().Be(5m);
    }

    [Theory]   // T-TX3：外加與內含的金額
    [InlineData("應稅 5%（外加）", 10001, 10001, 500, 10501)]
    [InlineData("應稅 5%（內含）", 10500, 10000, 500, 10500)]
    [InlineData("應稅 5%（內含）", 21, 20, 1, 21)]
    public async Task Amounts_ExclusiveAndInclusive(string tax, decimal lineTotal, decimal subtotal, decimal taxAmount, decimal total)
    {
        var customer = await Open_AndCustomer();
        var q = await NewQuote(customer, price: lineTotal, extra: new() { ["稅別"] = await TaxId(tax) });
        (await Num(q, Quote, "明細合計")).Should().Be(lineTotal);
        (await Num(q, Quote, "未稅小計")).Should().Be(subtotal);
        (await Num(q, Quote, "稅額")).Should().Be(taxAmount);
        (await Num(q, Quote, "含稅總計")).Should().Be(total);
    }

    [Fact]
    public async Task TaxRate_IsFrozen_UntilTheTaxCodeIsChosenAgain()   // T-TX4、T-CO4（步驟 2～3）
    {
        var customer = await Open_AndCustomer();
        var five = await TaxId("應稅 5%（外加）");
        var q = await NewQuote(customer);

        var rate = (await Admin.GetAsync($"{Base}/modules/{Tax}/records/paged?currentPage=1&pagesSize=50")).EnsureSuccessStatusCode();
        await Update(five, Tax, new() { ["稅率"] = 6m });
        await Update(q, Quote, new() { ["備註"] = "改備註" });
        (await Num(q, Quote, "稅率")).Should().Be(5m, "主檔改稅率不影響既有單據");
        (await Num(q, Quote, "稅額")).Should().Be(5m);
    }

    [Fact]
    public async Task TaxRate_CannotBeTypedIn()   // T-TX8
    {
        var customer = await Open_AndCustomer();
        var q = await NewQuote(customer);
        var res = await TryUpdate(q, Quote, new() { ["稅率"] = 10m });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await Num(q, Quote, "稅率")).Should().Be(5m);
    }

    [Fact]
    public async Task DisabledTaxCode_CannotBeChosen_ButExistingQuotesKeepIt()   // T-TX5
    {
        var customer = await Open_AndCustomer();
        var old = await TaxId("免稅");
        var q = await NewQuote(customer, extra: new() { ["稅別"] = old });
        await Update(old, Tax, new() { ["啟用"] = false });

        (await TryCreate(Quote, new() { ["客戶"] = customer, ["稅別"] = old })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var keep = await TryUpdate(q, Quote, new() { ["備註"] = "停用後改備註" });
        keep.StatusCode.Should().Be(HttpStatusCode.OK, await keep.Content.ReadAsStringAsync());
        (await Ref(q, Quote, "稅別")).Should().Be(old);
        (await Num(q, Quote, "稅率")).Should().Be(0m);
    }
}
