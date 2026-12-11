using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Application.Dynamic.ReportService.Queries.RunReport;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// Demo 的會計帳務（s3c 會計設計 §15 的 s3c2 部分；今天 2026-11-05）：9 月 1 日期初開帳、9 月與 10 月的現銷、租金、薪資、轉帳與月底調整、
/// 11 月 4 日一筆現銷與一張借貸不平衡的草稿；會計期間鎖到 9/30。數字回頭核對 T-RP1～T-RP3、T-BK4。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class AccountingScenarioTests(DemoGeneratedFixture fx)
{
    private const string Journal = "acc-journal";
    private static readonly DateOnly LockedThrough = new(2026, 9, 30);

    private async Task<ReportResult> RunAsync(string name, string user = "manager01")
    {
        var id = (await fx.Host.Db.Context.Set<Report>().AsNoTracking().ToListAsync()).Single(r => r.NameI18n.Resolve("zh-TW") == name).Id;
        var result = (ReportResult)(await fx.As(user, new RunReportRequest(id, null, "zh-TW"))).Data!;
        result.State.Should().Be("ok", $"{name}：{result.Message}");
        return result;
    }

    [Fact]
    public async Task TrialBalance_Balances_AndStatementsTieOut()
    {
        fx.Generated();
        var tb = await RunAsync("試算表");
        tb.Total!["debit"].Should().Be(tb.Total["credit"]);
        tb.Total["debit"].Should().Be(80_000, "11 月只有一筆過帳的現銷");
        (tb.Total["closing"] ?? 0).Should().Be(0);

        var income = (await RunAsync("損益表")).Statement!.Lines.ToDictionary(l => l.Id);
        income["rev"].Values[0].Should().Be(80_000);
        income["rev"].Values[1].Should().Be(335_000, "本年累計：9、10、11 月現銷");
        income["net"].Values[1].Should().Be(335_000 - 90_000 - 60_000 - 120_000);

        var balance = (await RunAsync("資產負債表")).Statement!.Lines.ToDictionary(l => l.Id);
        balance["assets"].Values[0].Should().Be(855_000 + 300_000 + 10_000 + 210_000);
        balance["totalLe"].Values[0].Should().Be(1_375_000);
        balance["diff"].Values[0].Should().Be(0);
    }

    [Fact]
    public async Task BankBalance_BookEqualsReconciledPlusOpenItems()
    {
        fx.Generated();
        var row = (await RunAsync("銀行對帳餘額")).Groups!.Single(g => g.GroupLabels[0] == AccountingScenario.MainBank).Values;
        (row["book"], row["reconciled"], row["openIn"], row["openOut"]).Should().Be((855_000m, -30_000m, 1_135_000m, 250_000m));
        row["book"].Should().Be(row["reconciled"] + row["openIn"] - row["openOut"]);
    }

    [Fact]
    public async Task AccountingPeriod_LockedThroughSeptember_WritesIntoItAreRejected()
    {
        fx.Generated();
        using (ActingScope.Begin("ops01"))
        {
            var group = ((PeriodLockListResponse)(await fx.Host.Send(new ListPeriodLocksRequest())).Data!).Groups.Single(g => g.Code == "acc-period");
            group.LockedThrough.Should().Be(LockedThrough);
        }

        await using var host = await DemoSnapshot.CreateHostAsync();
        var date = await fx.Key(Journal, "入帳日期");
        var summary = await fx.Key(Journal, "摘要");
        using var _ = ActingScope.Begin(AccountingScenario.Clerk);
        var created = await host.Send(new CreateRecordRequest(Journal, new()
        {
            [date] = JsonSerializer.SerializeToElement("2026-09-20"), [summary] = JsonSerializer.SerializeToElement("補記 9 月")
        }));
        created.IsSuccess.Should().BeFalse("9 月已鎖定");
        (created.Message + string.Join(";", created.Errors.SelectMany(e => e.Value))).Should().Contain("會計期間");
    }

    [Fact]
    public async Task UnbalancedDraft_StaysDraft_PostingIsRejected_InactiveAccountExists()
    {
        fx.Generated();
        var summary = await fx.Key(Journal, "摘要");
        var draft = (await fx.Records(Journal)).Single(r => DemoGeneratedFixture.Text(r, summary) == AccountingScenario.UnbalancedSummary);
        DemoGeneratedFixture.Text(draft, await fx.Key(Journal, "狀態")).Should().Be(await fx.Opt(Journal, "狀態", "草稿"));

        var status = await fx.Key(Journal, "狀態");
        var posted = await fx.Opt(Journal, "狀態", "已過帳");
        await using var host = await DemoSnapshot.CreateHostAsync();
        using (ActingScope.Begin(AccountingScenario.Clerk))
        {
            var post = await host.Send(new UpdateRecordRequest(draft.Id,
                new() { [status] = JsonSerializer.SerializeToElement(posted) }, draft.RowVersion));
            post.IsSuccess.Should().BeFalse();
            string.Join(";", post.Errors.SelectMany(e => e.Value)).Should().Contain("借方合計要等於貸方合計");
        }

        var code = await fx.Key("acc-account", "科目代號");
        var active = await fx.Key("acc-account", "啟用");
        var retired = (await fx.Records("acc-account")).Single(r => DemoGeneratedFixture.Text(r, code) == "6189");
        retired.Values[active]!.Value.GetBoolean().Should().BeFalse("停用科目在挑選清單看不到");
    }

    [Fact]
    public async Task VouchersAndBankEntries_AreSystemCreated_OneReconciled()
    {
        fx.Generated();
        (await fx.Records("acc-voucher")).Should().HaveCount(1 + 2 * 5 + 1, "期初＋兩個月各五張＋本月一張；草稿不產生傳票");
        var reconciled = await fx.Key("acc-bank-entry", "已對帳");
        var entries = await fx.Records("acc-bank-entry");
        entries.Where(e => e.Values.GetValueOrDefault(reconciled) is { ValueKind: JsonValueKind.True }).Should().ContainSingle();
    }
}
