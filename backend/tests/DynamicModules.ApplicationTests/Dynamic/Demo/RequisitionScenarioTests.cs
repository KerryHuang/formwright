using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ConversionService.Commands.ConvertRecord;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的請購（s4p1 §16）：成功路徑是生管開三列、兩家主要供應商，採購依供應商轉出兩張採購單、請購自動轉「已轉採購」；
/// 失敗分支是一列拋光砂紙沒有主要供應商，轉採購整筆被擋；採購人員自己開的草稿，請購人員看不到（範圍本人）。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class RequisitionScenarioTests(DemoGeneratedFixture fx)
{
    private const string Pr = "pur-pr", PrLine = "pur-pr-line", Po = "pur-po";

    private async Task<DynamicRecordResponse> PrByRemark(string remark)
    {
        var key = await fx.Key(Pr, "備註");
        return (await fx.Records(Pr)).Single(r => DemoGeneratedFixture.Text(r, key) == remark);
    }

    private async Task<DynamicRecordResponse> Full(long id) => (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(id))).Data!;

    [Fact]
    public async Task Converted_requisition_split_into_two_purchase_orders_by_main_supplier()
    {
        fx.Generated();
        var pr = await Full((await PrByRemark(PurchaseScenario.PrConvertedRemark)).Id);
        DemoGeneratedFixture.Text(pr, await fx.Key(Pr, "狀態")).Should().Be(await fx.Opt(Pr, "狀態", "已轉採購"));
        pr.CreatedUserId.Should().Be(PurchaseScenario.Requester);

        var fromPr = await fx.Key(Po, "來源請購單");
        var supplier = await fx.Key(Po, "供應商");
        var pos = (await fx.Records(Po)).Where(r => r.Values.TryGetValue(fromPr, out var v) && v?.GetInt64() == pr.Id).ToList();
        pos.Should().HaveCount(2);
        pos.Select(p => p.References[supplier].Title).Should().BeEquivalentTo(MasterScenario.SteelSupplier, MasterScenario.HardwareSupplier);
        var lines = pr.Details![PrLine];
        lines.Select(l => l.Values[fx.Key(PrLine, "已轉採購量").Result]!.Value.GetDecimal())
            .Should().Equal(lines.Select(l => l.Values[fx.Key(PrLine, "數量").Result]!.Value.GetDecimal()));
    }

    [Fact]
    public async Task Requisition_with_a_line_without_supplier_cannot_be_converted()
    {
        fx.Generated();
        var pr = await Full((await PrByRemark(PurchaseScenario.PrBlockedRemark)).Id);
        DemoGeneratedFixture.Text(pr, await fx.Key(Pr, "狀態")).Should().Be(await fx.Opt(Pr, "狀態", "已送出"));
        var supplier = await fx.Key(PrLine, "供應商");
        var qty = await fx.Key(PrLine, "數量");
        var lines = pr.Details![PrLine].OrderBy(l => l.Id).ToList();
        lines.Select(l => l.Values.TryGetValue(supplier, out var v) && v is not null).Should().Equal(true, false);

        var result = await fx.As("buyer01", new ConvertRecordRequest(pr.Id, "pur-pr-to-po", null, null,
            [.. lines.Select(l => new ConvertLineInput(l.Id, l.Values[qty]!.Value.GetDecimal()))]));
        result.IsSuccess.Should().BeFalse();
        result.Errors!["lines[1].sourceLineId"].Should().ContainSingle().Which.Should().Be("第 2 列的「供應商」沒有值，不能轉換");
    }

    [Fact]
    public async Task Requester_only_sees_own_requisitions()
    {
        fx.Generated();
        var all = await fx.Records(Pr);
        all.Should().Contain(r => r.CreatedUserId == "buyer01");
        var mine = await fx.Records(Pr, PurchaseScenario.Requester);
        mine.Should().NotBeEmpty().And.OnlyContain(r => r.CreatedUserId == PurchaseScenario.Requester);
        mine.Should().HaveCount(all.Count(r => r.CreatedUserId == PurchaseScenario.Requester));
    }
}
