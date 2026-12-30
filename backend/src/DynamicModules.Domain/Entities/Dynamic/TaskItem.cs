namespace DynamicModules.Domain.Entities.Dynamic;

/// <summary>
/// 平台共用的任務（核心資料表 Dynamic_Task）。ModuleId 與 RecordId 同時有值（記錄任務）或同時為空（個人任務）。
/// 不繼承 AuditableEntity：CreatedBy／ModifiedBy 為 null 代表系統。設計見 docs/superpowers/specs/2026-11-10-task-management-design.md §3。
/// </summary>
public class TaskItem
{
    public long Id { get; set; }
    public string Title { get; set; } = "";
    public string? Description { get; set; }
    public string? AssigneeUserId { get; set; }
    public DateOnly? DueDate { get; set; }
    /// <summary>甘特圖用的開始日（選填，gt1a）；與到期日都有值時不晚於到期日。沒有覆寫旗標：人改開始日不影響規則同步（看板設計 §11.5.2）。</summary>
    public DateOnly? StartDate { get; set; }
    public TaskItemStatus Status { get; set; } = TaskItemStatus.Todo;

    public long? ModuleId { get; set; }
    public long? RecordId { get; set; }
    public string? RecordTitleSnapshot { get; set; }

    public long? RuleId { get; set; }
    public int? RuleOccurrence { get; set; }
    public string? RuleTaskCode { get; set; }
    public bool DueOverridden { get; set; }
    public bool AssigneeOverridden { get; set; }
    public bool CancelledByRule { get; set; }

    /// <summary>子任務才有（只有一層，看板設計 §10）；不建自參照 FK，完整性由刪除流程維持（ST-T7）。</summary>
    public long? ParentTaskId { get; set; }
    /// <summary>因父任務取消而一併取消；父任務恢復時只恢復這些（看板設計 §10.4）。</summary>
    public bool CancelledByParent { get; set; }

    public string? CreatedBy { get; set; }
    public DateTime CreatedTime { get; set; }
    public string? ModifiedBy { get; set; }
    public DateTime? ModifiedTime { get; set; }
    public DateTime? CompletedTime { get; set; }
    public DateOnly? LastDueSoonNotified { get; set; }
    public DateOnly? LastOverdueNotified { get; set; }

    public List<TaskComment> Comments { get; set; } = [];
    public List<TaskParticipant> Participants { get; set; } = [];

    public bool IsOpen => Status is TaskItemStatus.Todo or TaskItemStatus.InProgress;
}

public enum TaskItemStatus { Todo, InProgress, Done, Cancelled }

/// <summary>留言串的一則：人寫的留言（Comment），或系統記錄（System，前端依 SystemEvent＋SystemData 組文字）。</summary>
public class TaskComment
{
    public long Id { get; set; }
    public long TaskId { get; set; }
    public TaskCommentKind Kind { get; set; }
    public string? AuthorUserId { get; set; }
    public string Body { get; set; } = "";
    public string? SystemEvent { get; set; }
    /// <summary>JSON 文字，例如 {"from":…,"to":…}。</summary>
    public string? SystemData { get; set; }
    public DateTime CreatedTime { get; set; }
    public bool Withdrawn { get; set; }
    public string? WithdrawnBy { get; set; }
    public DateTime? WithdrawnTime { get; set; }
    public List<TaskCommentAttachment> Attachments { get; set; } = [];
}

public enum TaskCommentKind { Comment, System }

/// <summary>留言附件；檔案沿用既有附件儲存（IAttachmentStore），StorageKey 是儲存鍵。</summary>
public class TaskCommentAttachment
{
    public long Id { get; set; }
    public long CommentId { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long Size { get; set; }
    public string StorageKey { get; set; } = "";
    public DateTime CreatedTime { get; set; }
}

/// <summary>任務的參與者：決定誰看得到任務、誰收新留言通知。主鍵 (TaskId, UserId, Reason)。</summary>
public class TaskParticipant
{
    public long TaskId { get; set; }
    public string UserId { get; set; } = "";
    public TaskParticipantReason Reason { get; set; }
}

public enum TaskParticipantReason { Creator, Assignee, Mentioned }

/// <summary>系統記錄的事件代碼（TaskComment.SystemEvent）。</summary>
public static class TaskSystemEvents
{
    public const string Created = "created";
    public const string AssigneeChanged = "assigneeChanged";
    public const string DueChanged = "dueChanged";
    /// <summary>人直接改開始日（SystemData 帶 from、to，yyyy-MM-dd 或 null；看板設計 §11.5.2.4）。</summary>
    public const string StartChanged = "startChanged";
    /// <summary>到期日改得比開始日早，開始日被推到新到期日（SystemData 帶 from、to）；規則同步時作者 null。</summary>
    public const string StartFollowedDue = "startFollowedDue";
    public const string StatusChanged = "statusChanged";
    public const string ConditionUnmet = "conditionUnmet";
    public const string ConditionRestored = "conditionRestored";
    /// <summary>相關記錄被刪除（SystemData 帶 from、to、deleteBatchId；階段 5 v3 之前的列沒有 deleteBatchId）。</summary>
    public const string RecordDeleted = "recordDeleted";
    /// <summary>相關記錄還原，狀態改回刪除當時的（SystemData 帶 from、to）。</summary>
    public const string RecordRestored = "recordRestored";
    public const string RetriggerSkipped = "retriggerSkipped";
    /// <summary>寫在父任務：新增了子任務（SystemData 帶 subtaskId、subtaskTitle）。</summary>
    public const string SubtaskAdded = "subtaskAdded";
    /// <summary>寫在父任務：刪除了子任務（SystemData 帶 subtaskId、subtaskTitle）。</summary>
    public const string SubtaskDeleted = "subtaskDeleted";
    /// <summary>寫在父任務、作者 null：子任務的狀態帶動父任務改狀態（SystemData 帶 from、to、subtaskId、subtaskTitle；看板設計 §10.7.4）。</summary>
    public const string BySubtask = "bySubtask";
    /// <summary>寫在父任務、作者 null：子任務全部收尾（SystemData 帶最後收尾的 subtaskId、subtaskTitle）。</summary>
    public const string SubtasksAllDone = "subtasksAllDone";
    /// <summary>寫在子任務：父任務的狀態帶動子任務改狀態（SystemData 帶 from、to、parentId、parentTitle）；作者是 null 或選連動方式的操作者。</summary>
    public const string ByParent = "byParent";
}
