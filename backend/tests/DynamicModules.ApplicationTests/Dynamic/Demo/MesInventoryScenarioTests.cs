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

    private async Task<Dictionary<string, string>> Labels(string module, string key) =>
        (await fx.Module(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == key).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));

    private async Task<Dictionary<string, int>> StatusCounts(string module)
    {
        var status = await fx.Key(module, "狀態");
        var labels = (await fx.Module(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        return (await fx.Records(module)).GroupBy(r => labels[DemoGeneratedFixture.Text(r, status)!]).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>
    /// s2e-b2（§7.1 b2）：訂單確認時「訂單確認建工令」替每個實物、自製的訂單明細建一張草稿工令；劇本接手其中 8 張補工序後發放、報工，
    /// 不自己挑列新建。不變式：每個訂單明細最多一張工令；有來源的工令恰好對應「已確認過（非草稿）訂單」的實物自製列；
    /// 取消的訂單，它的工令都已取消；劇本接手（已離開草稿、訂單未取消）的有 8 張；另 1～2 張備庫工令（不選來源、自選品項）。
    /// 來源訂單與品項由明細帶入，數量不超過該列訂購量。
    /// </summary>
    [Fact]
    public async Task WorkOrders_PickSalesOrderLines_TwoForStock()
    {
        fx.Generated();

        var source = await fx.Key("prod-workorder", "來源訂單");
        var sourceLine = await fx.Key("prod-workorder", "來源訂單明細");
        var woItem = await fx.Key("prod-workorder", "品項");
        var woQty = await fx.Key("prod-workorder", "工令數量");
        var woStatus = await fx.Key("prod-workorder", "狀態");
        var lineItem = await fx.Key("sales-order-line", "品項");
        var lineQty = await fx.Key("sales-order-line", "數量");
        var orderStatus = await fx.Key("sales-order", "狀態");
        var itemType = await fx.Key("master-item", "品項類型");
        var supplyType = await fx.Key("master-item", "供應方式");
        var woLabels = await Labels("prod-workorder", woStatus);
        var orderLabels = await Labels("sales-order", orderStatus);
        var typeLabels = await Labels("master-item", itemType);
        var supplyLabels = await Labels("master-item", supplyType);
        var items = (await fx.Records("master-item")).ToDictionary(r => r.Id);
        bool IsMade(DynamicRecordResponse line) => Ref(line, lineItem) is { } id && items.TryGetValue(id, out var it)
            && typeLabels.GetValueOrDefault(DemoGeneratedFixture.Text(it, itemType) ?? "") == "實物"
            && supplyLabels.GetValueOrDefault(DemoGeneratedFixture.Text(it, supplyType) ?? "") == "自製";

        var lines = new Dictionary<long, (long Order, DynamicRecordResponse Line)>();
        var orderState = new Dictionary<long, string>();
        var expectedLines = new HashSet<long>();
        foreach (var o in await fx.Records("sales-order"))
        {
            orderState[o.Id] = orderLabels[DemoGeneratedFixture.Text(o, orderStatus)!];
            var full = (DynamicRecordResponse)(await fx.Host.Send(new GetRecordRequest(o.Id))).Data!;
            foreach (var l in full.Details!["sales-order-line"])
            {
                lines[l.Id] = (o.Id, l);
                // 變更中才追加的列，要到再確認才建工令（s2f T-F17a）
                var addedInOpenAmendment = full.Amendment is { } a && l.CreatedTime >= a.OpenedTime;
                if (orderState[o.Id] != "草稿" && IsMade(l) && !addedInOpenAmendment) expectedLines.Add(l.Id);
            }
        }
        var workOrders = await fx.Records("prod-workorder");
        string State(DynamicRecordResponse w) => woLabels[DemoGeneratedFixture.Text(w, woStatus)!];

        var picked = workOrders.Where(w => Ref(w, sourceLine) is not null).ToList();
        picked.GroupBy(w => Ref(w, sourceLine)).Should().OnlyContain(g => g.Count() == 1, "同一訂單明細只會有一張工令（劇本接手、不另建）");
        picked.Select(w => Ref(w, sourceLine)!.Value).Should().BeEquivalentTo(expectedLines, "非草稿訂單的實物自製列各有一張工令");
        picked.Where(w => orderState[lines[Ref(w, sourceLine)!.Value].Order] == "已取消").Select(State)
            .Should().NotBeEmpty().And.OnlyContain(s => s == "已取消", "取消訂單前先取消它的工令");
        picked.Count(w => State(w) != "草稿" && orderState[lines[Ref(w, sourceLine)!.Value].Order] != "已取消")
            .Should().Be(9, "劇本接手 8 張自動建出的工令，加上訂單變更示範發放的 1 張（s2f 通知生管）");
        (workOrders.Count - picked.Count).Should().BeInRange(6, 7, "另留一兩張備庫工令，加上物料表示範的兩張草稿工令（s4p2，帶 V1、V2）、用料示範的一張（s4p3）與 MRP 示範的兩張（s4p5：展示架、改過而保留的桌面板建議工令）");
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
        var qty = await fx.Key("inv-move", "數量（庫存單位，入正出負）");
        var balances = (await fx.Records("inv-move")).GroupBy(m => (Ref(m, item), Ref(m, warehouse)))
            .ToDictionary(g => g.Key, g => g.Sum(m => Num(m, qty)));
        balances.Should().NotBeEmpty().And.OnlyContain(b => b.Value >= 0, "沒有負庫存");
        balances.Values.Sum().Should().BeGreaterThan(0);
    }
}
