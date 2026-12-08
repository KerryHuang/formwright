using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>
/// 外部資料來源連續失敗的通知（tx1a §7.3）：收件人是對目標模組有編輯權的啟用中使用者，依目前的權限即時展開（不寫死群組）。
/// 標題與內文用系統預設語系組好（同 AmendNotifier），內文是失敗原因一行；連結到「匯率自動更新」頁。
/// </summary>
public sealed class DataFeedNotifier(
    INotificationRepository notifications, IPermissionRepository permissions, IMessageCatalog messages, RequestLocale locale, IBusinessTime time,
    IUnitOfWork uow)
{
    public const string Link = "/system/data-feeds";

    public async Task NotifyAsync(Module target, int failures, FeedMessage failure, CancellationToken ct)
    {
        var active = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).Select(u => u.UserId).ToList();
        var inputs = await permissions.LoadInputsBatchAsync(active, target, ct);
        var to = inputs.Where(kv => kv.Value is { } i && PermissionResolver.Resolve(target, i).Can(PermissionAction.Edit))
            .Select(kv => kv.Key).OrderBy(u => u, StringComparer.Ordinal).ToList();
        if (to.Count == 0) return;
        var lc = locale.SystemDefault;
        var title = messages.Get(lc, MessageText.DataFeedFailedTitle, target.NameI18n.Resolve(lc), failures);
        var data = JsonSerializer.Serialize(new Dictionary<string, object?> { ["lines"] = new[] { failure.Resolve(messages, lc) } });
        foreach (var userId in to)
            notifications.Add(new Notification
            {
                UserId = userId, Kind = NotificationKinds.DataFeedFailed, TitleSnapshot = title, Link = Link,
                SourceType = "dataFeed", DataJson = data, CreatedTime = time.Now,
            });
        await uow.CommitAsync(ct);
    }
}
