using System.Globalization;
using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.NotificationService;

/// <summary>通知指向的目標：<c>task</c>（任務 id）或 <c>record</c>（記錄 id 加模組代碼）。只由通知連結解析：沒有連結代表收件人看不到，不另外反查。</summary>
public sealed partial record NotificationTarget(string Type, long Id, string? ModuleKey = null)
{
    public const string Task = "task", Record = "record";

    public static NotificationTarget? Parse(string link)
    {
        if (TaskLink().Match(link) is { Success: true } t && long.TryParse(t.Groups[1].Value, CultureInfo.InvariantCulture, out var taskId))
            return new(Task, taskId);
        if (RecordLink().Match(link) is { Success: true } r && long.TryParse(r.Groups[2].Value, CultureInfo.InvariantCulture, out var recordId))
            return new(Record, recordId, r.Groups[1].Value);
        return null;
    }

    [GeneratedRegex(@"^/tasks\?open=([0-9]+)$")]
    private static partial Regex TaskLink();

    [GeneratedRegex(@"^/dynamic/([^/?#]+)/([0-9]+)$")]
    private static partial Regex RecordLink();
}

/// <summary>AI 看到的一則通知（#82 設計 D-01～D-03）：不含連結字串與 <c>DataJson</c>。</summary>
public sealed record NotificationSummary(long Id, string Kind, DateTime CreatedTime, bool Read, string Title, NotificationTarget? Target);

public sealed record NotificationState(long Id, bool Read);

public sealed record NotificationsReadResult(int Marked, int AlreadyRead, int UnreadCount);

public class GetNotificationPageHandler(
    INotificationRepository notifications, NotificationUpkeepProbe probe, ICurrentUser user, IRequestChannel channel,
    IApprovalInstanceRepository approvals, IModuleRepository modules)
    : IRequestHandler<GetNotificationPageRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetNotificationPageRequest request, CancellationToken ct)
    {
        var (rows, total) = await notifications.PageOwnAsync(user.UserId, NotificationKinds.AiVisible, await probe.CutoffAsync(ct),
            request.UnreadOnly, request.Page, request.PageSize, ct);
        var blanked = await BlankedAsync(rows, ct);
        var items = rows.Select(n => new NotificationSummary(n.Id, n.Kind, n.CreatedTime, n.ReadTime is not null,
            blanked.Contains(n.Id) ? "" : n.TitleSnapshot, NotificationTarget.Parse(n.Link))).ToList();
        return ServiceResult.Success(new PagedResponse<NotificationSummary>(items, total, request.Page, request.PageSize));
    }

    /// <summary>
    /// 簽核類通知裡標題不能給 AI 的那幾則（設計 D-03）：標題是記錄標題快照，沿用簽核標題快照的遮罩（<see cref="ApprovalViews.AiBlanksTitle"/>，
    /// 判斷不出模組也遮）。簽核異常通知的來源 id 可能是已回滾、之後被別的實例用掉的 id，模組只認連結。
    /// </summary>
    private async Task<IReadOnlySet<long>> BlankedAsync(IReadOnlyList<Notification> rows, CancellationToken ct)
    {
        var approvalRows = rows.Where(n => NotificationKinds.Approval.Contains(n.Kind)).ToList();
        if (approvalRows.Count == 0) return new HashSet<long>();
        var instanceIds = approvalRows
            .Where(n => n.Kind != NotificationKinds.ApprovalAdminAlert && n.SourceType == ApprovalNotifier.SourceType && n.SourceId is not null)
            .Select(n => n.SourceId!.Value).Distinct().ToList();
        var moduleIds = (await approvals.ListInstancesAsync(instanceIds, ct)).ToDictionary(i => i.Id, i => i.ModuleId);

        var byId = new Dictionary<long, Module?>();
        var byKey = new Dictionary<string, Module?>(StringComparer.Ordinal);
        async Task<Module?> ModuleOf(Notification n)
        {
            if (n.Kind == NotificationKinds.ApprovalAdminAlert)
            {
                if (NotificationTarget.Parse(n.Link)?.ModuleKey is not { } key) return null;
                if (!byKey.TryGetValue(key, out var found)) byKey[key] = found = await modules.GetByKeyAsync(key, includeChildren: true, ct);
                return found;
            }
            if (n.SourceType != ApprovalNotifier.SourceType || n.SourceId is not { } source || !moduleIds.TryGetValue(source, out var id)) return null;
            if (!byId.TryGetValue(id, out var module)) byId[id] = module = await modules.GetByIdAsync(id, includeChildren: true, ct);
            return module;
        }

        var blanked = new HashSet<long>();
        foreach (var n in approvalRows)
            if (ApprovalViews.AiBlanksTitle(channel, await ModuleOf(n))) blanked.Add(n.Id);
        return blanked;
    }
}

public class GetNotificationStatesHandler(INotificationRepository notifications, NotificationUpkeepProbe probe, ICurrentUser user)
    : IRequestHandler<GetNotificationStatesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(GetNotificationStatesRequest request, CancellationToken ct)
    {
        var rows = await notifications.ListOwnByIdsAsync(user.UserId, request.Ids, NotificationKinds.AiVisible, await probe.CutoffAsync(ct), ct);
        return rows.Count != request.Ids.Count
            ? ServiceResult.NotFound(MessageRef.Of(MessageText.NotificationNotFound))
            : ServiceResult.Success(rows.Select(n => new NotificationState(n.Id, n.ReadTime is not null)).ToList());
    }
}

public class MarkNotificationsReadHandler(INotificationRepository notifications, NotificationUpkeepProbe probe, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<MarkNotificationsReadRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(MarkNotificationsReadRequest request, CancellationToken ct)
    {
        var since = await probe.CutoffAsync(ct);
        var rows = await notifications.ListOwnByIdsAsync(user.UserId, request.Ids, NotificationKinds.AiVisible, since, ct);
        // 不存在、別人的、看不到的種類、超過保留天數：同一個回應，整批不寫（設計 D-07）
        if (rows.Count != request.Ids.Count) return ServiceResult.NotFound(MessageRef.Of(MessageText.NotificationNotFound));
        var marked = await notifications.MarkReadByIdsAsync(user.UserId, request.Ids, time.Now, ct);
        // 標到的比檢查當下的未讀少：可能在別處讀掉了（算已讀），也可能剛被刪掉（照找不到處理，整筆回滾）
        if (marked < rows.Count(n => n.ReadTime is null)
            && (await notifications.ListOwnByIdsAsync(user.UserId, request.Ids, NotificationKinds.AiVisible, since, ct)).Count != rows.Count)
            return ServiceResult.NotFound(MessageRef.Of(MessageText.NotificationNotFound));
        var unread = await notifications.CountOwnUnreadAsync(user.UserId, NotificationKinds.AiVisible, since, ct);
        return ServiceResult.Success(new NotificationsReadResult(marked, rows.Count - marked, unread));
    }
}
