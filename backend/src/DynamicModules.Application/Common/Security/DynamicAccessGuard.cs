using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Common.Security;

public class DynamicAccessGuard(
    ICurrentUser user, IProgramRepository programs, IPermissionRepository permissions, ISystemIdentity system,
    FieldLocks locks, RollupSourceMasks sources, IModuleRepository modules, IRecordRepository records, IAppRepository apps,
    Dynamic.PlanService.PlanReadMask planMask, GrantEpoch epoch)
    : IDynamicAccessGuard
{
    /// <summary>事件效果的系統身分：所有動作、不限資料範圍、沒有隱藏或唯讀欄位（設計 §4.2）。</summary>
    private static readonly EffectivePermissions SystemPermissions = new(
        Enum.GetValues<PermissionAction>().ToHashSet(), DataScope.All, RecordScope.All,
        new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), "system");

    public async Task<AccessResult> AuthorizeAsync(Module module, PermissionAction action, CancellationToken ct) =>
        (await ResolveAsync(module, [action], ct))[0] is { } perms ? new AccessResult(perms, null) : Deny();

    public async Task<AccessResult> AuthorizeDetailAsync(Module parent, Module child, PermissionAction action, CancellationToken ct) =>
        (await ResolveDetailAsync(parent, child, [action], ct))[0] is { } perms ? new AccessResult(perms, null) : Deny();

    public async Task<(EffectivePermissions? Read, EffectivePermissions? Export)> AuthorizeReadAndExportAsync(Module? parent, Module module, CancellationToken ct)
    {
        PermissionAction[] both = [PermissionAction.Read, PermissionAction.PrintExport];
        var found = parent is null ? await ResolveAsync(module, both, ct) : await ResolveDetailAsync(parent, module, both, ct);
        return (found[0], found[1]);
    }

    /// <summary>各動作的有效權限，順序同 <paramref name="actions"/>；沒有那個動作的是 null。權限輸入只載入一次。</summary>
    private async Task<EffectivePermissions?[]> ResolveAsync(Module module, PermissionAction[] actions, CancellationToken ct)
    {
        var none = new EffectivePermissions?[actions.Length];
        if (actions.All(a => ClosedBlocks(module, a))) return none;
        if (system.Active) return await EachAsync(actions, a => ClosedBlocks(module, a), async _ => await locks.ApplyAsync(module, SystemPermissions, ct));
        if (!await programs.IsActiveAsync(module.ProgramCode, ct)) return none;

        var inputs = await permissions.LoadInputsAsync(user.UserId, module, ct);
        if (inputs is null) return none;
        var latest = inputs.Latest(module);   // 手上那份可能是這個 scope 之前讀的（#638）

        // 彙總來源讀不到權限輸入就不放行（fail closed）
        var (ok, mask) = await sources.LoadAsync(module, inputs, user.UserId, ct);
        if (!ok) return none;
        return await EachAsync(actions, a => ClosedBlocks(module, a) || ClosedBlocks(latest, a), a => MaskedAsync(module, PermissionResolver.Resolve(module, inputs, null, mask, a), a, ct));
    }

    private async Task<EffectivePermissions?[]> ResolveDetailAsync(Module parent, Module child, PermissionAction[] actions, CancellationToken ct)
    {
        var none = new EffectivePermissions?[actions.Length];
        var layers = new List<Module> { parent, child };
        // 子表（s2g5 C-05）：parent 本身是明細時，動作與資料範圍一律取自最上層表頭；找不到表頭就不放行（fail closed）
        if (Domain.Modules.ModuleRelations.ParentKeyOf(parent) is { } rootKey)
        {
            if (actions.All(a => ClosedBlocks(parent, a))) return none;
            if (await modules.GetByKeyAsync(rootKey, includeChildren: true, ct) is not { } root || Domain.Modules.ModuleRelations.IsDetail(root))
                return none;
            layers.Add(root);
            parent = root;
        }
        bool Closed(PermissionAction action) => layers.Any(m => ClosedBlocks(m, action));
        if (actions.All(Closed)) return none;
        if (system.Active) return await EachAsync(actions, Closed, async _ => await locks.ApplyAsync(child, SystemPermissions, ct));
        if (!await programs.IsActiveAsync(parent.ProgramCode, ct)) return none;

        var parentInputs = await permissions.LoadInputsAsync(user.UserId, parent, ct);
        var childInputs = await permissions.LoadInputsAsync(user.UserId, child, ct);
        if (parentInputs is null || childInputs is null) return none;
        layers.Add(parentInputs.Latest(parent));
        layers.Add(childInputs.Latest(child));

        // 動作軸與資料範圍來自表頭的授權列；欄位例外與選項範圍來自明細模組。
        // 明細上的彙總（來源是子表）照表頭的規則算來源遮罩（s2g5 審查 S5）；讀不到來源的權限輸入就不放行（fail closed）
        var (ok, mask) = await sources.LoadAsync(child, PermissionResolver.DetailInputs(parentInputs, childInputs), user.UserId, ct, root: parent);
        if (!ok) return none;
        return await EachAsync(actions, Closed, a => MaskedAsync(child, PermissionResolver.ResolveDetail(parent, child, parentInputs, childInputs, a, mask), a, ct));
    }

    private static async Task<EffectivePermissions?[]> EachAsync(
        PermissionAction[] actions, Func<PermissionAction, bool> closed, Func<PermissionAction, Task<EffectivePermissions?>> resolve)
    {
        var result = new EffectivePermissions?[actions.Length];
        for (var i = 0; i < actions.Length; i++) result[i] = closed(actions[i]) ? null : await resolve(actions[i]);
        return result;
    }

    /// <summary>有這個動作時套上凍結欄位與計畫遮罩；沒有回 null。</summary>
    private async Task<EffectivePermissions?> MaskedAsync(Module module, EffectivePermissions effective, PermissionAction action, CancellationToken ct) =>
        effective.Can(action) ? await planMask.ApplyAsync(module, await locks.ApplyAsync(module, effective, ct), this, ct) : null;

    private (int, int)? _seen;
    private HashSet<long>? _masterModuleIds;
    private Dictionary<long, IReadOnlySet<string>>? _membersByGroup;

    public async Task<bool> StateEditAllowedAsync(Module header, Record record, CancellationToken ct)
    {
        var groups = Dynamic.WorkflowService.StateEditGate.GroupsOf(header, Dynamic.RecordService.RecordValueProcessor.Parse(record.ValuesJson));
        if (groups is null || system.Active) return true;
        if (record.ModuleId != header.Id) return false;
        var inputs = await permissions.LoadInputsAsync(user.UserId, header, ct);
        // 共用主檔身分以應用程式種類為準（同 MasterGrants.IsMasterModuleAsync），不從權限輸入有沒有逐動作範圍推斷；
        // 主檔名單與群組成員在同一請求內只查一次（連帶刪除多筆時不重複查，S-R1）
        if (epoch.Moved(ref _seen)) (_masterModuleIds, _membersByGroup) = (null, null);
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
