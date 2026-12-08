using DynamicModules.Application.Dynamic.ConversionService.Data;
using DynamicModules.Application.Dynamic.ConversionService.Queries.GetRecordConversions;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecordHistory;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 預設開啟的「客戶開發」：資料量、六個階段、各種報價狀態、部分轉換，以及 Demo 帳號靠既有群組就能走完流程。
/// pb2 起報價單與訂單在「銷售」（sales-quote、sales-order）；銷售訂單另有訂單劇本直接建的 40 張，這裡只看報價轉出的。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class CrmScenarioTests(DemoGeneratedFixture fx)
{
    private async Task<Dictionary<string, int>> Mix(string module, string statusLabel, string user = "admin")
    {
        fx.Generated();
        var key = await fx.Key(module, statusLabel);
        var mod = await fx.Module(module);
        var labels = mod.Blocks.SelectMany(b => b.Fields).Single(f => f.Key == key).Options.ToDictionary(o => o.Value, o => o.Label.Resolve("zh-TW"));
        return (await fx.Records(module, user)).GroupBy(r => labels[DemoGeneratedFixture.Text(r, key)!]).ToDictionary(g => g.Key, g => g.Count());
    }

    /// <summary>#81 示範：恰好一筆潛在客戶的狀態推進是經 AI 寫入（歷程來源 MCP），其餘都是畫面。</summary>
    [Fact]
    public async Task OneLeadStatusChangeIsViaAi()
    {
        fx.Generated();
        var statusKey = await fx.Key("crm-lead", "狀態");
        var viaAi = new List<RecordHistoryResponse>();
        foreach (var lead in await fx.Records("crm-lead"))
        {
            var page = (PagedResponse<RecordHistoryResponse>)(await fx.As("admin", new GetRecordHistoryRequest(lead.Id, 1, 50, "zh-TW"))).Data!;
            page.Items.Should().OnlyContain(h => h.Channel == AuditChannel.Ui || h.Channel == AuditChannel.Mcp);
            viaAi.AddRange(page.Items.Where(h => h.Channel == AuditChannel.Mcp));
        }
        viaAi.Should().ContainSingle();
        viaAi[0].Operation.Should().Be("update");
        viaAi[0].FieldKey.Should().Be(statusKey);
        viaAi[0].NewText.Should().Be("已聯繫");
    }

    [Fact]
    public async Task OpportunitiesCoverAllSixStages()
    {
        var mix = await Mix("crm-opportunity", "階段");
        mix.Keys.Should().BeEquivalentTo("初步接觸", "需求確認", "提案報價", "議價", "成交", "失敗");
    }

    [Fact]
    public async Task QuotesCoverDraftPendingRejectedAndApproved_AndOrdersExist()
    {
        var mix = await Mix("sales-quote", "狀態");
        mix.Keys.Should().BeEquivalentTo("草稿", "待核准", "已退回", "已核准");
        mix["已核准"].Should().BeGreaterThanOrEqualTo(4);
        var source = await fx.Key("sales-order", "來源報價單");
        (await fx.Records("sales-order")).Count(o => o.Values.GetValueOrDefault(source) is { ValueKind: System.Text.Json.JsonValueKind.Number })
            .Should().Be(5);
        (await Mix("crm-lead", "狀態")).Keys.Should().BeEquivalentTo("新線索", "已聯繫", "已確認", "流失");
    }

    [Fact]
    public async Task SomeApprovedQuotesAreOnlyPartlyConverted_AndSomeNotAtAll()
    {
        fx.Generated();
        var statusKey = await fx.Key("sales-quote", "狀態");
        var approved = await fx.Opt("sales-quote", "狀態", "已核准");
        var partial = 0;
        var untouched = 0;
        foreach (var quote in (await fx.Records("sales-quote")).Where(q => DemoGeneratedFixture.Text(q, statusKey) == approved))
        {
            var availability = (List<ConversionAvailability>)(await fx.As("admin", new GetRecordConversionsRequest(quote.Id))).Data!;
            var lines = availability.Single(c => c.Key == "sales-quote-to-order").Lines!;
            var converted = lines.Sum(l => l.Converted);
            if (converted == 0) untouched++;
            else if (lines.Any(l => l.Remaining > 0)) partial++;
        }
        partial.Should().BeGreaterThanOrEqualTo(1);
        untouched.Should().BeGreaterThanOrEqualTo(1);
    }

    /// <summary>rf1 Demo：一部分報價單與訂單填了本單客戶的聯絡人，另一部分留白；訂單的聯絡人跟著來源報價單。</summary>
    [Fact]
    public async Task SomeQuotesAndOrdersHaveAContactOfTheirCustomer()
    {
        fx.Generated();
        var company = await fx.Key("master-contact", "目前公司");
        var companyOf = (await fx.Records("master-contact")).ToDictionary(c => c.Id, c => c.Values[company]!.Value.GetInt64());
        async Task<List<(long Id, long Customer, long? Contact)>> Documents(string module)
        {
            var customer = await fx.Key(module, "客戶");
            var contact = await fx.Key(module, "聯絡人");
            return (await fx.Records(module)).Select(r => (r.Id, r.Values[customer]!.Value.GetInt64(),
                r.Values.GetValueOrDefault(contact) is { ValueKind: System.Text.Json.JsonValueKind.Number } v ? v.GetInt64() : (long?)null)).ToList();
        }

        var quotes = await Documents("sales-quote");
        var source = await fx.Key("sales-order", "來源報價單");
        var converted = (await fx.Records("sales-order")).Where(o => o.Values.GetValueOrDefault(source) is { ValueKind: System.Text.Json.JsonValueKind.Number })
            .Select(o => o.Id).ToHashSet();
        var orders = (await Documents("sales-order")).Where(o => converted.Contains(o.Id)).ToList();
        foreach (var documents in new[] { quotes, orders })
            documents.Should().Contain(d => d.Contact != null).And.Contain(d => d.Contact == null);
        orders.Where(d => d.Contact != null).Should().OnlyContain(d => companyOf[d.Contact!.Value] == d.Customer);
        // pb2 示範分支（D-19）：恰好一張報價單的聯絡人在報價之後換了公司（轉訂單時留白並提示）
        quotes.Where(d => d.Contact != null && companyOf[d.Contact.Value] != d.Customer).Should().ContainSingle();
        foreach (var order in (await fx.Records("sales-order")).Where(o => converted.Contains(o.Id)))
            orders.Single(o => o.Id == order.Id).Contact.Should().Be(quotes.Single(q => q.Id == order.Values[source]!.Value.GetInt64()).Contact);
    }

    [Fact]
    public async Task DemoAccounts_SeeTheApp_ThroughTheExistingGroups_AndOthersDoNot()
    {
        fx.Generated();
        foreach (var user in new[] { "sales01", "sales02", "manager01" })
            (await fx.Records("sales-quote", user)).Should().NotBeEmpty(user);
        var floor = await fx.As("floor01", new DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords.GetPagedRecordsRequest(
            "sales-quote", 1, 10, null, [], [], null));
        floor.IsSuccess.Should().BeFalse("現場人員不在業務群組，不該看到報價單");
    }

    [Fact]
    public void CrmSteps_AreNotMissingFromTheTimeline()
    {
        fx.Generated();
        ((DemoGenerateResult)fx.Result.Data!).Steps.Should().BeGreaterThan(650);
    }
}
