using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using MediatR;

namespace DynamicModules.Application.Dynamic.ViewService.Board;

/// <summary>看板第一屏：每欄第一頁（階段 5 設計 §6.5）。</summary>
public record GetBoardRequest(
    string ModuleKey, long? ViewId, JsonElement? Config, JsonElement? Filter, List<ViewSort>? Sort, string? Q, bool MineOnly = false, string? Approval = null)
    : IRequest<ServiceResult>;

/// <summary>
/// 某一欄的下一頁；After 是上一次回應的 next 游標。來源與第一屏相同（重新算欄，欄鍵不在了回 404）；
/// 欄裡的資料在上一頁之後變了就回這一欄的第一頁並標 Reset。
/// </summary>
public record GetBoardColumnPageRequest(
    string ModuleKey, string Column, string? After, long? ViewId, JsonElement? Config, JsonElement? Filter, List<ViewSort>? Sort, string? Q,
    bool MineOnly = false, string? Approval = null)
    : IRequest<ServiceResult>;

/// <summary>讀取快照逾時（<see cref="RecordReadTimeoutException"/>）的使用者可處理錯誤：400 加 <c>sqlTimeout</c>，和報表快照逾時同一個代碼，提示加條件縮小範圍。</summary>
internal static class BoardTimeout
{
    public static ServiceResult Failure() => ServiceResult.Invalid("filter", MessageRef.Of(MessageText.BoardReadTimeout), ReportSqlOutcome.TimeoutReason);
}

public class GetBoardHandler(BoardPlanner planner, Common.Localization.IMessageCatalog messages, RequestLocale locale)
    : IRequestHandler<GetBoardRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetBoardRequest request, CancellationToken ct)
    {
        var (plan, failure) = await planner.PlanAsync(
            new BoardSource(request.ModuleKey, request.ViewId, request.Config, request.Filter, request.Sort, request.Q, request.MineOnly, request.Approval), ct);
        if (plan is null) return failure!;
        var columns = new List<BoardColumn>();
        foreach (var c in plan.Columns)
        {
            // 欄的總數用讀卡片時同一個快照裡的筆數，和 next 一致（建 plan 時的計數可能已經過時）
            (IReadOnlyList<BoardCard> Cards, string? Next, bool Reset, int Total) page;
            try { page = await planner.CardsAsync(plan, c, 1, null, ct); }
            catch (RecordReadTimeoutException) { return BoardTimeout.Failure(); }
            var (cards, next, _, total) = page;
            columns.Add(new BoardColumn(c.Key, c.Kind, c.Title, c.TitleState, c.Color, c.Value, c.Inactive, total, cards, next,
                c.Droppable, c.Reason, c.Message));
        }
        var truncatedMessage = plan.Truncated ? messages.Get(locale.Current, MessageText.BoardColumnsTruncated, plan.MaxColumns) : null;
        var fields = plan.Module.Blocks.SelectMany(b => b.Fields).Where(f => plan.Perms.CanSee(f) && f.Status == Domain.Entities.Dynamic.FieldStatus.Active)
            .Select(f => f.Id).ToHashSet();
        return ServiceResult.Success(new BoardResponse(plan.GroupBy.Id, plan.GroupBy.Key, plan.Config.Cards.Where(fields.Contains).ToList(),
            plan.Config.ColorBy is { } color && fields.Contains(color) ? color : null, columns, plan.Transitions, plan.Truncated, truncatedMessage,
            plan.PageSize, plan.CanEdit));
    }
}

public class GetBoardColumnPageHandler(BoardPlanner planner) : IRequestHandler<GetBoardColumnPageRequest, ServiceResult>
{
    public const string CursorInvalid = "游標格式不正確";
    public const string ColumnNotFound = "看板沒有這一欄";

    public async Task<ServiceResult> Handle(GetBoardColumnPageRequest request, CancellationToken ct)
    {
        if (BoardPlanner.ParseCursor(request.After) is not { } cursor) return ServiceResult.Invalid("after", CursorInvalid);
        var (plan, failure) = await planner.PlanAsync(
            new BoardSource(request.ModuleKey, request.ViewId, request.Config, request.Filter, request.Sort, request.Q, request.MineOnly, request.Approval), ct);
        if (plan is null) return failure!;
        if (plan.Columns.FirstOrDefault(c => c.Key == request.Column) is not { } column) return ServiceResult.NotFound(ColumnNotFound);
        (IReadOnlyList<BoardCard> Cards, string? Next, bool Reset, int Total) page;
        try { page = await planner.CardsAsync(plan, column, cursor.Page, cursor.Version, ct); }
        catch (RecordReadTimeoutException) { return BoardTimeout.Failure(); }
        var (cards, next, reset, total) = page;
        return ServiceResult.Success(new BoardColumnPage(column.Key, total, cards, next, reset));
    }
}
