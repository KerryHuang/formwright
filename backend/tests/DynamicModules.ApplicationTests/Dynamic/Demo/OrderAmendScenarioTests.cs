using System.Text.Json;
using DynamicModules.Application.Dynamic.AmendService.Data;
using DynamicModules.Application.Dynamic.AmendService.Queries.GetRecordAmendments;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>Demo 的訂單變更與容許比例（s2f Task 17）：變更紀錄由產品程式自然產生，不直接寫資料。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class OrderAmendScenarioTests(DemoGeneratedFixture fx)
{
    private async Task<List<DynamicRecordResponse>> Orders()
    {
        var all = await fx.Records("sales-order");
        var full = new List<DynamicRecordResponse>();
        foreach (var o in all) full.Add((DynamicRecordResponse)(await fx.Host.Send(new GetRecordRequest(o.Id))).Data!);
        return full;
    }

    private async Task<List<RecordAmendmentResponse>> Amendments(long id) =>
        ((IEnumerable<RecordAmendmentResponse>)(await fx.Host.Send(new GetRecordAmendmentsRequest(id, "zh-TW"))).Data!).ToList();

    [Fact]
    public async Task TwiceAmendedOrder_HasTwoClosedAmendments()
    {
        fx.Generated();
        var order = (await Orders()).Should().ContainSingle(o => o.AmendmentCount == 2).Subject;
        order.Amendment.Should().BeNull("兩次都已再確認");
        var list = await Amendments(order.Id);
        list.OrderBy(a => a.Seq).Select(a => a.Reason).Should().Equal("客戶要求延後交期", "客戶追加數量");
        list.Should().OnlyContain(a => a.ClosedTime != null && !a.ClosedByCancel && a.Diff != null);
        list.Single(a => a.Seq == 1).Diff!.Header.Select(f => f.FieldLabel).Should().Contain("交期");
        list.Single(a => a.Seq == 2).Diff!.Lines.Should().Contain(l => l.Kind == "modified" && l.Fields.Any(f => f.FieldLabel == "數量"));
    }

    [Fact]
    public async Task OrderLeftChanging_ReasonAndNewMakeLine()
    {
        fx.Generated();
        var changing = await fx.Opt("sales-order", "狀態", "變更中");
        var status = await fx.Key("sales-order", "狀態");
        var order = (await Orders()).Should().ContainSingle(o => o.Amendment != null).Subject;
        DemoGeneratedFixture.Text(order, status).Should().Be(changing);
        order.Amendment!.Reason.Should().Be(OrderScenario.AmendOpenReason);
        order.Amendment.Seq.Should().Be(1);
        var itemName = order.Details!["sales-order-line"].Select(r => r.Title).ToList();
        itemName.Should().Contain(t => t != null && t.Contains("軸承座"), "變更中追加的自製品列");
    }

    [Fact]
    public async Task Masters_TolerancePercents()
    {
        fx.Generated();
        decimal? Pct(DynamicRecordResponse r, string key) => r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetDecimal() : null;
        var partners = await fx.Records("master-partner");
        var name = await fx.Key("master-partner", "名稱");
        var over = await fx.Key("master-partner", "超交容許 %");
        var receipt = await fx.Key("master-partner", "超收容許 %");
        var showcase = partners.Single(p => DemoGeneratedFixture.Text(p, name) == MasterScenario.ShowcaseCompany);
        Pct(showcase, over).Should().Be(MasterScenario.ShowcaseOverDelivery);
        Pct(partners.Single(p => DemoGeneratedFixture.Text(p, name) == MasterScenario.ToleranceSupplier), receipt).Should().Be(MasterScenario.ToleranceSupplierOverReceipt);
        partners.Count(p => Pct(p, over) is not null).Should().Be(1, "其他客戶留空，退回品項或轉換設定");

        var items = await fx.Records("master-item");
        var no = await fx.Key("master-item", "品號");
        var itemOver = await fx.Key("master-item", "超交容許 %");
        var bearing = items.Single(i => DemoGeneratedFixture.Text(i, no) == MasterScenario.ToleranceItemNo);
        Pct(bearing, itemOver).Should().Be(MasterScenario.ToleranceItemOverDelivery);
        bearing.ModifiedUserId.Should().BeOneOf(["manager01", "ops01"], "銷售主管補設；這個成品之後被庫存主管開批號控管（完工批號示範，s2g5）");
        items.Count(i => Pct(i, itemOver) is not null).Should().Be(1);
    }

    [Fact]
    public async Task PoAmended_ThroughApproval()
    {
        fx.Generated();
        var amended = new List<RecordAmendmentResponse>();
        foreach (var po in await fx.Records(PurchaseScenario.PoModule))
            amended.AddRange((await Amendments(po.Id)).Where(a => a.Reason == PurchaseScenario.PoAmendReason));
        var a = amended.Should().ContainSingle().Subject;
        a.ClosedTime.Should().NotBeNull();
        a.ClosedByCancel.Should().BeFalse();
        a.ClosedUserId.Should().Be("ops01", "金額達門檻，再確認走原簽核由主管核准");
        a.Diff!.Header.Select(f => f.FieldLabel).Should().Contain("預定交期");
    }

    [Fact]
    public void ReleasedWorkorder_PlannerNotified()
    {
        fx.Generated();
        var lines = fx.Host.Db.Context.Set<Notification>().AsNoTracking()
            .Where(n => n.UserId == "planner01" && n.Kind == NotificationKinds.IntegrationAmendNotice).AsEnumerable()
            .SelectMany(n => JsonDocument.Parse(n.DataJson!).RootElement.GetProperty("lines").EnumerateArray().Select(x => x.GetString()!))
            .ToList();
        lines.Should().Contain(l => l.Contains("已發放"), "發放後才改量，工令不自動調整、改通知生管");
    }

    [Fact]
    public async Task SupplierToleranceShowcasePo_LinePctFromSupplier()
    {
        fx.Generated();
        var remark = await fx.Key(PurchaseScenario.PoModule, "備註");
        var po = (await fx.Records(PurchaseScenario.PoModule)).Should()
            .ContainSingle(p => (DemoGeneratedFixture.Text(p, remark) ?? "").StartsWith(ShipmentScenario.SupplierToleranceRemark)).Subject;
        var full = (DynamicRecordResponse)(await fx.Host.Send(new GetRecordRequest(po.Id))).Data!;
        var pct = await fx.Key("pur-po-line", "超收容許 %");
        full.Details!["pur-po-line"].Should().ContainSingle().Which.Values[pct]!.Value.GetDecimal()
            .Should().Be(MasterScenario.ToleranceSupplierOverReceipt, "供應商的 3% 優先於轉換設定的 5%");
    }
}
