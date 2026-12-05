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
}
