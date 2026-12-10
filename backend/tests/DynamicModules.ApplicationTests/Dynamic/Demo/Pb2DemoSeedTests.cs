using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Commands;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Queries;
using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>pb2 的示範分支（設計 D-19）：走查 PB2-03、04、10、12、17、18、25 要用的記錄在產生結果裡就有。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class Pb2DemoSeedTests(DemoGeneratedFixture fx)
{
    private async Task<List<(DynamicRecordResponse Record, string Name)>> Named(string module, string label, string user = "admin")
    {
        var key = await fx.Key(module, label);
        return [.. (await fx.Records(module, user)).Select(r => (r, DemoGeneratedFixture.Text(r, key)!))];
    }

    private static long? Ref(DynamicRecordResponse r, string key) =>
        r.Values.GetValueOrDefault(key) is { ValueKind: JsonValueKind.Number } v ? v.GetInt64() : null;

    private async Task<long> Partner(string name) => (await Named("master-partner", "名稱")).Single(p => p.Name == name).Record.Id;

    private async Task<List<ConversionAvailability>> Conversions(long id, string user) =>
        (List<ConversionAvailability>)(await fx.As(user, new GetRecordConversionsRequest(id))).Data!;

    [Fact]
    public async Task Demo_HasOpportunitiesForConversionCases()
    {
        fx.Generated();
        var opportunities = await Named("crm-opportunity", "名稱", "sales01");
        var stage = await fx.Key("crm-opportunity", "階段");
        var customer = await fx.Key("crm-opportunity", "客戶");
        var source = await fx.Key("sales-quote", "來源商機");
        var quotes = await fx.Records("sales-quote");

        var proposal = opportunities.Single(o => o.Name == "晨曦機械 產線擴充").Record;
        DemoGeneratedFixture.Text(proposal, stage).Should().Be(await fx.Opt("crm-opportunity", "階段", "提案報價"));
        Ref(proposal, customer).Should().Be(await Partner("晨曦機械"));
        proposal.OwnerUserId.Should().Be("sales01");
        quotes.Should().NotContain(q => Ref(q, source) == proposal.Id, "尚未轉報價，留給走查");
        (await Conversions(proposal.Id, "sales01")).Single(c => c.Key == "sales-opportunity-to-quote").Allowed.Should().BeTrue();

        var qualification = opportunities.Single(o => o.Name == "遠見電子 試產評估").Record;
        DemoGeneratedFixture.Text(qualification, stage).Should().Be(await fx.Opt("crm-opportunity", "階段", "需求確認"));
        Ref(qualification, customer).Should().Be(await Partner("遠見電子"));
        qualification.OwnerUserId.Should().Be("sales01");
        (await Conversions(qualification.Id, "sales01")).Single(c => c.Key == "sales-opportunity-to-quote")
            .Should().Match<ConversionAvailability>(c => !c.Allowed && c.Reason == "來源單據目前的狀態不能轉換");
    }

    [Fact]
    public async Task Demo_HasQuoteWhoseContactChangedCompany()
    {
        fx.Generated();
        var chenxi = await Partner("晨曦機械");
        var yuanjian = await Partner("遠見電子");
        var company = await fx.Key("master-contact", "目前公司");
        var contacts = await Named("master-contact", "姓名");
        // 只有一位王雅婷（示範分支建在晨曦機械、之後搬到遠見電子）
        var moved = contacts.Should().ContainSingle(c => c.Name == "王雅婷").Which.Record;
        Ref(moved, company).Should().Be(yuanjian);
        contacts.Should().ContainSingle(c => c.Name == "李家豪").Which.Record.Values[company]!.Value.GetInt64().Should().Be(yuanjian);

        var contactKey = await fx.Key("sales-quote", "聯絡人");
        var customerKey = await fx.Key("sales-quote", "客戶");
        var quote = (await fx.Records("sales-quote", "sales01")).Single(q => Ref(q, contactKey) == moved.Id);
        Ref(quote, customerKey).Should().Be(chenxi);
        DemoGeneratedFixture.Text(quote, await fx.Key("sales-quote", "狀態")).Should().Be(await fx.Opt("sales-quote", "狀態", "已核准"));

        var items = await Named("master-item", "品號");
        var item = items.Single(i => i.Name == "A-100").Record;
        DemoGeneratedFixture.Text(item, await fx.Key("master-item", "名稱")).Should().Be("六角螺絲");
        var box = (await Named("master-unit", "代碼")).Single(u => u.Name == "CTN").Record;
        Ref(item, await fx.Key("master-item", "庫存單位")).Should().Be(box.Id, "示範品項的庫存單位是盒");
        item.Values[await fx.Key("master-item", "參考售價（每預設銷售單位）")]!.Value.GetDecimal().Should().Be(120m);

        var full = (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(quote.Id))).Data!;
        var line = full.Details!["sales-quote-line"].Should().ContainSingle().Subject;
        line.Values[await fx.Key("sales-quote-line", "品項")]!.Value.GetInt64().Should().Be(item.Id);
        line.Values[await fx.Key("sales-quote-line", "數量")]!.Value.GetDecimal().Should().Be(1m);

        var source = await fx.Key("sales-order", "來源報價單");
        (await fx.Records("sales-order")).Should().NotContain(o => Ref(o, source) == quote.Id, "轉訂單留給走查");
        (await Conversions(quote.Id, "sales01")).Single(c => c.Key == "sales-quote-to-order").Allowed.Should().BeTrue();
    }

    [Fact]
    public async Task Demo_OrdersForCancelCases()
    {
        fx.Generated();
        var status = await fx.Key("sales-order", "狀態");
        var customer = await fx.Key("sales-order", "客戶");
        var reason = await fx.Key("sales-order", "取消原因");
        var draft = await fx.Opt("sales-order", "狀態", "草稿");
        var confirmed = await fx.Opt("sales-order", "狀態", "已確認");
        var cancelled = await fx.Opt("sales-order", "狀態", "已取消");
        var chenxi = await Partner("晨曦機械");
        var mine = await fx.Records("sales-order", "sales01");

        mine.Should().Contain(o => DemoGeneratedFixture.Text(o, status) == draft && Ref(o, customer) == chenxi, "SO-A：晨曦機械的草稿訂單");
        mine.Should().Contain(o => o.OwnerUserId == "sales01" && DemoGeneratedFixture.Text(o, status) == confirmed,
            "SO-C：sales01 名下的已確認訂單");
        var all = await fx.Records("sales-order", "manager01");
        var soB = all.Where(o => o.OwnerUserId != "sales01" && DemoGeneratedFixture.Text(o, status) == confirmed
            && string.IsNullOrEmpty(DemoGeneratedFixture.Text(o, reason))).ToList();
        soB.Should().NotBeEmpty("SO-B：主管看得到、不屬於 sales01 的已確認訂單，取消原因空白");
        mine.Select(o => o.Id).Should().NotIntersectWith(soB.Select(o => o.Id), "SO-B 不在業務的清單裡");
        all.Should().Contain(o => DemoGeneratedFixture.Text(o, status) == cancelled && !string.IsNullOrEmpty(DemoGeneratedFixture.Text(o, reason)));
    }

    /// <summary>業務群組在銷售訂單的資料範圍是「本人」（設計 D-19）：驗實際看到的記錄，不只驗權限列。</summary>
    [Fact]
    public async Task Demo_SalesSeesOnlyOwnOrders()
    {
        fx.Generated();
        var all = await fx.Records("sales-order", "manager01");

        var mine = await fx.Records("sales-order", "sales01");

        mine.Should().NotBeEmpty().And.OnlyContain(o => o.OwnerUserId == "sales01");
        mine.Count.Should().BeLessThan(all.Count, "主管看全部");
        mine.Select(o => o.Id).Should().BeEquivalentTo(all.Where(o => o.OwnerUserId == "sales01").Select(o => o.Id), "自己的訂單一張不少");
    }

    [Fact]
    public async Task Demo_ProcessesSeeded()
    {
        fx.Generated();
        var processes = (await Named("prod-process", "名稱", "planner01")).OrderBy(p => p.Record.Id).ToList();

        processes.Select(p => p.Name).Should().Equal("備料", "裁切", "粗加工", "精加工", "熱處理", "表面處理", "組裝", "成品檢驗", "包裝");
        processes.Single(p => p.Name == "組裝").Record.Values[await fx.Key("prod-process", "標準工時")]!.Value.GetDecimal().Should().Be(1.5m);
    }

    [Fact]
    public async Task Demo_SalesAndCrmHaveUpgrades()
    {
        fx.Generated();
        foreach (var appId in new[] { DemoCatalog.CrmAppId, DemoCatalog.SalesAppId })
        {
            var preview = (UpgradePreview)(await fx.Host.Send(new PreviewAppUpgradeRequest(appId, new UpgradeBody(null, null)))).Data!;
            preview.FromVersion.Should().NotBe(preview.ToVersion, appId);
            preview.Items.Should().NotBeEmpty(appId);
            if (appId == DemoCatalog.SalesAppId)
                preview.Items.Should().Contain(i => i.Id == $"printTemplate:{DemoOldCrm.ShortenedTemplate}");
        }
    }
}
