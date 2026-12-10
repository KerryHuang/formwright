using System.Text.Json;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>s2g1 單位換算的示範資料：品項的單位與換算、以箱／打下單、以棧板採購進貨、異動以瓶入帳並可回查來源。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class UnitScenarioTests(DemoGeneratedFixture fx)
{
    private const string Water = "氣泡水 330ml", Cleaner = "清潔劑 4L";

    private static long Ref(DynamicRecordResponse r, string key) => r.Values[key]!.Value.GetInt64();
    private static decimal Num(DynamicRecordResponse r, string key) => r.Values[key]!.Value.GetDecimal();

    private async Task<DynamicRecordResponse> Get(long id) => (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(id))).Data!;

    private async Task<DynamicRecordResponse> Item(string name)
    {
        var key = await fx.Key("master-item", "名稱");
        return await Get((await fx.Records("master-item")).Single(i => DemoGeneratedFixture.Text(i, key) == name).Id);
    }

    private async Task<Dictionary<long, string>> UnitNames()
    {
        var name = await fx.Key("master-unit", "名稱");
        return (await fx.Records("master-unit")).ToDictionary(u => u.Id, u => DemoGeneratedFixture.Text(u, name)!);
    }

    /// <summary>這個模組裡引用某品項的明細列。</summary>
    private async Task<List<DynamicRecordResponse>> LinesOf(string header, string lineModule, long item, Func<DynamicRecordResponse, bool>? where = null)
    {
        var itemKey = await fx.Key(lineModule, "品項");
        var lines = new List<DynamicRecordResponse>();
        foreach (var row in (await fx.Records(header)).Where(where ?? (_ => true)))
            lines.AddRange((await Get(row.Id)).Details![lineModule]
                .Where(l => l.Values.GetValueOrDefault(itemKey) is { ValueKind: JsonValueKind.Number } v && v.GetInt64() == item));
        return lines;
    }

    [Fact]
    public async Task SparklingWater_HasFourUnitsAndDefaults()
    {
        fx.Generated();
        var units = await UnitNames();
        var water = await Item(Water);
        units[Ref(water, await fx.Key("master-item", "庫存單位"))].Should().Be("瓶");
        units[Ref(water, await fx.Key("master-item", "預設銷售單位"))].Should().Be("箱");
        units[Ref(water, await fx.Key("master-item", "預設採購單位"))].Should().Be("棧板");
        Num(water, await fx.Key("master-item", "參考售價（每預設銷售單位）")).Should().Be(480);
        Num(water, await fx.Key("master-item", "進價（每預設採購單位）")).Should().Be(25920);
        var unit = await fx.Key("master-item-uom", "單位");
        var ratio = await fx.Key("master-item-uom", "換算率");
        water.Details!["master-item-uom"].Select(r => (units[Ref(r, unit)], Num(r, ratio)))
            .Should().BeEquivalentTo([("箱", 24m), ("打", 12m), ("棧板", 1440m)]);
        (await Item(Cleaner)).Details!["master-item-uom"].Select(r => (units[Ref(r, unit)], Num(r, ratio)))
            .Should().BeEquivalentTo([("箱", 4m)]);
    }

    [Fact]
    public async Task BoxOrder_StockQtyInBottles()
    {
        fx.Generated();
        var units = await UnitNames();
        var unit = await fx.Key("sales-order-line", "單位");
        var qty = await fx.Key("sales-order-line", "數量");
        var stock = await fx.Key("sales-order-line", "庫存單位數量");
        var price = await fx.Key("sales-order-line", "單價");
        // 預留示範（s2g4）的氣泡水訂單另由 ReservationScenarioTests 驗
        var remark = await fx.Key("sales-order", "備註");
        var lines = await LinesOf("sales-order", "sales-order-line", (await Item(Water)).Id,
            o => !(DemoGeneratedFixture.Text(o, remark) ?? "").StartsWith("預留示範"));
        lines.Select(l => (units[Ref(l, unit)], Num(l, qty), Num(l, stock), Num(l, price)))
            .Should().BeEquivalentTo([("箱", 5m, 120m, 480m), ("打", 3m, 36m, 240m)]);
    }

    [Fact]
    public async Task PalletPoToReceipt_Move1440BottlesDocUnitPallet()
    {
        fx.Generated();
        var units = await UnitNames();
        var water = (await Item(Water)).Id;
        var item = await fx.Key("inv-move", "品項");
        // 預留示範（s2g4）的氣泡水盤點、出貨、銷退異動另由 ReservationScenarioTests 驗；這裡只看以棧板為單據單位的那筆
        var docUnit = await fx.Key("inv-move", "單據單位");
        // 氣泡水開了批號控管（s2g5）：進貨單的批號分配各寫一筆異動（L2612A、L2612B 各 720 瓶，單據單位仍是棧板），合計 1440 瓶
        var moves = (await fx.Records("inv-move")).Where(m => Ref(m, item) == water
            && m.Values.GetValueOrDefault(docUnit) is { ValueKind: JsonValueKind.Number } u && units.GetValueOrDefault(u.GetInt64()) == "棧板").ToList();
        moves.Should().HaveCount(2);
        var stockQty = await fx.Key("inv-move", "數量（庫存單位，入正出負）");
        moves.Select(m => Num(m, stockQty)).Should().Equal(720, 720);
        // 同一張採購單另一個棧板停在草稿進貨單：走查「轉單明細的單位不能改」用
        var status = await fx.Key("inv-receipt", "狀態");
        var draft = await fx.Opt("inv-receipt", "狀態", "草稿");
        var itemKey = await fx.Key("inv-receipt-line", "品項");
        var drafts = new List<long>();
        foreach (var r in (await fx.Records("inv-receipt")).Where(r => DemoGeneratedFixture.Text(r, status) == draft))
            if ((await Get(r.Id)).Details!["inv-receipt-line"].Any(l => Ref(l, itemKey) == water)) drafts.Add(r.Id);
        drafts.Should().ContainSingle();
    }

    [Fact]
    public async Task Workorder_UnitIsStockUnit()
    {
        fx.Generated();
        var item = await fx.Key("prod-workorder", "品項");
        var unit = await fx.Key("prod-workorder", "單位");
        var stockUnit = await fx.Key("master-item", "庫存單位");
        var items = (await fx.Records("master-item")).ToDictionary(i => i.Id);
        var linked = (await fx.Records("prod-workorder"))
            .Where(w => w.Values.GetValueOrDefault(item) is { ValueKind: JsonValueKind.Number }).ToList();
        linked.Should().NotBeEmpty();
        linked.Should().OnlyContain(w => Ref(w, unit) == Ref(items[Ref(w, item)], stockUnit));
    }

    [Fact]
    public async Task Moves_HaveOriginAndNewKinds()
    {
        fx.Generated();
        var kind = await fx.Key("inv-move", "類型");
        var lotKey = await fx.Key("inv-move", "批號");
        var labels = (await fx.Module("inv-move")).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == kind).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        var byKind = (await fx.Records("inv-move")).GroupBy(m => labels[DemoGeneratedFixture.Text(m, kind)!]).ToDictionary(g => g.Key, g => g.First());
        byKind.Keys.Should().Contain(["進貨", "銷貨", "完工入庫", "盤點調整", "期初"]);
        // 批號分配寫的進貨異動來源是子表列，沒有項次；挑來源是進貨明細列的那一筆
        var receiptMoves = (await fx.Records("inv-move")).Where(m => labels[DemoGeneratedFixture.Text(m, kind)!] == "進貨").ToList();
        var origin = (await Get(receiptMoves.First(m => !m.Values.ContainsKey(lotKey) || m.Values[lotKey] is not { ValueKind: JsonValueKind.Number }).Id)).Origin;
        origin.Should().NotBeNull();
        origin!.Readable.Should().BeTrue();
        origin.ModuleKey.Should().Be("inv-receipt");
        origin.LineSeq.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task Moves_SourceHiddenFromKeeper_ForProductionReceipt()
    {
        fx.Generated();
        var kind = await fx.Key("inv-move", "類型");
        var finished = await fx.Opt("inv-move", "類型", "完工入庫");
        var move = (await fx.Records("inv-move")).First(m => DemoGeneratedFixture.Text(m, kind) == finished);
        var origin = ((DynamicRecordResponse)(await fx.As("keeper01", new GetRecordRequest(move.Id))).Data!).Origin;
        origin.Should().NotBeNull();
        origin!.Readable.Should().BeFalse("倉管讀不到報工單：走查「來源單據（無權限檢視）」用");
        (await Get(move.Id)).Origin!.Readable.Should().BeTrue();
    }
}
