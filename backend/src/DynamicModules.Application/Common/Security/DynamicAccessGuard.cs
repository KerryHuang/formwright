using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

public class DynamicAccessGuard(
    ICurrentUser user, IProgramRepository programs, IPermissionRepository permissions, ISystemIdentity system,
    FieldLocks locks, RollupSourceMasks sources, IModuleRepository modules, IRecordRepository records, IAppRepository apps,
    Dynamic.PlanService.PlanReadMask planMask)
    : IDynamicAccessGuard
{
    /// <summary>事件效果的系統身分：所有動作、不限資料範圍、沒有隱藏或唯讀欄位（設計 §4.2）。</summary>
    private static readonly EffectivePermissions SystemPermissions = new(
        Enum.GetValues<PermissionAction>().ToHashSet(), DataScope.All, RecordScope.All,
        new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), "system");

    public async Task<AccessResult> AuthorizeAsync(Module module, PermissionAction action, CancellationToken ct)
    {
        if (ClosedBlocks(module, action)) return Deny();
        if (system.Active) return new AccessResult(await locks.ApplyAsync(module, SystemPermissions, ct), null);
        var program = await programs.GetAsync(module.ProgramCode, ct);
        if (program is not { Active: true }) return Deny();

        var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
        if (inputs is null) return Deny();

        // 彙總來源讀不到權限輸入就不放行（fail closed）
        var (ok, mask) = await sources.LoadAsync(module, inputs, user.UserId, ct);
        if (!ok) return Deny();
        var effective = PermissionResolver.Resolve(module, inputs, null, mask, action);
        return effective.Can(action) ? new AccessResult(await planMask.ApplyAsync(module, await locks.ApplyAsync(module, effective, ct), this, ct), null) : Deny();
    }

    public async Task<AccessResult> AuthorizeDetailAsync(Module parent, Module child, PermissionAction action, CancellationToken ct)
    {
        // 子表（s2g5 C-05）：parent 本身是明細時，動作與資料範圍一律取自最上層表頭；找不到表頭就不放行（fail closed）
        if (Domain.Modules.ModuleRelations.ParentKeyOf(parent) is { } rootKey)
        {
            if (ClosedBlocks(parent, action)) return Deny();
            if (await modules.GetByKeyAsync(rootKey, includeChildren: true, ct) is not { } root || Domain.Modules.ModuleRelations.IsDetail(root))
                return Deny();
            parent = root;
        }
        if (ClosedBlocks(parent, action) || ClosedBlocks(child, action)) return Deny();
        if (system.Active) return new AccessResult(await locks.ApplyAsync(child, SystemPermissions, ct), null);
        var program = await programs.GetAsync(parent.ProgramCode, ct);
        if (program is not { Active: true }) return Deny();

        var parentInputs = await permissions.LoadInputsAsync(user.UserId, parent, ct);
        var childInputs = await permissions.LoadInputsAsync(user.UserId, child, ct);
        if (parentInputs is null || childInputs is null) return Deny();

        // 動作軸與資料範圍來自表頭的授權列；欄位例外與選項範圍來自明細模組。
        // 明細上的彙總（來源是子表）照表頭的規則算來源遮罩（s2g5 審查 S5）；讀不到來源的權限輸入就不放行（fail closed）
        var (ok, mask) = await sources.LoadAsync(child, PermissionResolver.DetailInputs(parentInputs, childInputs), user.UserId, ct, root: parent);
        if (!ok) return Deny();
        var effective = PermissionResolver.ResolveDetail(parent, child, parentInputs, childInputs, action, mask);
        return effective.Can(action) ? new AccessResult(await planMask.ApplyAsync(child, await locks.ApplyAsync(child, effective, ct), this, ct), null) : Deny();
    }

    private HashSet<long>? _masterModuleIds;
    private Dictionary<long, IReadOnlySet<string>>? _membersByGroup;

    public async Task<bool> StateEditAllowedAsync(Module header, Record record, CancellationToken ct)
    {
        var groups = Dynamic.WorkflowService.StateEditGate.GroupsOf(header, Dynamic.RecordService.RecordValueProcessor.Parse(record.ValuesJson));
        if (groups is null || system.Active) return true;
        if (record.ModuleId != header.Id) return false;
        var inputs = await permissions.LoadInputsAsync(user.UserId, header, ct);
        // 共用主檔身分以應用程式種類為準（同 MasterGrants.IsMasterModuleAsync），不從權限輸入有沒有逐動作範圍推斷；
        // 守衛是每個請求一份，主檔名單與群組成員在同一請求內只查一次（連帶刪除多筆時不重複查，S-R1）
        _masterModuleIds ??= (await apps.ListAsync(ct)).Where(a => a.Kind == AppKind.Master).SelectMany(a => a.Modules.Select(m => m.ModuleId)).ToHashSet();
        var sharedMaster = _masterModuleIds.Contains(header.Id);
        IReadOnlyDictionary<long, IReadOnlySet<string>>? members = null;
        if (Dynamic.WorkflowService.StateEditGate.NeedsGroupMembers(groups, inputs, header))
        {
            _membersByGroup ??= (await permissions.ListMembershipsAsync(ct)).GroupBy(m => m.GroupId)
                .ToDictionary(g => g.Key, g => (IReadOnlySet<string>)g.Select(m => m.UserId).ToHashSet(StringComparer.Ordinal));
            members = _membersByGroup;
        }
        var plan = Dynamic.WorkflowService.StateEditGate.Plan(groups, inputs, header, sharedMaster, members);
        if (plan.Bypass) return true;
        foreach (var scope in plan.Scopes)
            if (await records.InScopeAsync(scope, header.Id, record.Id, ct)) return true;
        return false;
    }

    /// <summary>
    /// 已關閉的模組只剩讀取與匯出。必須在 Resolve 之前、不看使用者身分判斷：PermissionResolver 對系統管理員回傳所有動作，
    /// 放在結果之後檢查就擋不到管理員。這是各 handler 檢查之外的第二道防線。
    /// </summary>
    private static bool ClosedBlocks(Module module, PermissionAction action) =>
        module.Status == ModuleStatus.Closed && action is not (PermissionAction.Read or PermissionAction.PrintExport);

    /// <summary>
    /// 判斷順序固定為「不存在 → 停用 → 系統管理員 → 授權列」（權限軸設計 T5，fail closed）：停用的系統管理員也是空集合。
    /// 有權限設定時併入讀取（M1）。
    /// </summary>
    public async Task<IReadOnlySet<PermissionAction>> DesignerActionsAsync(CancellationToken ct)
    {
        var inputs = await permissions.LoadProgramInputsAsync(user.UserId, SystemProgramCodes.Designer, ct);
        if (inputs is not { User.IsActive: true }) return new HashSet<PermissionAction>();
        var actions = PermissionResolver.ResolveProgram(SystemProgramCodes.Designer, inputs).ToHashSet();
        if (!actions.Contains(PermissionAction.Read) && await IsPermissionAdminAsync(ct)) actions.Add(PermissionAction.Read);
        return actions;
    }

    public async Task<bool> IsPermissionAdminAsync(CancellationToken ct)
    {
        var inputs = await permissions.LoadProgramInputsAsync(user.UserId, SystemProgramCodes.PermissionAdmin, ct);
        if (inputs is not { User.IsActive: true }) return false;
        return inputs.User.IsSystemAdmin
               || PermissionResolver.ResolveProgram(SystemProgramCodes.PermissionAdmin, inputs).Contains(PermissionAction.Edit);
    }

    public async Task<bool> IsOrganizationAdminAsync(CancellationToken ct)
    {
        var inputs = await permissions.LoadProgramInputsAsync(user.UserId, SystemProgramCodes.OrganizationAdmin, ct);
        if (inputs is not { User.IsActive: true }) return false;
        return inputs.User.IsSystemAdmin
               || PermissionResolver.ResolveProgram(SystemProgramCodes.OrganizationAdmin, inputs).Contains(PermissionAction.Edit);
    }

    private static AccessResult Deny() => new(null, ServiceResult.Forbidden());
}
