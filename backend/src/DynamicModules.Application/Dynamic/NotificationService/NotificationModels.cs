using System.Text.Json;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Application.Dynamic.NotificationService;

/// <summary>
/// 一則通知。維運兩個種類（<c>opsIncident</c>、<c>opsRulePaused</c>）另帶標題代碼與白名單參數，鈴鐺依語系組字（維運設計 §17.2.5）；
/// <see cref="Title"/> 是寫入時的繁中快照，只當前端沒有組字程式時的退路。
/// 通知節點（<c>approvalNotify</c>）的 <see cref="Data"/> 是解析後重組的白名單結構（不原樣轉發 DataJson），格式不對就是 null、前端退回 Title。
/// 變更需確認（<c>integrationAmendNotice</c>，s2f 設計 §6.3）與外部資料來源失敗（<c>dataFeedFailed</c>，tx1a §7.3）的 <see cref="Lines"/> 是 DataJson 的 <c>lines</c> 字串陣列（寫入時已組好的文字）。
/// 其他種類的 <c>DataJson</c> 不輸出。
/// </summary>
public sealed record NotificationResponse(long Id, string Kind, string Title, string Link, bool Read, DateTime CreatedTime,
    string? TitleKey = null, IReadOnlyDictionary<string, object>? TitleParams = null, ApprovalNotifyData? Data = null,
    IReadOnlyList<string>? Lines = null)
{
    public static NotificationResponse From(Notification n)
    {
        var (key, p) = n.Kind is NotificationKinds.OpsIncident or NotificationKinds.OpsRulePaused or NotificationKinds.OpsUpdateAvailable
            or NotificationKinds.OpsTelemetryNotice ? OpsTitle(n.DataJson) : (null, null);
        var data = n.Kind == NotificationKinds.ApprovalNotify ? ApprovalNotifyData.Parse(n.DataJson) : null;
        var lines = n.Kind is NotificationKinds.IntegrationAmendNotice or NotificationKinds.DataFeedFailed or NotificationKinds.PlanRunFailed ? LinesOf(n.DataJson) : null;
        return new(n.Id, n.Kind, n.TitleSnapshot, n.Link, n.ReadTime is not null, n.CreatedTime, key, p, data, lines);
    }

    /// <summary>讀 <c>{ lines: string[] }</c>，只取字串元素；格式不對就當沒有（鈴鐺只顯示標題）。</summary>
    private static IReadOnlyList<string>? LinesOf(string? json)
    {
        if (string.IsNullOrEmpty(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("lines", out var a) && a.ValueKind == JsonValueKind.Array
                ? a.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!).ToList()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>讀 <c>{ titleKey, params }</c>：數字回 long、其他回字串；格式不對就當沒有（退回快照）。</summary>
    private static (string?, IReadOnlyDictionary<string, object>?) OpsTitle(string? json)
    {
        if (string.IsNullOrEmpty(json)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("titleKey", out var k) || k.ValueKind != JsonValueKind.String)
                return (null, null);
            var p = new Dictionary<string, object>(StringComparer.Ordinal);
            if (root.TryGetProperty("params", out var ps) && ps.ValueKind == JsonValueKind.Object)
                foreach (var e in ps.EnumerateObject())
                    p[e.Name] = e.Value.ValueKind == JsonValueKind.Number && e.Value.TryGetInt64(out var l) ? l : e.Value.ToString();
            return (k.GetString(), p);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }
}

public sealed record NotificationListResponse(IReadOnlyList<NotificationResponse> Items, int UnreadCount);

public static class NotificationMessages
{
    public const string NotFound = "找不到通知";
}

public static class NotificationRules
{
    public const int MaxTake = 100;
}

/// <summary>
/// 讀通知時補提醒的來源（核心沒有背景服務，設計 §6.2）。每種來源一個實作，各自記「今天已提醒」，同一種提醒一天最多一則。
/// </summary>
public interface INotificationReminderSource
{
    /// <summary>唯讀：這個人今天有沒有該補的提醒。</summary>
    Task<bool> AnyDueAsync(string userId, DateOnly today, CancellationToken ct);

    /// <summary>交易內：再判斷一次，補寫提醒並記下已提醒；不提交。</summary>
    Task AddDueAsync(string userId, DateOnly today, CancellationToken ct);
}
