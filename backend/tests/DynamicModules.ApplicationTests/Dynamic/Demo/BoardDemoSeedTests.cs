using System.Text.Json;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Scenarios;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.ViewService.Board;
using DynamicModules.Application.Dynamic.ViewService.Data;
using DynamicModules.Application.Dynamic.ViewService.Queries.GetViews;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// 記錄看板 v1 的 Demo（階段 5 設計 §6.9）：業務主管在「商機依階段」把需求確認拖到提案報價；
/// 業務自己能把議價拖到成交（14c 改回）；失敗分支：拖到「失敗」要補失敗原因、採購人員拖採購單到要簽核的「已確認」
/// 和只開放主管的「已取消」都是灰的。
/// 只讀看板與送會被擋的修改，不改共用 fixture 的資料。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class BoardDemoSeedTests(DemoGeneratedFixture fx)
{
    private const string Opportunity = "crm-opportunity", Po = "pur-po";

    private async Task<BoardResponse> Board(string module, string viewName, string user)
    {
        var views = (List<ViewResponse>)(await fx.As(user, new GetViewsRequest(module))).Data!;
        var view = views.Single(v => v.Name.Resolve("zh-TW") == viewName);
        view.Display.Should().Be(ViewDisplay.Board);
        view.Shared.Should().BeTrue();
        var r = await fx.As(user, new GetBoardRequest(module, view.Id, null, null, null, null));
        r.IsSuccess.Should().BeTrue(r.Message);
        return (BoardResponse)r.Data!;
    }

    private static BoardTransition Transition(BoardResponse b, string from, string to) => b.Transitions!.Single(t => t.From == from && t.To == to);

    [Fact]
    public async Task Demo_OpportunityBoard_ManagerCanMoveQualificationToProposal()
    {
        fx.Generated();
        var board = await Board(Opportunity, "商機依階段", "manager01");
        var qualification = await fx.Opt(Opportunity, "階段", "需求確認");
        var proposal = await fx.Opt(Opportunity, "階段", "提案報價");
        board.CanEdit.Should().BeTrue();
        board.Columns.Single(c => c.Key == qualification).Cards.Should().Contain(c => c.CanMove, "需求確認欄有能拖的商機");
        Transition(board, qualification, proposal).Droppable.Should().BeTrue();
        Transition(board, await fx.Opt(Opportunity, "階段", "議價"), await fx.Opt(Opportunity, "階段", "成交")).Droppable.Should().BeTrue();
    }

    [Fact]
    public async Task Demo_OpportunityBoard_SalesRepCanDropIntoWon()
    {
        fx.Generated();
        var board = await Board(Opportunity, "商機依階段", "sales01");
        Transition(board, await fx.Opt(Opportunity, "階段", "議價"), await fx.Opt(Opportunity, "階段", "成交")).Droppable.Should().BeTrue();
    }

    [Fact]
    public async Task Demo_OpportunityLost_NeedsLossReason_SoTheBoardOpensTheForm()
    {
        fx.Generated();
        var stage = await fx.Key(Opportunity, "階段");
        var reason = await fx.Key(Opportunity, "失敗原因");
        var negotiation = await fx.Opt(Opportunity, "階段", "議價");
        var lost = await fx.Opt(Opportunity, "階段", "失敗");
        var records = await fx.Records(Opportunity, "sales01");

        // 劇本裡失敗的商機都有填原因
        records.Where(r => DemoGeneratedFixture.Text(r, stage) == lost).Should().NotBeEmpty()
            .And.OnlyContain(r => DemoGeneratedFixture.Text(r, reason) == CrmScenario.LostReason);

        // 看板只送階段：錯誤落在失敗原因上（不是階段），前端據此開表單對話框
        var target = records.First(r => DemoGeneratedFixture.Text(r, stage) == negotiation);
        var result = await fx.As("sales01", new UpdateRecordRequest(target.Id,
            new Dictionary<string, JsonElement?> { [stage] = JsonSerializer.SerializeToElement(lost) }, target.RowVersion));
        result.IsSuccess.Should().BeFalse();
        result.Errors.Keys.Should().Contain(reason).And.NotContain(stage);
    }

    [Fact]
    public async Task Demo_PurchaseBoard_ConfirmNeedsApproval()
    {
        fx.Generated();
        var board = await Board(Po, DemoShowcase.PurchaseBoardName, "buyer01");
        var draft = await fx.Opt(Po, "狀態", "草稿");
        var confirmed = await fx.Opt(Po, "狀態", "已確認");
        var t = Transition(board, draft, confirmed);
        t.Droppable.Should().BeFalse();
        t.Reason.Should().Be(BoardReasons.NeedsApproval);
        board.Columns.Single(c => c.Key == draft).Total.Should().BeGreaterThan(0, "草稿欄要有採購單可以拖");

        // 標灰和後端一致：沒有符合的簽核流程時（noMatch: direct）也只在送簽時直接轉，一般寫入照樣擋下
        var status = await fx.Key(Po, "狀態");
        var target = (await fx.Records(Po, "buyer01")).First(r => DemoGeneratedFixture.Text(r, status) == draft);
        var result = await fx.As("buyer01", new UpdateRecordRequest(target.Id,
            new Dictionary<string, JsonElement?> { [status] = JsonSerializer.SerializeToElement(confirmed) }, target.RowVersion));
        result.IsSuccess.Should().BeFalse();
        result.Errors.Keys.Should().Contain(status);
    }

    [Fact]
    public async Task Demo_PurchaseBoard_BuyerCannotCancel()
    {
        fx.Generated();
        var board = await Board(Po, DemoShowcase.PurchaseBoardName, "buyer01");
        var t = Transition(board, await fx.Opt(Po, "狀態", "草稿"), await fx.Opt(Po, "狀態", "已取消"));
        t.Droppable.Should().BeFalse();
        t.Reason.Should().Be(BoardReasons.NotPermitted);
    }
}
