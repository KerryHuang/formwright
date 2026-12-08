using System.Net;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// txh：內建銷售套件的幣別與匯率（tax-currency 設計 §5、§6，T-CY1～T-CY8、T-CY11～T-CY13）。
/// 虛構情境：美元、泰幣報價與訂單，匯率表（即期買入）手動維護；本位幣新台幣。
/// </summary>
[Trait("Category", "Postgres")]
public class SalesCurrencyTests : TaxCurrencyKit
{
    private async Task<long> NewQuote(long customer, string? date = null, decimal price = 100, decimal qty = 1, string? tax = null, Dictionary<string, object?>? extra = null)
    {
        var values = new Dictionary<string, object?> { ["客戶"] = customer };
        if (date is not null) values["報價日期"] = date;
        if (tax is not null) values["稅別"] = await TaxId(tax);
        foreach (var (k, v) in extra ?? []) values[k] = v;
        return await Create(Quote, values, new() { [QuoteLine] = [new() { ["品名"] = "零件", ["單位"] = await UnitIdAsync(Admin), ["數量"] = qty, ["單價"] = price }] });
    }

    private async Task<long> UsdCustomer(string name = "海外客戶")
    {
        await OpenSalesAsync();
        return await Customer(name, salesCurrency: await CurrencyId("USD"));
    }

    private static List<(string Kind, JsonElement Params)> Hints(JsonElement record) =>
        record.TryGetProperty("hints", out var h) ? h.EnumerateArray().Select(x => (x.GetProperty("kind").GetString()!, x.GetProperty("params"))).ToList() : [];

