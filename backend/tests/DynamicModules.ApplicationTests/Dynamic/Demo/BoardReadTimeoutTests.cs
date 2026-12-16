using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Dynamic.ViewService.Board;
using DynamicModules.Application.Dynamic.ViewService.Data;
using DynamicModules.Application.Dynamic.ViewService.Queries.GetViews;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>
/// 看板的一致讀取快照逾時（<see cref="RecordReadTimeoutException"/>，#504）：回 400 加 <c>sqlTimeout</c> 和「請加條件縮小範圍」，
/// 與報表快照逾時同一個代碼，不是一般 500；請求取消則照常丟 <see cref="OperationCanceledException"/>。
/// </summary>
[Collection(DemoGeneratedCollection.Name)]
public class BoardReadTimeoutTests(DemoGeneratedFixture fx)
{
    private const string Opportunity = "crm-opportunity";

    private sealed class ThrowingSnapshot(Exception error) : IRecordReadSnapshot
    {
        public Task<T> RunAsync<T>(Func<Task<T>> body, CancellationToken ct) => throw error;
    }

    private async Task<(BoardPlanner Planner, long ViewId)> ArrangeAsync(Exception error)
    {
        fx.Generated();
        var views = (List<ViewResponse>)(await fx.As("manager01", new GetViewsRequest(Opportunity))).Data!;
        var view = views.First(v => v.Display == ViewDisplay.Board);
        return (ActivatorUtilities.CreateInstance<BoardPlanner>(fx.Host.Services, new ThrowingSnapshot(error)), view.Id);
    }

    private GetBoardHandler FirstScreen(BoardPlanner planner) =>
        new(planner, fx.Host.Services.GetRequiredService<IMessageCatalog>(), fx.Host.Services.GetRequiredService<RequestLocale>());

    [Fact]
    public async Task FirstScreen_SnapshotTimeout_IsASqlTimeoutErrorNotAnException()
    {
        var (planner, viewId) = await ArrangeAsync(new RecordReadTimeoutException(new TimeoutException()));
        using var _ = ActingScope.Begin("manager01");

        var r = await FirstScreen(planner).Handle(new GetBoardRequest(Opportunity, viewId, null, null, null, null), CancellationToken.None);

        r.IsSuccess.Should().BeFalse();
        r.IsInvalid.Should().BeTrue();
        r.Code.Should().Be("sqlTimeout");
        r.Message.Should().BeNull();
        r.Errors.Should().ContainKey("filter").WhoseValue.Should().ContainSingle().Which.Should().Be("看板讀取逾時，請加上條件縮小範圍");
    }

    [Fact]
    public async Task ColumnPage_SnapshotTimeout_IsASqlTimeoutError()
    {
        var (planner, viewId) = await ArrangeAsync(new RecordReadTimeoutException(new TimeoutException()));
        using var _ = ActingScope.Begin("manager01");
        var column = (await FirstColumnKeyAsync(viewId));

        var r = await new GetBoardColumnPageHandler(planner).Handle(
            new GetBoardColumnPageRequest(Opportunity, column, null, viewId, null, null, null, null), CancellationToken.None);

        r.IsInvalid.Should().BeTrue();
        r.Code.Should().Be("sqlTimeout");
    }

    [Fact]
    public async Task FirstScreen_RequestCancelled_StaysAnOperationCanceledException()
    {
        var (planner, viewId) = await ArrangeAsync(new OperationCanceledException());
        using var _ = ActingScope.Begin("manager01");

        var act = () => FirstScreen(planner).Handle(new GetBoardRequest(Opportunity, viewId, null, null, null, null), CancellationToken.None);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    private async Task<string> FirstColumnKeyAsync(long viewId)
    {
        var r = await fx.As("manager01", new GetBoardRequest(Opportunity, viewId, null, null, null, null));
        return ((BoardResponse)r.Data!).Columns.First().Key;
    }
}
