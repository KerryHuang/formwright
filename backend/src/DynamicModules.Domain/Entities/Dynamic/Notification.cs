namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>站內通知（平台共用）：只帶標題快照與站內連結，不帶欄位值。SourceType／SourceId 指回來源（例如 task）。</summary>
public class Notification
{
    public long Id { get; set; }
    public string UserId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string TitleSnapshot { get; set; } = "";
    public string Link { get; set; } = "";
    public string? SourceType { get; set; }
    public long? SourceId { get; set; }
    /// <summary>通知節點逐人遮蔽後的內容等結構化資料（流程圖設計 §7.6）；其他種類為 null。</summary>
    public string? DataJson { get; set; }
    public DateTime? ReadTime { get; set; }
    public DateTime CreatedTime { get; set; }
}

public static class NotificationKinds
{
    public const string TaskAssigned = "taskAssigned";
    public const string TaskMentioned = "taskMentioned";
    public const string TaskCommented = "taskCommented";
    public const string TaskDueSoon = "taskDueSoon";
    public const string TaskOverdue = "taskOverdue";
    public const string TaskCompleted = "taskCompleted";
    public const string TaskCancelled = "taskCancelled";
    public const string TaskSubtasksDone = "taskSubtasksDone";
    public const string ApprovalPending = "approvalPending";
    public const string ApprovalTransferred = "approvalTransferred";
    public const string ApprovalAddSigned = "approvalAddSigned";
    public const string ApprovalRejected = "approvalRejected";
    public const string ApprovalReturned = "approvalReturned";
    public const string ApprovalApproved = "approvalApproved";
    public const string ApprovalWithdrawn = "approvalWithdrawn";
    public const string ApprovalCancelled = "approvalCancelled";
    public const string ApprovalReassignedAway = "approvalReassignedAway";
    public const string ApprovalRerouted = "approvalRerouted";
    public const string ApprovalOverdue = "approvalOverdue";
    public const string ApprovalAdminAlert = "approvalAdminAlert";
    /// <summary>流程圖的通知節點（流程圖設計 §12.5）：DataJson 帶範本與逐人遮蔽後的佔位符值，前端依讀者語系組字。</summary>
    public const string ApprovalNotify = "approvalNotify";
    /// <summary>維運事件（維運設計 §17.2.5）：DataJson 帶 titleKey、params、incidentId。</summary>
    public const string OpsIncident = "opsIncident";
    /// <summary>任務規則被自動暫停（o2d 寫入）。</summary>
    public const string OpsRulePaused = "opsRulePaused";
    /// <summary>有新版本（O3 設計 §8.3）：DataJson 帶 titleKey <c>ops.title.updateAvailable</c>、params version、security；每個版本只發一次。</summary>
    public const string OpsUpdateAvailable = "opsUpdateAvailable";
    /// <summary>升級上來的安裝第一次送匿名回報前的說明（O3 設計 §7.1）：DataJson 帶 titleKey <c>ops.title.telemetryNotice</c>、params hours。</summary>
    public const string OpsTelemetryNotice = "opsTelemetryNotice";
    /// <summary>變更再確認後不能自動調整的下游（s2f 設計 §6.3）：DataJson 帶 <c>lines</c>（每筆一行，最多 20 行加總數句）。</summary>
    public const string IntegrationAmendNotice = "integrationAmendNotice";
    /// <summary>外部資料來源連續失敗（tx1a §7.3）：DataJson 同 <see cref="IntegrationAmendNotice"/> 帶 <c>lines</c>（失敗原因一行）。</summary>
    public const string DataFeedFailed = "dataFeedFailed";
    /// <summary>計畫的排程執行失敗（s4p4 K-07）：DataJson 帶 <c>lines</c>（失敗原因一行，只有允許清單內的訊息）。</summary>
    public const string PlanRunFailed = "planRunFailed";
    /// <summary>計畫內容變更，排程已自動關閉（s4p4，U-35）。</summary>
    public const string PlanChanged = "planChanged";

    /// <summary>
    /// 簽核類種類：<c>TitleSnapshot</c> 是記錄標題快照（寫死清單：安全）。
    /// </summary>
    public static IReadOnlyList<string> Approval { get; } =
    [
        ApprovalPending, ApprovalTransferred, ApprovalAddSigned, ApprovalRejected, ApprovalReturned, ApprovalApproved, ApprovalWithdrawn,
        ApprovalCancelled, ApprovalReassignedAway, ApprovalRerouted, ApprovalOverdue, ApprovalAdminAlert, ApprovalNotify,
    ];

    /// <summary>
    /// AI 通知工具看得到、標得到的種類（#82 設計 D-04；寫死清單：安全）：任務類與簽核類。維運類屬 <c>ops.read</c> 範圍（尚未開放）；
    /// 新增的種類不列進來就看不到（fail closed）。
    /// </summary>
    public static IReadOnlyList<string> AiVisible { get; } =
    [
        TaskAssigned, TaskMentioned, TaskCommented, TaskDueSoon, TaskOverdue, TaskCompleted, TaskCancelled, TaskSubtasksDone, .. Approval,
    ];
}
