using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// pb1 轉換核心的 Demo 示範資料（設計 D-18、D-19）：服務列不轉進貨、取消的進貨單與訂單釋放來源剩餘量、
/// 進貨草稿改量超過剩餘量被擋、進貨與訂單明細看得到「來源明細」。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class Pb1DemoSeedTests(DemoGeneratedFixture fx)
{
    private const string PoToReceipt = "inv-po-to-receipt", QuoteToOrder = "sales-quote-to-order";

    private sealed record Doc(DynamicRecordResponse Record, string Status, List<DynamicRecordResponse> Lines);

    /// <summary>某模組全部單據（含明細與參照顯示）。<paramref name="lineModule"/> 是明細模組鍵。</summary>
    private async Task<List<Doc>> Docs(string module, string lineModule)
    {
        var status = await fx.Key(module, "狀態");
        var labels = (await fx.Module(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options
            .ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        var docs = new List<Doc>();
        foreach (var row in await fx.Records(module))
        {
            var record = (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(row.Id))).Data!;
            docs.Add(new Doc(record, labels[DemoGeneratedFixture.Text(record, status)!],
                [.. record.Details![lineModule].OrderBy(l => l.Id)]));
        }
        return docs;
    }

    private async Task<List<ConversionLineStatus>> Lines(long sourceId, string conversion, string user = "admin") =>
        ((List<ConversionAvailability>)(await fx.As(user, new GetRecordConversionsRequest(sourceId))).Data!)
        .Single(c => c.Key == conversion).Lines!;

    private static long? Number(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    private static decimal Decimal(DynamicRecordResponse r, string key) => r.Values[key]!.Value.GetDecimal();

    [Fact]
    public async Task ConfirmedPoWithGoodsAndService_ListsOnlyGoodsLines()
    {
        fx.Generated();
        var item = await fx.Key("pur-po-line", "品項");
        var type = await fx.Key("master-item", "品項類型");
        var service = await fx.Opt("master-item", "品項類型", "服務");
        var services = (await fx.Records("master-item")).Where(i => DemoGeneratedFixture.Text(i, type) == service).Select(i => i.Id).ToHashSet();

        // 兩張：採購劇本一張、pb3 走查用（A-100 加安裝服務）一張
        var mixed = (await Docs("pur-po", "pur-po-line"))
            .Where(p => p.Status == "已確認" && p.Lines.Any(l => services.Contains(Number(l, item)!.Value))).ToList();
        mixed.Should().HaveCount(2);

        foreach (var po in mixed)
        {
            var goods = po.Lines.Where(l => !services.Contains(Number(l, item)!.Value)).ToList();
            goods.Should().NotBeEmpty();

            // PB1-09：清單只有實物列，剩餘量就是整列數量
            var listed = await Lines(po.Record.Id, PoToReceipt, "keeper01");
            listed.Select(l => l.LineId).Should().Equal(goods.Select(l => l.Id));
            listed.Should().OnlyContain(l => l.Remaining == l.Quantity && l.Converted == 0);
        }
    }

    [Fact]
    public async Task CancelledReceipt_DoesNotOccupyTheSourcePoLine()
    {
        fx.Generated();
        var fromPo = await fx.Key("inv-receipt", "來源採購單");
        var trace = await fx.Key("inv-receipt-line", "來源明細");
        var qty = await fx.Key("inv-receipt-line", "數量");
        var receipts = await Docs("inv-receipt", "inv-receipt-line");

        var cancelled = receipts.Where(r => r.Status == "已取消").Should().ContainSingle().Subject;
        var poId = Number(cancelled.Record, fromPo)!.Value;
        var siblings = receipts.Where(r => Number(r.Record, fromPo) == poId).ToList();
        siblings.Should().Contain(r => r.Status == "已過帳", "同一張採購單留一張已過帳的進貨單，走查時可再取消它");
        var po = (await Docs("pur-po", "pur-po-line")).Single(p => p.Record.Id == poId);
        po.Status.Should().Be("已確認", "要能按轉換看剩餘量");

        var listed = await Lines(poId, PoToReceipt);
        foreach (var line in cancelled.Lines)
        {
            var source = Number(line, trace)!.Value;
            var active = siblings.Where(r => r.Status != "已取消").SelectMany(r => r.Lines)
                .Where(l => Number(l, trace) == source).Sum(l => Decimal(l, qty));
            var status = listed.Single(l => l.LineId == source);
            status.Converted.Should().Be(active, "已取消那份不佔量（PB1-01）");
            status.Remaining.Should().Be(status.Quantity - active).And.BeGreaterThanOrEqualTo(Decimal(line, qty));
        }
    }

    [Fact]
    public async Task DraftReceipt_OverRemaining_IsBlocked()
    {
        fx.Generated();
        var fromPo = await fx.Key("inv-receipt", "來源採購單");
        var trace = await fx.Key("inv-receipt-line", "來源明細");
        var qty = await fx.Key("inv-receipt-line", "數量");
        var poQty = await fx.Key("pur-po-line", "數量");
        var poNo = await fx.Key("pur-po", "採購單號");

        // 單位換算示範的棧板進貨草稿（s2g1）另由 UnitScenarioTests 驗
        var item = await fx.Key("inv-receipt-line", "品項");
        var itemNo = await fx.Key("master-item", "品號");
        var water = (await fx.Records("master-item")).Single(i => DemoGeneratedFixture.Text(i, itemNo) == "BV-001").Id;
        var draft = (await Docs("inv-receipt", "inv-receipt-line"))
            .Where(r => r.Status == "草稿" && Number(r.Record, fromPo) is not null && r.Lines.All(l => Number(l, item) != water)).Should().ContainSingle().Subject;   // 庫存月結示範（s3b2）的手動草稿進貨單沒有來源採購單
        var line = draft.Lines.Should().ContainSingle().Subject;
        var po = (await Docs("pur-po", "pur-po-line")).Single(p => p.Record.Id == Number(draft.Record, fromPo));
        po.Status.Should().Be("已確認");
        var source = po.Lines.Single(l => l.Id == Number(line, trace));
        var (ordered, taken) = (Decimal(source, poQty), Decimal(line, qty));
        taken.Should().BeLessThan(ordered, "草稿只佔一部分，改大一點才看得出邊界");

        // PB1-03：進貨草稿改超過上限（Demo 的採購單轉進貨單允許超轉 5%，超容設計 D-10）。會寫入的嘗試用自己的一份複本，不污染其他測試共用的結果
        var limit = ordered * 1.05m;
        var tooMany = decimal.Floor(limit) + 1;
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var over = await host.Send(new UpdateRecordRequest(draft.Record.Id, [], draft.Record.RowVersion, new()
        {
            ["inv-receipt-line"] = [new DetailRowInput(line.Id, new() { [qty] = JsonSerializer.SerializeToElement(tooMany) }, line.RowVersion)]
        }));
        over.IsSuccess.Should().BeFalse();
        over.Message.Should().Be(
            $"超過來源明細的數量：{DemoGeneratedFixture.Text(po.Record, poNo)} 第 1 列共 {ordered:0}（允許超轉 5%，上限 {limit:0.##}），轉出合計會是 {tooMany:0}");
    }

    [Fact]
    public async Task ReceiptAndOrderLines_ShowTheSourceLine()
    {
        fx.Generated();
        // PB1-12、PB1-14：「來源單號 #列次 · 品名」
        foreach (var (source, sourceLine, sourceNo, target, targetLine, from) in new[]
                 {
                     ("pur-po", "pur-po-line", "採購單號", "inv-receipt", "inv-receipt-line", "來源採購單"),
                     ("sales-quote", "sales-quote-line", "報價單號", "sales-order", "sales-order-line", "來源報價單")
                 })
        {
            var no = await fx.Key(source, sourceNo);
            var name = await fx.Key(sourceLine, "品名");
            var fromKey = await fx.Key(target, from);
            var trace = await fx.Key(targetLine, "來源明細");
            var sources = (await Docs(source, sourceLine)).ToDictionary(d => d.Record.Id);
            // 銷售訂單另有訂單劇本直接建的（沒有來源報價單），只看轉出的
            var targets = (await Docs(target, targetLine)).Where(d => Number(d.Record, fromKey) is not null).ToList();
            targets.Should().NotBeEmpty();
            foreach (var doc in targets)
            {
                var origin = sources[Number(doc.Record, fromKey)!.Value];
                foreach (var line in doc.Lines)
                {
                    var index = origin.Lines.FindIndex(l => l.Id == Number(line, trace));
                    index.Should().BeGreaterThanOrEqualTo(0, $"{target} 的明細追溯指向來源單據的列");
                    line.References[trace].Title.Should().Be(
                        $"{DemoGeneratedFixture.Text(origin.Record, no)} #{index + 1} · {DemoGeneratedFixture.Text(origin.Lines[index], name)}");
                }
            }
        }
    }

    [Fact]
    public async Task Tol17_PoToReceipt_AllowsFivePercent_AndTheShowcasePoCanTake105()
    {
        // #184 TOL-17：採購轉進貨允許超轉 5%，一張已確認、未轉出的採購單數量 100，走查轉 105 成功、106 被擋
        fx.Generated();
        var remark = await fx.Key("pur-po", "備註");
        var po = (await Docs("pur-po", "pur-po-line"))
            .Where(p => DemoGeneratedFixture.Text(p.Record, remark)?.StartsWith("超收示範") == true).Should().ContainSingle().Subject;
        po.Status.Should().Be("已確認");

        var conversions = (List<ConversionAvailability>)(await fx.As("keeper01", new GetRecordConversionsRequest(po.Record.Id))).Data!;
        var toReceipt = conversions.Single(c => c.Key == PoToReceipt);
        toReceipt.TolerancePercent.Should().Be(5m);
        toReceipt.Allowed.Should().BeTrue(toReceipt.Reason);
        toReceipt.Targets.Should().BeEmpty();
        var line = toReceipt.Lines.Should().ContainSingle().Subject;
        (line.Quantity, line.Converted, line.Remaining, line.MaxQuantity).Should().Be((100m, 0m, 100m, 105m));

        // 庫存對採購的整合照常運作（改比例不算定義衝突，D-08）
        var inventory = await fx.Host.Db.Context.Set<App>().AsNoTracking().SingleAsync(a => a.Key == DemoCatalog.InventoryAppId);
        var integration = await fx.Host.Db.Context.Set<AppIntegration>().AsNoTracking()
            .SingleAsync(x => x.AppId == inventory.Id && x.Code == "fromPurchase");
        integration.Status.Should().Be(IntegrationStatus.Active, integration.Reason);
    }

    [Fact]
    public async Task CancelledOrder_ReleasesTheQuoteLines()
    {
        fx.Generated();
        var from = await fx.Key("sales-order", "來源報價單");
        var cancelled = (await Docs("sales-order", "sales-order-line")).Where(o => o.Status == "已取消" && Number(o.Record, from) is not null)
            .Should().ContainSingle().Subject;

        (await Lines(Number(cancelled.Record, from)!.Value, QuoteToOrder)).Should().OnlyContain(l => l.Converted == 0 && l.Remaining == l.Quantity);
    }
}
