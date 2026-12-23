using System.Text.Json;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>s2g3 調撥、雜項出入庫、領退料的 Demo 示範：已過帳的成功路徑，與留給走查的被擋草稿。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class StockDocScenarioTests(DemoGeneratedFixture fx)
{
    private async Task<DynamicRecordResponse> ByRemark(string module, string remark)
    {
        var key = await fx.Key(module, "備註");
        var id = (await fx.Records(module)).Single(r => DemoGeneratedFixture.Text(r, key) == remark).Id;
        return (DynamicRecordResponse)(await fx.As("admin", new GetRecordRequest(id))).Data!;
    }

    [Theory]
    [InlineData("inv-transfer", StockDocScenario.TransferRemark)]
    [InlineData("inv-misc", StockDocScenario.SampleRemark)]
    [InlineData("inv-misc", StockDocScenario.ScrapRemark)]
    [InlineData("inv-issue", StockDocScenario.IssueRemark)]
    [InlineData("inv-issue", StockDocScenario.ReturnRemark)]
    public async Task Demo_SuccessPaths_ArePosted(string module, string remark)
    {
        fx.Generated();
        var record = await ByRemark(module, remark);
        DemoGeneratedFixture.Text(record, await fx.Key(module, "狀態")).Should().Be(await fx.Opt(module, "狀態", "已過帳"));
        if (module == "inv-issue")
            record.Values[await fx.Key(module, "工令")]!.Value.ValueKind.Should().Be(JsonValueKind.Number);
    }

    [Theory]
    [InlineData("inv-transfer", StockDocScenario.TransferShortRemark, "庫存不足")]
    [InlineData("inv-issue", StockDocScenario.OverReturnRemark, "退料超過已領")]
    [InlineData("inv-issue", StockDocScenario.MaterialOverReturnRemark, "退料超過這一列的已領量")]   // s4p3 §16
    public async Task Demo_BlockedDrafts_CannotPost(string module, string remark, string message)
    {
        fx.Generated();
        var draft = await ByRemark(module, remark);
        var status = await fx.Key(module, "狀態");
        var posted = await fx.Opt(module, "狀態", "已過帳");
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("keeper01");
        var result = await host.Send(new UpdateRecordRequest(draft.Id, new() { [status] = JsonSerializer.SerializeToElement(posted) }, draft.RowVersion));
        result.IsSuccess.Should().BeFalse();
        string.Join(";", result.Errors.SelectMany(e => e.Value)).Should().Contain(message);
    }

    /// <summary>s4p3 §16 成功路徑：轉領料單過帳，加固桌腳那列已領 24；手加的法蘭墊片庫存只有 2，部分預留、有缺量。</summary>
    [Fact]
    public async Task Demo_Materials_IssuedAndPartiallyReserved()
    {
        fx.Generated();
        var issue = await ByRemark("inv-issue", StockDocScenario.MaterialIssueRemark);
        DemoGeneratedFixture.Text(issue, await fx.Key("inv-issue", "狀態")).Should().Be(await fx.Opt("inv-issue", "狀態", "已過帳"));
        var rows = (await ByRemark("prod-workorder", StockDocScenario.MaterialWorkorderRemark)).Details!["prod-wo-material"];
        rows.Should().HaveCount(6);
        decimal? N(DynamicRecordResponse r, string key) => r.Values.TryGetValue(key, out var v) && v is { ValueKind: JsonValueKind.Number } e ? e.GetDecimal() : null;
        var (issued, reserved, shortQty) = (await fx.Key("prod-wo-material", "已領量"), await fx.Key("prod-wo-material", "已預留"), await fx.Key("prod-wo-material", "缺量"));
        N(rows[1], issued).Should().Be(24m);
        N(rows[5], shortQty).Should().BeGreaterThan(0m, "法蘭墊片可用量不夠，部分預留");
        (N(rows[5], reserved) ?? 0).Should().BeLessThan(6m, "預留不到的部分沒有記帳");
    }

    /// <summary>s4p3 §16 失敗分支：工令還有沒取消的領料單（草稿），取消工令被擋、訊息列出單號。</summary>
    [Fact]
    public async Task Demo_Materials_CancelBlockedByDraftIssue()
    {
        fx.Generated();
        var wo = await ByRemark("prod-workorder", StockDocScenario.MaterialWorkorderRemark);
        var draft = await ByRemark("inv-issue", StockDocScenario.MaterialDraftRemark);
        var no = DemoGeneratedFixture.Text(draft, await fx.Key("inv-issue", "領退料單號"));
        var (status, cancelled) = (await fx.Key("prod-workorder", "狀態"), await fx.Opt("prod-workorder", "狀態", "已取消"));
        foreach (var (user, sees) in new[] { ("planner01", false), ("admin", true) })
        {
            // 每個人各用一份：前一次被擋下的修改還留在同一個 host 的追蹤裡，再送會變成版本過期
            await using var host = await DemoSnapshot.CreateHostAsync();
            using var _ = ActingScope.Begin(user);
            var result = await host.Send(new UpdateRecordRequest(wo.Id, new() { [status] = JsonSerializer.SerializeToElement(cancelled) }, wo.RowVersion));
            result.IsConflict.Should().BeTrue();
            result.MessageKey.Should().Be("TraceDownstreamExists");
            // 生管看不到領退料單：只說有幾筆看不到的下游單據，不顯示單號
            (result.Message?.Contains(no!) == true).Should().Be(sees, $"{user}：{result.Message}");
        }
    }
}
