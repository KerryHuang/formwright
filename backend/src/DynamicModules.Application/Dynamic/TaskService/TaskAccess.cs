using DynamicModules.Application.Common.Security;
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

public sealed record RecordTaskAccess(Record Record, Module Module, bool CanAdd, bool CanEditTasks, bool TitleVisible);

/// <summary>
/// 任務的檢視與修改權限（設計 §7）。看得到：系統管理員、參與者、看得到記錄的人（Read 加資料範圍，已刪除的記錄用 stub 判斷）、
/// 部屬任務的主管（看板設計 §4）、看得到父任務的人（子任務，§10.3）。記錄 stub 與父任務各一次批次取得；模組權限只在單次
/// <see cref="EvaluateManyAsync"/> 內快取，查詢次數不隨任務數成長。
/// </summary>
public sealed class TaskAccess(ITaskRepository tasks, IModuleRepository modules, IRecordRepository records,
    IDynamicAccessGuard guard, IPermissionRepository permissions, ICurrentUser user, TaskVisibilityService visibility)
{
    private static readonly TaskRecordRef Hidden = new(false, null, null, null, false);

    private sealed record ModuleAccess(Module Module, EffectivePermissions? Read, EffectivePermissions? Edit);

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
        var result = new List<TaskPermissions>(items.Count);
        foreach (var task in items)
            result.Add(await EvaluateOneAsync(task, admin, isSubordinateTask, stubs, parents, byModule, ct));
        return result;
    }

    private async Task<TaskPermissions> EvaluateOneAsync(TaskItem task, bool admin, Func<TaskItem, bool> isSubordinateTask,
        IReadOnlyDictionary<long, TaskRecordStub> stubs, IReadOnlyDictionary<long, TaskItem> parents, Dictionary<long, ModuleAccess?> byModule,
        CancellationToken ct)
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
            var access = stub is null ? null : await ModuleAccessAsync(stub.ModuleId, byModule, ct);
            frozen = access is null || !access.Module.IsWritable();
            tasksEnabled = access?.Module.TasksEnabled == true;
            // 標題與刪除狀態只採範圍判斷那一次查詢讀到的（#539），不用批次先讀到的摘要；範圍不限時沒有範圍可以在兩次查詢之間改變
            var seen = stub is null || access?.Read is not { } read ? null
                : read.Records.IsAll ? stub
                : (await records.ListInScopeAsync(stub.ModuleId, [stub.Id], read.Records, ct)).FirstOrDefault() is { } r
                    ? new TaskRecordStub(r.Id, r.ModuleId, r.OwnerUserId, r.Title, r.DeleteFlag) : null;
            recordVisible = seen is not null;
            recordEditable = recordVisible && access?.Edit is { } edit && await records.InScopeAsync(edit.Records, seen!.ModuleId, seen.Id, ct);
            recordRef = recordVisible
                ? new TaskRecordRef(true, access!.Module.Key, seen!.Id,
                    access.Module.TitleVisibleTo(access.Read!) ? (seen.Deleted ? task.RecordTitleSnapshot : seen.Title) : null,
                    seen.Deleted)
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
        var located = await records.GetAsync(recordId, ct);
        if (located is null) return null;
        var module = await modules.GetByIdAsync(located.ModuleId, includeChildren: true, ct);
        if (!module.IsReadable() || ModuleRelations.IsDetail(module)) return null;
        var read = (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions;
        // 交出的記錄（標題快照、手動規則的條件）只採範圍判斷那一次查詢讀到的（#539）
        if (read is null || await records.ReadInScopeAsync(read, located, ct) is not { } record) return null;
        var edit = (await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions;
        var canEditTasks = edit is not null && await records.InScopeAsync(edit, record, ct);
        return new RecordTaskAccess(record, module, module.IsWritable(), canEditTasks, module.TitleVisibleTo(read));
    }

    /// <summary>啟用中且是系統管理員。</summary>
    public async Task<bool> IsSystemAdminAsync(CancellationToken ct) =>
        await permissions.GetUserAsync(user.UserId, ct) is { IsActive: true, IsSystemAdmin: true };

    private async Task<ModuleAccess?> ModuleAccessAsync(long moduleId, Dictionary<long, ModuleAccess?> byModule, CancellationToken ct)
    {
        if (byModule.TryGetValue(moduleId, out var cached)) return cached;
        var module = await modules.GetByIdAsync(moduleId, includeChildren: true, ct);
        ModuleAccess? access = null;
        if (module.IsReadable() && !ModuleRelations.IsDetail(module))
            access = new ModuleAccess(module,
                (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions,
                (await guard.AuthorizeAsync(module, PermissionAction.Edit, ct)).Permissions);
        else if (module is not null)
            access = new ModuleAccess(module, null, null);
        byModule[moduleId] = access;
        return access;
    }
}
