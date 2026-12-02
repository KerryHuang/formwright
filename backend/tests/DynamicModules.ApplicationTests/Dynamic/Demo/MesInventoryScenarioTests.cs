using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>生產、採購與庫存情境產生的資料（用共用的產生結果）。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class MesInventoryScenarioTests(DemoGeneratedFixture fx)
{
    private static decimal Num(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : 0m;

    private static long? Ref(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    private async Task<Dictionary<string, int>> StatusCounts(string module)
    {
        var status = await fx.Key(module, "狀態");
        var labels = (await fx.Module(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        return (await fx.Records(module)).GroupBy(r => labels[DemoGeneratedFixture.Text(r, status)!]).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// s2e-a：工令的「來源訂單明細」是參照銷售訂單明細的可手選追溯（生產 fromSales 整合欄位）。10 張工令中 8 張選了訂單明細列，
    /// 來源訂單與品項由所選列帶入，數量不超過該列訂購量；另 2 張是備庫工令（不選來源、自選品項）。
    /// 只有已確認的訂單明細能選，寫得進去就代表建立排在訂單確認之後、轉已出貨之前。
    /// </summary>
    [Fact]
    public async Task WorkOrders_PickSalesOrderLines_TwoForStock()
    {
        fx.Generated();

        var source = await fx.Key("prod-workorder", "來源訂單");
        var sourceLine = await fx.Key("prod-workorder", "來源訂單明細");
        var woItem = await fx.Key("prod-workorder", "品項");
        var woQty = await fx.Key("prod-workorder", "工令數量");
        var lineItem = await fx.Key("sales-order-line", "品項");
        var lineQty = await fx.Key("sales-order-line", "數量");
        var lines = new Dictionary<long, (long Order, DynamicRecordResponse Line)>();
        foreach (var o in await fx.Records("sales-order"))
            foreach (var l in ((DynamicRecordResponse)(await fx.Host.Send(new GetRecordRequest(o.Id))).Data!)
                     .Details!["sales-order-line"])
                lines[l.Id] = (o.Id, l);
        var workOrders = await fx.Records("prod-workorder");

        workOrders.Should().HaveCount(10);
        var picked = workOrders.Where(w => Ref(w, sourceLine) is not null).ToList();
        picked.Should().HaveCount(8);
        foreach (var w in picked)
        {
            var (order, line) = lines[Ref(w, sourceLine)!.Value];
            Ref(w, source).Should().Be(order);
            Ref(w, woItem).Should().Be(Ref(line, lineItem)).And.NotBeNull();
            Num(w, woQty).Should().BeLessThanOrEqualTo(Num(line, lineQty));
        }
        workOrders.Except(picked).Should().OnlyContain(w => Ref(w, source) == null && Ref(w, woItem) != null);
    }

    [Fact]
    public async Task WorkOrders_CoverEveryEnding_DoneOnesHaveOutput_NoShipmentInProduction()
    {
        fx.Generated();

        var counts = await StatusCounts("prod-workorder");
        counts.Keys.Should().Contain(["草稿", "已發放", "生產中", "暫停", "完工", "已取消"]);

        var workOrders = await fx.Records("prod-workorder");
        var completed = await fx.Key("prod-workorder", "已完工量");
        var doneLabel = (await fx.Module("prod-workorder")).Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == "狀態")
            .Options.Single(o => o.Label.Resolve("zh-TW") == "完工").Value;
        var status = await fx.Key("prod-workorder", "狀態");
        var done = workOrders.Where(w => DemoGeneratedFixture.Text(w, status) == doneLabel).ToList();
        done.Should().NotBeEmpty();
        done.Should().OnlyContain(w => Num(w, completed) > 0);
        // pb3 D-08：出貨只歸庫存，工令沒有已出貨量與未取消出貨單
        (await fx.Module("prod-workorder")).Blocks.SelectMany(b => b.Fields).Select(f => f.Label.Resolve("zh-TW"))
            .Should().NotContain(["已出貨量", "未取消出貨單"]);
    }

    [Fact]
    public async Task Reports_OneWrongEntryIsReversed_AndOverdueWorkOrdersExist()
    {
        fx.Generated();

        var reverses = await fx.Key("prod-report", "沖銷對象");
        (await fx.Records("prod-report")).Count(r => Ref(r, reverses) is not null).Should().Be(1);

        var due = await fx.Key("prod-workorder", "交期");
        var status = await fx.Key("prod-workorder", "狀態");
        var open = (await fx.Module("prod-workorder")).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options
            .Where(o => o.Label.Resolve("zh-TW") is "已發放" or "生產中" or "暫停").Select(o => o.Value).ToHashSet();
        (await fx.Records("prod-workorder")).Count(w => open.Contains(DemoGeneratedFixture.Text(w, status)!)
                                                      && DemoDb.Date(DemoGeneratedFixture.Text(w, due)) < DemoTestHost.Today)
            .Should().BeGreaterThanOrEqualTo(1);
    }

    [Fact]
    public async Task Inventory_StockNeverNegative_ReceiptsPosted_CancelledShipmentRestoredStock()
    {
        fx.Generated();

        var po = await StatusCounts("pur-po");
        po.Keys.Should().Contain(["草稿", "已確認", "已結案"]);
        (await StatusCounts("inv-receipt")).Should().ContainKey("已過帳");
        var shipments = await StatusCounts("inv-shipment");
        shipments.Should().ContainKey("已出貨").And.ContainKey("已取消");

        var item = await fx.Key("inv-move", "品項");
        var warehouse = await fx.Key("inv-move", "倉庫");
        var qty = await fx.Key("inv-move", "數量（入正出負）");
        var balances = (await fx.Records("inv-move")).GroupBy(m => (Ref(m, item), Ref(m, warehouse)))
            .ToDictionary(g => g.Key, g => g.Sum(m => Num(m, qty)));
        balances.Should().NotBeEmpty().And.OnlyContain(b => b.Value >= 0, "沒有負庫存");
        balances.Values.Sum().Should().BeGreaterThan(0);
    }
}
