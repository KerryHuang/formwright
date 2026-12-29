using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.PlanService;

/// <summary>
/// 計畫排程的兩種站內通知（s4p 設計 §8.2 第 7 點、§8.5）：執行失敗通知執行身分與系統管理員，內容變更只通知系統管理員（設定頁只有他們開得了）。
/// 只發給啟用中的使用者；文字用系統預設語系組好。存檔由呼叫端負責，和觸發它的寫入同一個交易。
/// </summary>
public sealed class PlanNotifier(
    INotificationRepository notifications, IPermissionRepository permissions, IMessageCatalog messages, RequestLocale locale, IBusinessTime time)
{
    public const string SettingsLink = "/system/plans";
    private const string SourceType = "plan";

    public async Task FailedAsync(I18nText plan, MessageRef reason, string runAsUserId, Module? logModule, long? runId, CancellationToken ct)
    {
        var lc = locale.SystemDefault;
        var why = reason.Resolve(messages, lc);
        var link = runId is { } id && logModule is not null ? $"/dynamic/{logModule.Key}/{id}" : SettingsLink;
        var title = messages.Get(lc, MessageText.PlanRunFailedNotice, plan.Resolve(lc), why);
        await AddAsync(u => u.IsSystemAdmin || u.UserId == runAsUserId, NotificationKinds.PlanRunFailed, title, link, runId, [why], ct);
    }

    public Task ChangedAsync(I18nText plan, CancellationToken ct) =>
        AddAsync(u => u.IsSystemAdmin, NotificationKinds.PlanChanged, messages.Get(locale.SystemDefault, MessageText.PlanChangedNotice, plan.Resolve(locale.SystemDefault)), SettingsLink, null, null, ct);

    private async Task AddAsync(Func<AppUser, bool> to, string kind, string title, string link, long? sourceId, string[]? lines, CancellationToken ct)
    {
        foreach (var u in (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive && to(u)).OrderBy(u => u.UserId, StringComparer.Ordinal))
            notifications.Add(new Notification
            {
                UserId = u.UserId, Kind = kind, TitleSnapshot = title, Link = link, SourceType = SourceType, SourceId = sourceId,
                DataJson = lines is null ? null : JsonSerializer.Serialize(new Dictionary<string, object?> { ["lines"] = lines }), CreatedTime = time.Now,
            });
    }
}
