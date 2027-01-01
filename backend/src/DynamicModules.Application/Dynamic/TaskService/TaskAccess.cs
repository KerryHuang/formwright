using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Tasks;

namespace DynamicModules.Application.Dynamic.TaskService;

/// <summary>Accessible=false 時其餘全是 null：看不到記錄的人連模組代號、記錄 Id、標題都拿不到（設計 §7）。</summary>
public sealed record TaskRecordRef(bool Accessible, string? ModuleKey, long? RecordId, string? Title, bool Deleted);

/// <param name="CanReassign">可以改負責人：一般可編輯，或是部屬任務的主管（凍結時一律 false）。</param>
/// <param name="Supervised">因主管範圍而可重派、但沒有一般編輯權（前端據此只開放負責人欄並顯示說明）。</param>
/// <param name="Parent">子任務的父任務（只有標題與操作者看不看得到它）；不是子任務，或父任務查不到時是 null。</param>
/// <param name="TasksEnabled">個人任務恆為 true；記錄任務是所屬模組的 TasksEnabled（管新增，看板設計 §9）。</param>
public sealed record TaskPermissions(bool CanSee, bool CanEdit, bool CanComment, bool CanDelete, bool Frozen, TaskRecordRef? Record,
    bool CanReassign = false, bool Supervised = false, TaskParentRef? Parent = null, bool TasksEnabled = true);

/// <summary>只看得到子任務的人也拿得到父任務標題（U13），但不給父任務的其他內容；Visible 是操作者看不看得到父任務。</summary>
public sealed record TaskParentRef(long Id, string Title, bool Visible);

/// <summary>記錄頁的任務入口；記錄是讀者看得到的內容，要寫進任務的標題快照與規則條件由寫入端另以同一個範圍讀真實值。</summary>
public sealed record RecordTaskAccess(VisibleRecord Record, Module Module, bool CanAdd, bool CanEditTasks, bool TitleVisible);

