using DynamicModules.Application.Common.Time;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>簽核的站內通知（設計 §12）：同一個交易內寫入，只帶標題快照與連結；通知節點例外，另帶 DataJson（流程圖設計 §12.5）。</summary>
public sealed class ApprovalNotifier(
    INotificationRepository notifications, IBusinessTime time, IModuleRepository modules, IApprovalInstanceRepository instances)
{
    public const string SourceType = "approval";

    /// <summary>只會發給待簽任務負責人的種類。</summary>
    private static readonly string[] PendingKinds =
    [
        NotificationKinds.ApprovalPending, NotificationKinds.ApprovalTransferred, NotificationKinds.ApprovalAddSigned, NotificationKinds.ApprovalOverdue
    ];

    private readonly Dictionary<long, string?> _moduleKeys = [];   // 同一個請求內同一模組只查一次

    /// <summary>去重；exceptUserId（這次動作的人）不通知。title 省略時用實例的標題快照；withLink 為 false 時不帶連結（收件人已無讀取權）。</summary>
    public async Task NotifyAsync(string kind, ApprovalInstance inst, IEnumerable<string> userIds, string? exceptUserId, CancellationToken ct,
        string? title = null, bool withLink = true)
    {
        var recipients = userIds.Where(u => u != exceptUserId).Distinct(StringComparer.Ordinal).ToList();
        if (recipients.Count == 0) return;
        if (!_moduleKeys.TryGetValue(inst.ModuleId, out var moduleKey))
            _moduleKeys[inst.ModuleId] = moduleKey = (await modules.GetByIdAsync(inst.ModuleId, includeChildren: false, ct))?.Key;
        foreach (var userId in recipients)
            notifications.Add(new Notification
            {
                UserId = userId, Kind = kind, TitleSnapshot = title ?? inst.TitleSnapshot, Link = withLink ? $"/dynamic/{moduleKey}/{inst.RecordId}" : "",
                SourceType = SourceType, SourceId = inst.Id, CreatedTime = time.Now
            });
    }

    /// <summary>
    /// 收回待簽通知（#193）：這個實例裡已經沒有 open 任務的人，他還沒讀的待簽類通知標為已讀；結果與知會類不動。
    /// 同一人在別的關卡還有 open 任務就全部保留（通知只記到實例，分不出是哪一關）。
    /// approvalReturned 同時是上一關的待簽與給發起人的結果，發起人那份一律保留。
    /// 任務的狀態變更必須先寫進資料庫（呼叫端先 CommitAsync）。
    /// </summary>
    public async Task RetractPendingAsync(ApprovalInstance inst, CancellationToken ct)
    {
        var holders = (await instances.ListTasksAsync(inst.Id, ct)).Where(t => t.Status == ApprovalTaskStatus.Open)
            .Select(t => t.AssigneeUserId).Distinct(StringComparer.Ordinal).ToList();
        await notifications.MarkReadBySourceAsync(SourceType, inst.Id, PendingKinds, holders, time.Now, ct);
        await notifications.MarkReadBySourceAsync(SourceType, inst.Id, [NotificationKinds.ApprovalReturned],
            [.. holders, inst.InitiatorUserId], time.Now, ct);
    }

    /// <summary>
    /// 通知節點：每人一列 approvalNotify，標題快照、連結、DataJson 都已由 <see cref="ApprovalNotifyComposer"/> 依收件人遮蔽。
    /// 不經 <see cref="NotifyAsync"/> 的排除邏輯：觸發這次推進的人在收件人裡照收（U10）。
    /// </summary>
    public void NotifyPrepared(ApprovalInstance inst, IEnumerable<NotifyMessage> messages)
    {
        foreach (var m in messages)
            notifications.Add(new Notification
            {
                UserId = m.UserId, Kind = NotificationKinds.ApprovalNotify, TitleSnapshot = m.TitleSnapshot, Link = m.Link, DataJson = m.DataJson,
                SourceType = SourceType, SourceId = inst.Id, CreatedTime = time.Now
            });
    }
}
