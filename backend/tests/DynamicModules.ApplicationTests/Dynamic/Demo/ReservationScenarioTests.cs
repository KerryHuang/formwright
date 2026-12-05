using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.EventService.Manual;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// s2g4 預留與可用量的 Demo 示範（設計 §17 第 3 項預留部分、第 4 項）：訂 10 箱確認預留、出 8 退 1 後已預留 2 箱缺量 1 箱且不自動補、
/// 按「重新預留」補足；台中倉可用量不足的訂單部分預留並顯示缺量。會寫入的嘗試用自己的一份複本。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class ReservationScenarioTests(DemoGeneratedFixture fx)
{
    private async Task<DynamicRecordResponse> Full(long id) => (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(id))).Data!;

    private async Task<DynamicRecordResponse> OrderByRemark(string remark)
    {
        var key = await fx.Key("sales-order", "備註");
        return await Full((await fx.Records("sales-order")).Single(o => DemoGeneratedFixture.Text(o, key) == remark).Id);
    }

    private async Task<decimal> LineAsync(DynamicRecordResponse order, string label) =>
        order.Details!["sales-order-line"].Single().Values.GetValueOrDefault(await fx.Key("sales-order-line", label)) is { } v ? v.GetDecimal() : 0m;

    [Fact]
    public async Task Demo_ReservedOrder_ShipReturn_Reserved2Short1_NotRefilled()
    {
        fx.Generated();
        var order = await OrderByRemark(ShipmentScenario.ReserveOrderRemark);
        (await LineAsync(order, "已出貨量")).Should().Be(7m, "出 8 退 1");
        (await LineAsync(order, "已預留")).Should().Be(2m, "確認預留 10 箱、出貨釋放 8 箱");
        (await LineAsync(order, "缺量")).Should().Be(1m, "銷退不自動補預留");
        order.Actions.Should().ContainSingle(a => a.Event == "inv-order-reserve-now");
    }

    [Fact]
    public async Task Demo_ReserveAgain_FillsShort()
    {
        fx.Generated();
        var order = await OrderByRemark(ShipmentScenario.ReserveOrderRemark);
        await using var host = await DemoSnapshot.CreateHostAsync();
        using (ActingScope.Begin("admin"))
            (await host.Send(new RunRecordActionRequest(order.Id, "inv-order-reserve-now"))).IsSuccess.Should().BeTrue();
        using (ActingScope.Begin("admin"))
        {
            var after = (DynamicRecordResponse)(await host.Send(new GetRecordRequest(order.Id))).Data!;
            after.Details!["sales-order-line"].Single().Values[await fx.Key("sales-order-line", "缺量")]!.Value.GetDecimal().Should().Be(0m);
        }
    }

    [Fact]
    public async Task Demo_TaichungShort_PartialReserve_ShortShown()
    {
        fx.Generated();
        var order = await OrderByRemark(ShipmentScenario.ShortReserveOrderRemark);
        (await LineAsync(order, "已預留")).Should().Be(2m, "台中倉只有 48 瓶");
        (await LineAsync(order, "缺量")).Should().Be(8m);
    }
}
