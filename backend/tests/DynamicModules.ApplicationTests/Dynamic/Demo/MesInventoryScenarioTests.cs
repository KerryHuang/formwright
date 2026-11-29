using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Data;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>MES 報價與生產、進銷存三個情境產生的資料（用共用的產生結果）。</summary>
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
    /// pb2：生產不再有自己的報價與訂單（MES 報價劇本刪除）。工令的「來源訂單」是參照銷售訂單的整合欄位：
    /// 10 張工令都指到銷售訂單，其中有客戶開發劇本由報價轉出的訂單（轉出後確認）。
    /// </summary>
    [Fact]
    public async Task WorkOrders_ReferToSalesOrders_SomeConvertedFromQuotes()
    {
        fx.Generated();

        var source = await fx.Key("prod-workorder", "來源訂單");
        var fromQuote = await fx.Key("sales-order", "來源報價單");
        var orders = (await fx.Records("sales-order")).ToDictionary(o => o.Id);
        var workOrders = await fx.Records("prod-workorder");

        workOrders.Should().HaveCount(10);
        workOrders.Select(w => Ref(w, source) ?? 0).Should().OnlyContain(id => orders.ContainsKey(id));
        workOrders.Count(w => Ref(orders[Ref(w, source)!.Value], fromQuote) is not null).Should().BeInRange(1, 4);
    }

    [Fact]
    public async Task WorkOrders_CoverEveryEnding_AndShipmentsNeverExceedWhatWasCompleted()
    {
        fx.Generated();

        var counts = await StatusCounts("prod-workorder");
        counts.Keys.Should().Contain(["草稿", "已發放", "生產中", "暫停", "完工", "已取消"]);

        var workOrders = await fx.Records("prod-workorder");
        var completed = await fx.Key("prod-workorder", "已完工量");
        var qty = await fx.Key("prod-workorder", "工令數量");
        var shipped = await fx.Key("prod-workorder", "已出貨量");
        var doneLabel = (await fx.Module("prod-workorder")).Blocks.SelectMany(b => b.Fields).Single(f => f.Label.Resolve("zh-TW") == "狀態")
            .Options.Single(o => o.Label.Resolve("zh-TW") == "完工").Value;
        var status = await fx.Key("prod-workorder", "狀態");
        var done = workOrders.Where(w => DemoGeneratedFixture.Text(w, status) == doneLabel).ToList();
        done.Should().NotBeEmpty();
        foreach (var w in done)
        {
            Num(w, completed).Should().BeGreaterThan(0);
            Num(w, shipped).Should().BeLessThanOrEqualTo(Num(w, completed), "出貨量不超過完工量");
        }
        done.Should().Contain(w => Num(w, shipped) == Num(w, qty), "至少一張全數出貨");
        done.Should().Contain(w => Num(w, shipped) > 0 && Num(w, shipped) < Num(w, completed), "至少一張只出一部分");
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

        var po = await StatusCounts("inv-po");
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