/// <summary>
/// 任務的檢視與修改權限（設計 §7）。看得到：系統管理員、參與者、看得到記錄的人（Read 加資料範圍，已刪除的記錄用 stub 判斷）、
/// 部屬任務的主管（看板設計 §4）、看得到父任務的人（子任務，§10.3）。記錄 stub 與父任務各一次批次取得；記錄經關卡依模組各讀一次，
/// 查詢次數不隨任務數成長。
/// </summary>
public sealed class TaskAccess(ITaskRepository tasks, IModuleRepository modules, IRecordGate gate,
    IDynamicAccessGuard guard, IPermissionRepository permissions, ICurrentUser user, TaskVisibilityService visibility)
{
    private static readonly TaskRecordRef Hidden = new(false, null, null, null, false);

    /// <param name="Read">讀者對這個模組的視圖；讀不到是 null。</param>
    /// <param name="Seen">範圍有限時，任務掛的記錄裡看得到的（含已刪除的）；範圍不限是 null，直接用記錄摘要。</param>
    /// <param name="Editable">看得到的裡面，在修改範圍內的。</param>
    private sealed record ModuleAccess(Module Module, IModuleView? Read, IReadOnlyDictionary<long, VisibleRecord>? Seen, IReadOnlySet<long> Editable);

    public async Task<TaskPermissions> EvaluateAsync(TaskItem task, CancellationToken ct) =>
        (await EvaluateManyAsync([task], ct))[0];

    public async Task<IReadOnlyList<TaskPermissions>> EvaluateManyAsync(IReadOnlyList<TaskItem> items, CancellationToken ct)
    {
        var admin = await IsSystemAdminAsync(ct);
        var subordinates = admin ? new HashSet<string>() : await visibility.SubordinatesAsync(ct);
        var isSubordinateTask = SubordinateTasks.Of(subordinates).Compile();
        var stubs = await tasks.ListRecordStubsAsync(items.Where(t => t.RecordId is not null).Select(t => t.RecordId!.Value).ToList(), ct);
        var parentIds = items.Where(t => t.ParentTaskId is not null).Select(t => t.ParentTaskId!.Value).ToList();
        var parents = parentIds.Count == 0 ? [] : (await tasks.ListByIdsAsync(parentIds, ct)).ToDictionary(t => t.Id);
        var byModule = new Dictionary<long, ModuleAccess?>();
        foreach (var group in stubs.Values.GroupBy(s => s.ModuleId, s => s.Id)) byModule[group.Key] = await ModuleAccessAsync(group.Key, group.ToList(), ct);
        return items.Select(task => EvaluateOne(task, admin, isSubordinateTask, stubs, parents, byModule)).ToList();
    }

    private TaskPermissions EvaluateOne(TaskItem task, bool admin, Func<TaskItem, bool> isSubordinateTask,
        IReadOnlyDictionary<long, TaskRecordStub> stubs, IReadOnlyDictionary<long, TaskItem> parents, IReadOnlyDictionary<long, ModuleAccess?> byModule)
    {
        var me = user.UserId;
        var participant = task.Participants.Any(p => p.UserId == me);
        var creator = task.CreatedBy == me;
        var assignee = task.AssigneeUserId == me;
        // 子任務與父任務掛同一筆記錄，記錄的可見、可改、凍結對兩者相同；這裡只補父任務自己的參與者與部屬條件（§10.3）
        var parent = task.ParentTaskId is { } parentId ? parents.GetValueOrDefault(parentId) : null;
        var parentParticipant = parent is not null && parent.Participants.Any(p => p.UserId == me);
        var parentSupervised = parent is not null && isSubordinateTask(parent);

        TaskRecordRef? recordRef = null;
        var recordVisible = false;
        var recordEditable = false;
        var frozen = false;
        var tasksEnabled = true;
        if (task.RecordId is { } recordId)
        {
            var stub = stubs.GetValueOrDefault(recordId);
            var access = stub is null ? null : byModule[stub.ModuleId];
            frozen = access is null || !access.Module.IsWritable();
            tasksEnabled = access?.Module.TasksEnabled == true;
            // 標題與刪除狀態只採範圍判斷那一次查詢讀到的（#539），不用批次先讀到的摘要；範圍不限時沒有範圍可以在兩次查詢之間改變
            (string? Title, bool Deleted)? seen = stub is null || access?.Read is not { } read ? null
                : access.Seen is null ? (read.TitleVisible ? stub.Title : null, stub.Deleted)
                : access.Seen.GetValueOrDefault(recordId) is { } r ? (r.Title, r.Deleted) : null;
            recordVisible = seen is not null;
            recordEditable = recordVisible && access!.Editable.Contains(recordId);
            recordRef = seen is { } s
                ? new TaskRecordRef(true, access!.Module.Key, recordId, s.Title is null ? null : s.Deleted ? task.RecordTitleSnapshot : s.Title, s.Deleted)
                : Hidden;
        }

        // 部屬任務的主管（看板設計 §4.2），條件與批次查詢、部屬分頁共用
        var supervised = isSubordinateTask(task);
        var parentVisible = admin || parentParticipant || recordVisible || parentSupervised;
        var canSee = admin || participant || recordVisible || supervised || (parent is not null && parentVisible);
        if (!canSee) return new TaskPermissions(false, false, false, false, frozen, Hidden);
        // 能改父任務的人能改子任務（T19）：系統管理員、能改記錄的人上面已算，這裡只多父任務的建立者與負責人
        var parentEditor = parent is not null && (parent.CreatedBy == me || parent.AssigneeUserId == me);
        var canEdit = !frozen && (creator || assignee || admin || recordEditable || parentEditor);
        // 子任務另外允許父任務的建立者刪（ST-Q2）；規則任務一律不能刪
        var canDelete = task.RuleId is null && !frozen && (creator || admin || parent?.CreatedBy == me);
        // 主管身分只依任務自己的負責人／建立者判斷，不從父任務繼承（§4.2）
        var canReassign = !frozen && (canEdit || supervised);
        var parentRef = parent is null ? null : new TaskParentRef(parent.Id, parent.Title, parentVisible);
        // 只有真的能重派時才算主管身分：凍結時 canReassign=false，不顯示主管說明
        return new TaskPermissions(true, canEdit, !frozen, canDelete, frozen, recordRef, canReassign, canReassign && !canEdit, parentRef, tasksEnabled);
    }

    /// <summary>null 代表 404：記錄不存在、屬於明細模組、模組不可讀、沒有 Read、記錄在範圍外。</summary>
    public async Task<RecordTaskAccess?> ForRecordAsync(long recordId, CancellationToken ct)
    {
        // 交出的記錄只採範圍判斷那一次查詢讀到的（#539）
        if (await gate.LocateAsync(recordId, ct) is not { } located || await gate.OpenAsync(located.Module, ct) is not { } view
            || await view.ReadAsync(located, ct) is not { } record) return null;
        var module = located.Module;
        var edit = (await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions;
        var canEditTasks = edit is not null && await gate.With(module, edit).InScopeAsync(located, ct);
        return new RecordTaskAccess(record, module, module.IsWritable(), canEditTasks, view.TitleVisible);
    }

    /// <summary>啟用中且是系統管理員。</summary>
    public async Task<bool> IsSystemAdminAsync(CancellationToken ct) =>
        await permissions.GetUserAsync(user.UserId, ct) is { IsActive: true, IsSystemAdmin: true };

    private async Task<ModuleAccess?> ModuleAccessAsync(long moduleId, IReadOnlyCollection<long> recordIds, CancellationToken ct)
    {
        if (await modules.GetByIdAsync(moduleId, includeChildren: true, ct) is not { } module) return null;
        var none = new HashSet<long>();
        if (!module.IsReadable() || ModuleRelations.IsDetail(module) || await gate.OpenAsync(module, ct) is not { } read) return new ModuleAccess(module, null, null, none);
        var seen = read.Unrestricted ? null : await read.ByIdsWithDeletedAsync(recordIds, ct);
        if ((await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions is not { } perms) return new ModuleAccess(module, read, seen, none);
        var edit = gate.With(module, perms);
        IEnumerable<long> visible = seen is null ? recordIds : seen.Keys;
        return new ModuleAccess(module, read, seen, (edit.Unrestricted ? visible : (await edit.ByIdsWithDeletedAsync(visible.ToList(), ct)).Keys).ToHashSet());
    }
}
