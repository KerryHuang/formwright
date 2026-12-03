using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.EventService.Amend;

/// <summary>
/// 變更再確認後不能自動調整的下游，通知事件宣告的群組成員（s2f 設計 §6.3「通知」）：每人一則 <see cref="NotificationKinds.IntegrationAmendNotice"/>，
/// 連到來源記錄的變更紀錄分頁。收件人照群組成員即時展開（停用的帳號不收）；文字用系統預設語系（寫進資料的系統文字）。
/// </summary>
public sealed class AmendNotifier(
    INotificationRepository notifications, IPermissionRepository permissions, IPolicyReader policies, LocaleRegistry registry,
    Common.Localization.IMessageCatalog messages, IBusinessTime time)
{
    public const string SourceType = "amendment";

    /// <summary>通知行數上限（超過的接「…共 N 筆」，同追溯清單）。</summary>
    private static int MaxLines => TraceService.TraceMessages.MaxListed;

    /// <param name="lines">每筆一行（已組好的訊息）。</param>
    /// <returns>有人收到。</returns>
    public async Task<bool> NotifyAsync(Module source, Record sourceRecord, int seq, Module target, IReadOnlyList<MessageRef> lines,
        IReadOnlyList<long> groupIds, long amendmentId, CancellationToken ct)
    {
        var groups = groupIds.ToHashSet();
        var active = (await permissions.ListUsersAsync(ct)).Where(u => u.IsActive).Select(u => u.UserId).ToHashSet(StringComparer.Ordinal);
        var to = (await permissions.ListMembershipsAsync(ct)).Where(m => groups.Contains(m.GroupId) && active.Contains(m.UserId))
            .Select(m => m.UserId).Distinct(StringComparer.Ordinal).OrderBy(u => u, StringComparer.Ordinal).ToList();
        if (to.Count == 0) return false;

        var def = await policies.ChoiceAsync(PolicyCatalog.LocaleDefault, null, ct);
        var lc = registry.ContextFor(def, def);
        var title = messages.Get(lc, MessageText.AmendNoticeTitle, sourceRecord.Title ?? sourceRecord.Id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            seq, target.NameI18n.Resolve(lc));
        var texts = lines.Take(MaxLines).Select(l => l.Resolve(messages, lc)).ToList();
        if (lines.Count > MaxLines) texts.Add(messages.Get(lc, MessageText.TraceListMore, lines.Count));
        var data = JsonSerializer.Serialize(new Dictionary<string, object?> { ["lines"] = texts });
        foreach (var userId in to)
            notifications.Add(new Notification
            {
                UserId = userId, Kind = NotificationKinds.IntegrationAmendNotice, TitleSnapshot = title,
                Link = $"/dynamic/{source.Key}/{sourceRecord.Id}#amendments", SourceType = SourceType, SourceId = amendmentId,
                DataJson = data, CreatedTime = time.Now,
            });
        return true;
    }
}