    [Fact]
    public async Task BaseCurrencyDocument_HasRateOne_AndRateIsReadOnly()   // T-CY1
    {
        await OpenSalesAsync();
        var customer = await Customer("本地客戶");
        var q = await NewQuote(customer, price: 1000);
        (await Ref(q, Quote, "幣別")).Should().Be(await CurrencyId("TWD"));
        (await Ref(q, Quote, "本位幣")).Should().Be(await CurrencyId("TWD"));
        (await Num(q, Quote, "匯率")).Should().Be(1m);
        (await Num(q, Quote, "本位幣未稅")).Should().Be(1000m);

        var res = await TryUpdate(q, Quote, new() { ["匯率"] = 32m });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await Num(q, Quote, "匯率")).Should().Be(1m, "本位幣時唯讀");
    }

    [Fact]
    public async Task ForeignRate_IsLookedUpByDate_AndReappliedWhenTheDateChanges()   // T-CY2
    {
        var customer = await UsdCustomer();
        await AddRate("USD", "spot-buy", Day(-12), 31.50m);
        await AddRate("USD", "spot-buy", Day(-9), 31.80m);

        var q = await NewQuote(customer, Day(-6));
        (await Ref(q, Quote, "幣別")).Should().Be(await CurrencyId("USD"));
        (await Ref(q, Quote, "匯率種類")).Should().Be(await RateTypeId("spot-buy"));
        (await Num(q, Quote, "匯率")).Should().Be(31.80m, "查到不晚於單據日期的最新一筆");
        Hints(await Read(q)).Should().Contain(h => h.Kind == "asOf" && h.Params.GetProperty("date").GetString() == Day(-9));

        var moved = await Update(q, Quote, new() { ["報價日期"] = Day(-11) });
        (await Num(q, Quote, "匯率", moved)).Should().Be(31.50m);

        var manual = await Update(q, Quote, new() { ["報價日期"] = Day(-9), ["匯率"] = 32.00m });
        (await Num(q, Quote, "匯率", manual)).Should().Be(32.00m, "同一個請求手填優先");
    }

    [Fact]
    public async Task MissingRate_IsRejectedWithAnExplanation_ButManualRateSaves()   // T-CY3
    {
        await OpenSalesAsync();
        var customer = await Customer("泰國客戶", salesCurrency: await CurrencyId("THB"));
        var res = await TryCreate(Quote, new() { ["客戶"] = customer });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("找不到").And.Contain("泰幣").And.Contain("即期買入");

        var ok = await TryCreate(Quote, new() { ["客戶"] = customer, ["匯率"] = 0.9m });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ForeignCurrencyAmounts_RoundByTheCurrency_AndBaseAmountsHaveNoCentsDifference()   // T-CY4
    {
        var customer = await UsdCustomer();
        await AddRate("USD", "spot-buy", Day(-5), 31.8m);
        var q = await NewQuote(customer, Day(-1), price: 10.005m, qty: 3, tax: "應稅 5%（外加）");
        (await Num(q, Quote, "明細合計")).Should().Be(30.02m, "30.015 依美元金額 2 位四捨五入");
        (await Num(q, Quote, "未稅小計")).Should().Be(30.02m);
        (await Num(q, Quote, "稅額")).Should().Be(1.50m);
        (await Num(q, Quote, "含稅總計")).Should().Be(31.52m);
        (await Num(q, Quote, "本位幣未稅")).Should().Be(955m);
        (await Num(q, Quote, "本位幣含稅")).Should().Be(1002m);
        (await Num(q, Quote, "本位幣稅額")).Should().Be(47m, "相減，未稅加稅額一定等於含稅");
    }

    [Fact]
    public async Task RateUnit_ScalesSmallCurrencies()   // T-CY5
    {
        await OpenSalesAsync();
        var customer = await Customer("越南客戶", salesCurrency: await CurrencyId("VND"));
        await AddRate("VND", "spot-buy", Day(-5), 1.18m);
        var q = await NewQuote(customer, Day(-1), price: 2_500_000m, tax: "應稅 5%（內含）");
        (await Num(q, Quote, "匯率單位")).Should().Be(1000m);
        (await Num(q, Quote, "含稅總計")).Should().Be(2_500_000m);
        (await Num(q, Quote, "本位幣含稅")).Should().Be(2950m);
    }

    [Fact]
    public async Task LinePrice_FollowsTheCurrencyDecimals()   // T-CY6
    {
        await OpenSalesAsync();
        var local = await Customer("本地客戶");
        var res = await TryCreate(Quote, new() { ["客戶"] = local }, new() { [QuoteLine] = [new() { ["品名"] = "零件", ["單位"] = await UnitIdAsync(Admin), ["數量"] = 1m, ["單價"] = 12.345m }] });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("位");

        var usd = await Customer("海外客戶", salesCurrency: await CurrencyId("USD"));
        await AddRate("USD", "spot-buy", Day(-5), 31.8m);
        var ok = await TryCreate(Quote, new() { ["客戶"] = usd }, new() { [QuoteLine] = [new() { ["品名"] = "零件", ["單位"] = await UnitIdAsync(Admin), ["數量"] = 1m, ["單價"] = 12.3456m }] });
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await ok.Content.ReadAsStringAsync());

        var two = await TryCreate(Quote, new() { ["客戶"] = local }, new() { [QuoteLine] = [new() { ["品名"] = "零件", ["單位"] = await UnitIdAsync(Admin), ["數量"] = 3m, ["單價"] = 12.34m }] });
        two.StatusCode.Should().Be(HttpStatusCode.Created, await two.Content.ReadAsStringAsync());
        var id = (await JsonOf(two)).GetProperty("id").GetInt64();
        (await Num(id, Quote, "明細合計")).Should().Be(37m, "37.02 四捨五入到元");
    }

    [Fact]
    public async Task ItemPrice_IsConvertedToTheDocumentCurrency_AndNotRecalculatedWhenTheRateChanges()   // T-CY7
    {
        var customer = await UsdCustomer();
        await AddRate("USD", "spot-buy", Day(-5), 31.80m);
        var item = await ItemAsync(Admin, "報價品", price: 3180m);
        var q = await Create(Quote, new() { ["客戶"] = customer, ["報價日期"] = Day(-1) },
            new() { [QuoteLine] = [new() { ["品項"] = item, ["數量"] = 1m }] });
        var line = (await Read(q)).GetProperty("details").GetProperty(QuoteLine).EnumerateArray().Single();
        var price = (await K(QuoteLine, "單價"));
        line.GetProperty("values").GetProperty(price).GetDecimal().Should().Be(100m, "3180 ÷ 31.80");

        await Update(q, Quote, new() { ["匯率"] = 32.00m });
        var again = (await Read(q)).GetProperty("details").GetProperty(QuoteLine).EnumerateArray().Single();
        again.GetProperty("values").GetProperty(price).GetDecimal().Should().Be(100m, "之後改匯率不回頭換算");
    }

    [Fact]
    public async Task QuoteToOrder_KeepsTheCurrency_AndTheOrderLooksUpItsOwnRate_AndTheCurrencyIsLocked()   // T-CY8、T-CO4
    {
        var customer = await UsdCustomer();
        await AddRate("USD", "spot-buy", Day(-20), 31.50m);
        await AddRate("USD", "spot-buy", Day(-3), 32.10m);
        var q = await NewQuote(customer, Day(-10), price: 1000m);
        (await Num(q, Quote, "匯率")).Should().Be(31.50m);

        var order = await ConvertQuoteToOrder(q);
        (await Ref(order, Order, "幣別")).Should().Be(await CurrencyId("USD"));
        (await Num(order, Order, "匯率")).Should().Be(32.10m, "下游依自己的日期（今天）重帶，不沿用上游匯率");
        (await Ref(order, Order, "稅別")).Should().Be(await Ref(q, Quote, "稅別"));

        // 訂單草稿改幣別：與報價不同要被擋（表頭一致）
        var eur = await CurrencyId("EUR");
        var res = await TryUpdate(order, Order, new() { ["幣別"] = eur });
        res.StatusCode.Should().BeOneOf(HttpStatusCode.BadRequest, HttpStatusCode.Conflict);
    }
}
