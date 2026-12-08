using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的稅別與幣別示範（TaxCurrencyScenario，tax-currency 設計 §15）：日圓採購單依本位幣只走一關、
/// 美元訂單的匯率取自訂單日期、內含稅報價的未稅＋稅額＝明細合計、停用稅別的草稿仍掛著舊稅別。
/// 單據一律以幣別、稅別等欄位認出來，不靠備註字串。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class TaxCurrencyScenarioTests(DemoGeneratedFixture fx)
{
    private const string Po = "pur-po", Quote = "sales-quote", Order = "sales-order";
    private const string Currency = "master-currency", Rate = "master-rate", Tax = "master-tax";
    private const decimal MediumFrom = 10000, LargeFrom = 100000;

    private static long? Id(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    private static decimal? Number(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : null;

    private async Task<long> CurrencyId(string code)
    {
        var key = await fx.Key(Currency, "代碼");
        return (await fx.Records(Currency)).Single(r => DemoGeneratedFixture.Text(r, key) == code).Id;
    }

    [Fact]
    public async Task JpyPurchaseOrder_ApprovedAfterOneStage_ByItsBaseCurrencySubtotal()
    {
        fx.Generated();
        var jpy = await CurrencyId("JPY");
        var (currency, subtotal, baseSubtotal, status) =
            (await fx.Key(Po, "幣別"), await fx.Key(Po, "未稅小計"), await fx.Key(Po, "本位幣未稅"), await fx.Key(Po, "狀態"));
        var po = (await fx.Records(Po)).Single(r => Id(r, currency) == jpy);

        DemoGeneratedFixture.Text(po, status).Should().Be(await fx.Opt(Po, "狀態", "已確認"));
        Number(po, subtotal).Should().BeGreaterThanOrEqualTo(LargeFrom, "原幣金額已過兩關門檻");
        Number(po, baseSubtotal).Should().BeInRange(MediumFrom, LargeFrom - 1, "本位幣只到一關門檻");

        var db = fx.Host.Db.Context;
        var instance = await db.Set<ApprovalInstance>().AsNoTracking().SingleAsync(i => i.RecordId == po.Id);
        instance.Status.Should().Be(ApprovalInstanceStatus.Approved);
        (await db.Set<ApprovalFlow>().AsNoTracking().SingleAsync(f => f.Id == instance.FlowId)).Key.Should().Be("inv-po-medium");
        var tasks = await db.Set<ApprovalTask>().AsNoTracking().Where(t => t.InstanceId == instance.Id).ToListAsync();
        tasks.Select(t => (t.AssigneeUserId, t.Status)).Should().Equal([("ops01", ApprovalTaskStatus.Approved)], "只走一關");
    }

    [Fact]
    public async Task UsdOrder_TakesTheRateOfItsOwnOrderDate()
    {
        fx.Generated();
        var usd = await CurrencyId("USD");
        var (currency, rateType, rate, date) =
            (await fx.Key(Order, "幣別"), await fx.Key(Order, "匯率種類"), await fx.Key(Order, "匯率"), await fx.Key(Order, "訂單日期"));
        var order = (await fx.Records(Order)).Single(r => Id(r, currency) == usd);
        var orderDate = DateOnly.Parse(DemoGeneratedFixture.Text(order, date)!);

        var (rCurrency, rType, rDate, rRate) =
            (await fx.Key(Rate, "幣別"), await fx.Key(Rate, "匯率種類"), await fx.Key(Rate, "日期"), await fx.Key(Rate, "匯率"));
        var expected = (await fx.Records(Rate))
            .Where(r => Id(r, rCurrency) == usd && Id(r, rType) == Id(order, rateType))
            .Select(r => (Date: DateOnly.Parse(DemoGeneratedFixture.Text(r, rDate)!), Rate: Number(r, rRate)))
            .Where(x => x.Date <= orderDate).MaxBy(x => x.Date);
        expected.Rate.Should().NotBeNull("訂單日期以前有美元匯率");
        Number(order, rate).Should().Be(expected.Rate, $"訂單日期 {orderDate} 以前最近一筆（{expected.Date}）的匯率");
    }

    [Fact]
    public async Task TaxInclusiveQuote_SubtotalPlusTaxEqualsLineTotal()
    {
        fx.Generated();
        var (inclusive, lineTotal, subtotal, tax) =
            (await fx.Key(Quote, "含稅價"), await fx.Key(Quote, "明細合計"), await fx.Key(Quote, "未稅小計"), await fx.Key(Quote, "稅額"));
        var quote = (await fx.Records(Quote)).Single(r => r.Values.GetValueOrDefault(inclusive) is { ValueKind: JsonValueKind.True });

        Number(quote, tax).Should().BeGreaterThan(0);
        Number(quote, subtotal).Should().BeLessThan(Number(quote, lineTotal)!.Value, "含稅價倒推未稅");
        (Number(quote, subtotal) + Number(quote, tax)).Should().Be(Number(quote, lineTotal));
    }

    [Fact]
    public async Task DeactivatedTax_DraftQuoteStillKeepsIt()
    {
        fx.Generated();
        var (name, active) = (await fx.Key(Tax, "名稱"), await fx.Key(Tax, "啟用"));
        var stale = (await fx.Records(Tax)).Single(r => DemoGeneratedFixture.Text(r, name) == "（舊）應稅 5%");
        stale.Values[active]!.Value.ValueKind.Should().Be(JsonValueKind.False);

        var (taxCode, status) = (await fx.Key(Quote, "稅別"), await fx.Key(Quote, "狀態"));
        var quote = (await fx.Records(Quote)).Single(r => Id(r, taxCode) == stale.Id);
        DemoGeneratedFixture.Text(quote, status).Should().Be(await fx.Opt(Quote, "狀態", "草稿"));
    }
}
