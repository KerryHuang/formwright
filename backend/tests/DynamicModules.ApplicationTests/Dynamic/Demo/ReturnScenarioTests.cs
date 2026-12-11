using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// s2g2 銷貨與採購退回的 Demo 示範：成功路徑（銷退過帳回寫訂單已出貨量、採退過帳回寫已進貨量）與失敗分支
/// （超過可退量被擋、訂單已完成時銷退過帳被擋）。會寫入的嘗試用自己的一份複本。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class ReturnScenarioTests(DemoGeneratedFixture fx)
{
    private async Task<DynamicRecordResponse> Full(long id) => (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(id))).Data!;

    private async Task<DynamicRecordResponse> OrderByRemark(string remark)
    {
        var key = await fx.Key("sales-order", "備註");
        return await Full((await fx.Records("sales-order")).Single(o => DemoGeneratedFixture.Text(o, key) == remark).Id);
    }

    private async Task<DynamicRecordResponse> ShipmentOf(DynamicRecordResponse order)
    {
        var from = await fx.Key("inv-shipment", "來源訂單");
        return await Full((await fx.Records("inv-shipment")).Single(s => s.Values.GetValueOrDefault(from) is { ValueKind: JsonValueKind.Number } v && v.GetInt64() == order.Id).Id);
    }

    private async Task<DynamicRecordResponse> ReturnOf(DynamicRecordResponse shipment)
    {
        var from = await fx.Key("inv-sreturn", "原出貨單");
        return await Full((await fx.Records("inv-sreturn")).Single(s => s.Values.GetValueOrDefault(from) is { ValueKind: JsonValueKind.Number } v && v.GetInt64() == shipment.Id).Id);
    }

    private async Task<string> StatusOf(string module, DynamicRecordResponse r)
    {
        var status = await fx.Key(module, "狀態");
        var value = DemoGeneratedFixture.Text(r, status);
        return (await fx.Module(module)).Blocks.SelectMany(b => b.Fields).Single(f => f.Key == status).Options.Single(o => o.Value == value).Label.Resolve("zh-TW");
    }

    [Fact]
    public async Task Demo_SalesReturnPosted_DeliveredIsNet_OrderBackToConfirmed()
    {
        fx.Generated();
        var order = await OrderByRemark(ShipmentScenario.ReturnOrderRemark);
        (await StatusOf("sales-order", order)).Should().Be("已確認", "出 8 退 3，已出貨量不足自動退回已確認");
        order.Details!["sales-order-line"].Single().Values[await fx.Key("sales-order-line", "已出貨量")]!.Value.GetDecimal().Should().Be(5m);
        var ret = await ReturnOf(await ShipmentOf(order));
        (await StatusOf("inv-sreturn", ret)).Should().Be("已過帳");
    }

    [Fact]
    public async Task Demo_OverReturn_Blocked()
    {
        fx.Generated();
        var shipment = await ShipmentOf(await OrderByRemark(ShipmentScenario.ReturnOrderRemark));
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var result = await host.Send(new ConvertRecordRequest(shipment.Id, "inv-shipment-to-sreturn", null, [],
            [new ConvertLineInput(shipment.Details!["inv-shipment-line"].Single().Id, 6)]));
        result.IsSuccess.Should().BeFalse();
        string.Join(";", result.Errors.SelectMany(e => e.Value)).Should().Contain("轉換數量超過剩餘量");
    }

    [Fact]
    public async Task Demo_CompletedOrder_ReturnPostBlocked()
    {
        fx.Generated();
        var order = await OrderByRemark(ShipmentScenario.ReturnClosedOrderRemark);
        (await StatusOf("sales-order", order)).Should().Be("已完成");
        var ret = await ReturnOf(await ShipmentOf(order));
        (await StatusOf("inv-sreturn", ret)).Should().Be("草稿");

        var status = await fx.Key("inv-sreturn", "狀態");
        var posted = await fx.Opt("inv-sreturn", "狀態", "已過帳");
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var result = await host.Send(new UpdateRecordRequest(ret.Id,
            new() { [status] = JsonSerializer.SerializeToElement(posted) }, ret.RowVersion));
        result.IsSuccess.Should().BeFalse();
        (result.Message + string.Join(";", result.Errors.SelectMany(e => e.Value))).Should().Contain("上游單據已結案");
    }

    [Fact]
    public async Task Demo_ReturnedQty_OnShipmentLine_CountsPostedReturnsOnly()
    {
        fx.Generated();
        // s3c3 K-04：出 8、退 3 已過帳 → 原出貨明細已退回量 3；已完成訂單那張銷退留草稿 → 0
        var returnedKey = await fx.Key("inv-shipment-line", "已退回量");
        decimal Returned(DynamicRecordResponse shipment) =>
            shipment.Details!["inv-shipment-line"].Single().Values.GetValueOrDefault(returnedKey) is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : 0m;
        Returned(await ShipmentOf(await OrderByRemark(ShipmentScenario.ReturnOrderRemark))).Should().Be(3m);
        Returned(await ShipmentOf(await OrderByRemark(ShipmentScenario.ReturnClosedOrderRemark))).Should().Be(0m, "草稿銷退不累計");
    }

    private async Task<DynamicRecordResponse> MultiReturn()
    {
        var remark = await fx.Key("inv-sreturn", "備註");
        return await Full((await fx.Records("inv-sreturn")).Single(r => DemoGeneratedFixture.Text(r, remark) == ShipmentScenario.MultiReturnRemark).Id);
    }

    [Fact]
    public async Task Demo_MultiPickReturn_DraftHasTwoPickedLines()
    {
        fx.Generated();
        var ret = await MultiReturn();
        (await StatusOf("inv-sreturn", ret)).Should().Be("草稿");
        var (source, item) = (await fx.Key("inv-sreturn-line", "原出貨明細"), await fx.Key("inv-sreturn-line", "品項"));
        var lines = ret.Details!["inv-sreturn-line"];
        lines.Should().HaveCount(2);
        lines.Select(l => l.Values[source]!.Value.GetInt64()).Distinct().Should().HaveCount(2);
        lines.Should().OnlyContain(l => l.Values[item]!.Value.ValueKind == JsonValueKind.Number, "選了原出貨明細就帶入品項");
    }

    [Fact]
    public async Task Demo_MultiPick_OtherCustomersShipmentLine_Blocked()
    {
        fx.Generated();
        var ret = await MultiReturn();
        var other = await ShipmentOf(await OrderByRemark(ShipmentScenario.ReturnClosedOrderRemark));   // 綠野食品的出貨
        var (source, qty) = (await fx.Key("inv-sreturn-line", "原出貨明細"), await fx.Key("inv-sreturn-line", "數量"));
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var result = await host.Send(new UpdateRecordRequest(ret.Id, [], ret.RowVersion, Details: new()
        {
            ["inv-sreturn-line"] = [new DetailRowInput(null, new()
            {
                [source] = JsonSerializer.SerializeToElement(other.Details!["inv-shipment-line"].Single().Id), [qty] = JsonSerializer.SerializeToElement(1m),
            }, null)]
        }));
        result.IsSuccess.Should().BeFalse();
        string.Join(";", result.Errors.SelectMany(e => e.Value)).Should().Contain("不能選為原出貨明細");
    }

    [Fact]
    public async Task Demo_PurchaseReturnPosted_ReceivedIsNet_PoStaysClosed()
    {
        fx.Generated();
        var remark = await fx.Key("inv-preturn", "備註");
        var ret = await Full((await fx.Records("inv-preturn")).Single(r => DemoGeneratedFixture.Text(r, remark) == InventoryScenario.PurchaseReturnRemark).Id);
        (await StatusOf("inv-preturn", ret)).Should().Be("已過帳");
        var poLineKey = await fx.Key("inv-preturn-line", "來源採購明細");
        var poLineId = ret.Details!["inv-preturn-line"].Single().Values[poLineKey]!.Value.GetInt64();
        DynamicRecordResponse? poLine = null;
        foreach (var po in await fx.Records("pur-po"))
            poLine ??= (await Full(po.Id)).Details!["pur-po-line"].SingleOrDefault(l => l.Id == poLineId);
        poLine.Should().NotBeNull("採退明細的來源採購明細要找得到");
        var qty = poLine!.Values[await fx.Key("pur-po-line", "數量")]!.Value.GetDecimal();
        poLine.Values[await fx.Key("pur-po-line", "已進貨量")]!.Value.GetDecimal().Should().Be(qty - 5, "全數到貨後退 5");
    }
}
