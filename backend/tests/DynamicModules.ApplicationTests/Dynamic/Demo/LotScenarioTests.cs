using System.Text.Json;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>s2g5 批號與效期的示範資料（設計 §17）：氣泡水的五個批號、期初未分批、依效期建議的出貨、採退原批、過期批號報廢。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class LotScenarioTests(DemoGeneratedFixture fx)
{
    private static DateOnly Today => DemoTestHost.Today;

    private async Task<DynamicRecordResponse> Get(long id) => (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(id))).Data!;

    /// <summary>氣泡水的批號（完工批號在另一個測試看）。</summary>
    private async Task<Dictionary<string, DynamicRecordResponse>> Lots()
    {
        var (no, item) = (await fx.Key("inv-lot", "批號"), await fx.Key("inv-lot", "品項"));
        var water = await WaterId();
        return (await fx.Records("inv-lot")).Where(l => l.Values[item]!.Value.GetInt64() == water).ToDictionary(l => DemoGeneratedFixture.Text(l, no)!);
    }

    private async Task<long> WaterId()
    {
        var itemName = await fx.Key("master-item", "名稱");
        return (await fx.Records("master-item")).Single(i => DemoGeneratedFixture.Text(i, itemName) == "氣泡水 330ml").Id;
    }

    /// <summary>庫存異動超過一頁（200 筆），fx.Records 只給第一頁，這裡翻完所有頁。</summary>
    private async Task<List<DynamicRecordResponse>> AllMoves()
    {
        var all = new List<DynamicRecordResponse>();
        for (var page = 1; ; page++)
        {
            var res = await fx.As("admin", new GetPagedRecordsRequest("inv-move", page, 200, null, [], [], null));
            var items = ((PagedResponse<DynamicRecordResponse>)res.Data!).Items;
            all.AddRange(items);
            if (items.Count < 200) return all;
        }
    }

    /// <summary>每個批號的異動合計與逐筆（類型標籤、數量）。</summary>
    private async Task<List<(long? Lot, string Kind, decimal Qty)>> WaterMoves()
    {
        var (item, lot, qty, kind) = (await fx.Key("inv-move", "品項"), await fx.Key("inv-move", "批號"),
            await fx.Key("inv-move", "數量（庫存單位，入正出負）"), await fx.Key("inv-move", "類型"));
        var labels = (await fx.Module("inv-move")).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == kind).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        var water = await WaterId();
        return (await AllMoves()).Where(m => m.Values[item]!.Value.GetInt64() == water)
            .Select(m => ((long?)(m.Values.GetValueOrDefault(lot) is { ValueKind: JsonValueKind.Number } l ? l.GetInt64() : null),
                labels[DemoGeneratedFixture.Text(m, kind)!], m.Values[qty]!.Value.GetDecimal())).ToList();
    }

    [Fact]
    public async Task WaterLots_FiveLotsWithExpiry_OneNearOneExpired()
    {
        fx.Generated();
        var expiry = await fx.Key("inv-lot", "效期");
        var lots = await Lots();
        lots.Keys.Should().BeEquivalentTo("L2612A", "L2612B", "L2612C", "L2611N", "L2510Z");
        DateOnly Exp(string no) => DateOnly.Parse(DemoGeneratedFixture.Text(lots[no], expiry)![..10]);
        Exp("L2612A").Should().Be(Today.AddDays(120));
        Exp("L2612B").Should().Be(Today.AddDays(210));
        Exp("L2611N").Should().Be(Today.AddDays(12), "快到期（提醒天數 30）");
        Exp("L2510Z").Should().BeBefore(Today, "已過期");
    }

    [Fact]
    public async Task OpeningStock_BeforeLotControl_IsUnassigned_AndStillUsable()
    {
        fx.Generated();
        var moves = await WaterMoves();
        // 期初盤點入庫（主倉 480、台中倉 48）沒有批號＝期初未分批
        moves.Where(m => m.Lot is null && m.Qty > 0).Select(m => m.Qty).Should().BeEquivalentTo(new[] { 480m, 48m });
    }

    [Fact]
    public async Task Receipts_TwoLotsOnPallet_PreturnAndScrapZeroTheirLots()
    {
        fx.Generated();
        var lots = await Lots();
        var moves = await WaterMoves();
        decimal Balance(string no) => moves.Where(m => m.Lot == lots[no].Id).Sum(m => m.Qty);
        moves.Where(m => m.Lot == lots["L2612B"].Id).Sum(m => m.Qty).Should().Be(720, "棧板進貨的第二批");
        Balance("L2612C").Should().Be(0, "進貨 24 後品質不良全數退回供應商（採退原批）");
        moves.Where(m => m.Lot == lots["L2612C"].Id).Select(m => m.Qty).Should().BeEquivalentTo(new[] { 24m, -24m });
        Balance("L2510Z").Should().Be(0, "已過期的批號報廢 6 瓶");
        moves.Where(m => m.Lot == lots["L2510Z"].Id).Select(m => m.Qty).Should().BeEquivalentTo(new[] { 6m, -6m });
        Balance("L2611N").Should().BeGreaterThan(0).And.BeLessThan(48 + 1);
    }

    [Fact]
    public async Task ReserveDemoShipment_SuggestedEarliestExpiryFirst()
    {
        fx.Generated();
        var lots = await Lots();
        var moves = await WaterMoves();
        // 出貨 8 箱（192 瓶）依效期由早到晚建議：快到期的 L2611N 先出完 48，其餘 144 出 L2612A；銷退 1 箱（24）回第一批
        moves.Where(m => m.Qty < 0 && m.Kind == "銷貨").GroupBy(m => m.Lot).ToDictionary(g => g.Key!.Value, g => g.Sum(m => m.Qty))
            .Should().BeEquivalentTo(new Dictionary<long, decimal> { [lots["L2611N"].Id] = -48, [lots["L2612A"].Id] = -144 });
        moves.Where(m => m.Kind == "銷貨退回" && m.Lot is not null).Should().ContainSingle().Which.Should().Be((lots["L2611N"].Id, "銷貨退回", 24m));
    }

    [Fact]
    public async Task CompletionLots_NamedByWorkorderNo_ReceivedAsFinishedGoods()
    {
        fx.Generated();
        var (lotNo, lotItem) = (await fx.Key("inv-lot", "批號"), await fx.Key("inv-lot", "品項"));
        var water = await WaterId();
        var completion = (await fx.Records("inv-lot")).Where(l => l.Values[lotItem]!.Value.GetInt64() != water).ToList();
        completion.Should().NotBeEmpty("成品開批號控管後，完工入庫自動建批號");
        completion.Should().OnlyContain(l => DemoGeneratedFixture.Text(l, lotNo)!.StartsWith("WO-"), "完工入庫的批號預設沿用工令單號");
        var woNo = await fx.Key("prod-workorder", "工令號");
        var workorders = (await fx.Records("prod-workorder")).Select(w => DemoGeneratedFixture.Text(w, woNo)).ToHashSet();
        completion.Select(l => DemoGeneratedFixture.Text(l, lotNo)).Should().OnlyContain(n => workorders.Contains(n));
    }
}
