using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Organization;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class PermissionRepository(DynamicDbContext db) : IPermissionRepository
{
    public async Task<PermissionInputs?> LoadInputsAsync(string userId, Module module, CancellationToken ct)
    {
        var (user, groupIds, groupPrivileges, userPrivilege) = await LoadProgramAsync(userId, module.ProgramCode, ct);
        if (user is null) return null;

        var (scopes, newer) = await ScopesAsync(module, groupIds, ct);
        if (Withdrawn(module, newer)) return null;
        var fieldIds = db.Set<Field>().Where(f => f.ModuleId == module.Id).Select(f => f.Id);
        var fieldPermissions = await db.Set<FieldPermission>().AsNoTracking()
            .Where(p => groupIds.Contains(p.GroupId) && fieldIds.Contains(p.FieldId)).ToListAsync(ct);
        var optionIds = db.Set<FieldOption>().Where(o => fieldIds.Contains(o.FieldId)).Select(o => o.Id);
        var optionScopes = await db.Set<FieldOptionScope>().AsNoTracking()
            .Where(s => optionIds.Contains(s.OptionId)).ToListAsync(ct);
        var mates = await db.Set<UserGroupMapping>().AsNoTracking()
            .Where(m => groupIds.Contains(m.GroupId)).Select(m => m.UserId).Distinct().ToListAsync(ct);
        var actionScopes = await db.Set<ModuleActionScope>().AsNoTracking()
            .Where(s => s.ModuleId == module.Id && groupIds.Contains(s.GroupId)).ToListAsync(ct);
        var fieldGrants = await db.Set<FieldGrant>().AsNoTracking()
            .Where(g => groupIds.Contains(g.GroupId) && fieldIds.Contains(g.FieldId)).ToListAsync(ct);

        return new PermissionInputs(user, groupIds, groupPrivileges, userPrivilege,
            scopes, fieldPermissions, optionScopes, new HashSet<string>(mates) { userId }, actionScopes, fieldGrants,
            Org: await OrgIfNeededAsync(scopes, actionScopes, ct), SubjectVia: await SubjectViaAsync(newer ?? module, ct), Newer: newer is null ? null : [newer]);
    }

    /// <summary>
    /// 這些群組的範圍列，連同模組定義的版次（同一次查詢，不多往返）：資料庫的版次比 <paramref name="module"/> 新，才另外讀現在的定義（#638）。
    /// 影響權限的定義修改都會遞增版次（<see cref="Module.TouchVersion"/>）；這次交易自己改過、還沒存的版次只會更大，照用手上那份。
    /// </summary>
    private async Task<(List<ModuleDataScope> Scopes, Module? Newer)> ScopesAsync(Module module, List<long> groupIds, CancellationToken ct)
    {
        var found = await db.Set<Module>().AsNoTracking().Where(m => m.Id == module.Id)
            .Select(m => new { m.Version, Scopes = db.Set<ModuleDataScope>().Where(s => s.ModuleId == m.Id && groupIds.Contains(s.GroupId)).ToList() })
            .FirstOrDefaultAsync(ct);
        if (found is null) return ([], null);
        var newer = found.Version <= module.Version ? null
            : await db.Set<Module>().AsNoTracking().Include(m => m.Blocks).ThenInclude(b => b.Fields).ThenInclude(f => f.Options)
                .FirstOrDefaultAsync(m => m.Id == module.Id, ct);
        return (found.Scopes, newer);
    }

    /// <summary>呼叫端手上那份還可讀，實際上已經停用。</summary>
    private static bool Withdrawn(Module module, Module? newer) => newer is not null && module.IsReadable() && !newer.IsReadable();

    /// <summary>範圍用到本部門系列才載入組織快照（HRM 設計 §8.1）；部門、使用者所屬部門、啟用中的使用者。</summary>
    private async Task<OrgSnapshot?> OrgIfNeededAsync(IEnumerable<ModuleDataScope> scopes, IEnumerable<ModuleActionScope> actionScopes, CancellationToken ct)
    {
        static bool Dept(DataScope s) => s is DataScope.Department or DataScope.DepartmentTree;
        if (!scopes.Any(s => Dept(s.Scope)) && !actionScopes.Any(s => Dept(s.Scope))) return null;
        var departments = await db.Set<Department>().AsNoTracking()
            .Select(d => new OrgDepartment(d.Id, d.ParentId, d.ManagerUserId, d.Active)).ToListAsync(ct);
        var members = await db.Set<UserDepartment>().AsNoTracking().ToDictionaryAsync(m => m.UserId, m => m.DepartmentId, ct);
        var active = await db.Set<AppUser>().AsNoTracking().Where(u => u.IsActive).Select(u => u.UserId).ToListAsync(ct);
        return new OrgSnapshot(departments.ToDictionary(d => d.Id), members, active.ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// 模組主體人員是參照欄位時，目標模組的主體欄位（HRM 設計 §8.2）：目標本身宣告了使用者欄位當主體人員才成立（只准一層，T-04），
    /// 否則 null（呼叫端經參照的主體條件不成立，fail closed）。
    /// </summary>
    private async Task<SubjectVia?> SubjectViaAsync(Module module, CancellationToken ct)
    {
        if (module.SubjectPersonFieldId is not { } personId) return null;
        var person = await db.Set<Field>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == personId, ct);
        if (person is not { Type: FieldType.Reference } || person.Config.RefTarget is not { Kind: ReferenceTarget.ModuleKind, Key: { } targetKey })
            return null;
        var target = await db.Set<Module>().AsNoTracking().FirstOrDefaultAsync(m => m.Key == targetKey, ct);
        if (target?.SubjectPersonFieldId is not { } targetPerson) return null;
        var targetField = await db.Set<Field>().AsNoTracking().FirstOrDefaultAsync(f => f.Id == targetPerson && f.ModuleId == target.Id, ct);
        return targetField is { Type: FieldType.User } ? new SubjectVia(target.Id, targetPerson, target.SubjectDepartmentFieldId) : null;
    }

    public async Task<IReadOnlyDictionary<string, PermissionInputs?>> LoadInputsBatchAsync(
        IReadOnlyCollection<string> userIds, Module module, CancellationToken ct)
    {
        var ids = userIds.Distinct(StringComparer.Ordinal).ToList();
        var result = new Dictionary<string, PermissionInputs?>(StringComparer.Ordinal);
        if (ids.Count == 0) return result;

        var users = (await db.Set<AppUser>().AsNoTracking().Where(u => ids.Contains(u.UserId)).ToListAsync(ct)).ToDictionary(u => u.UserId, StringComparer.Ordinal);
        var memberships = await db.Set<UserGroupMapping>().AsNoTracking().Where(m => ids.Contains(m.UserId)).Select(m => new { m.UserId, m.GroupId }).ToListAsync(ct);
        var allGroups = memberships.Select(m => m.GroupId).Distinct().ToList();
        var privileges = await db.Set<GroupProgramPrivilege>().AsNoTracking()
            .Where(p => p.ProgramCode == module.ProgramCode && allGroups.Contains(p.GroupId)).ToListAsync(ct);
        var personals = (await db.Set<UserProgramPrivilege>().AsNoTracking()
            .Where(p => ids.Contains(p.UserId) && p.ProgramCode == module.ProgramCode).ToListAsync(ct)).GroupBy(p => p.UserId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        var (scopes, newer) = await ScopesAsync(module, allGroups, ct);
        if (Withdrawn(module, newer)) return ids.ToDictionary(id => id, _ => (PermissionInputs?)null, StringComparer.Ordinal);
        var fieldIds = db.Set<Field>().Where(f => f.ModuleId == module.Id).Select(f => f.Id);
        var fieldPermissions = await db.Set<FieldPermission>().AsNoTracking().Where(p => allGroups.Contains(p.GroupId) && fieldIds.Contains(p.FieldId)).ToListAsync(ct);
        var optionIds = db.Set<FieldOption>().Where(o => fieldIds.Contains(o.FieldId)).Select(o => o.Id);
        var optionScopes = await db.Set<FieldOptionScope>().AsNoTracking().Where(s => optionIds.Contains(s.OptionId)).ToListAsync(ct);
        var groupMembers = await db.Set<UserGroupMapping>().AsNoTracking().Where(m => allGroups.Contains(m.GroupId)).Select(m => new { m.GroupId, m.UserId }).ToListAsync(ct);
        var actionScopes = await db.Set<ModuleActionScope>().AsNoTracking().Where(s => s.ModuleId == module.Id && allGroups.Contains(s.GroupId)).ToListAsync(ct);
        var fieldGrants = await db.Set<FieldGrant>().AsNoTracking().Where(g => allGroups.Contains(g.GroupId) && fieldIds.Contains(g.FieldId)).ToListAsync(ct);
        var org = await OrgIfNeededAsync(scopes, actionScopes, ct);
        var via = await SubjectViaAsync(newer ?? module, ct);

        foreach (var id in ids)
        {
            if (!users.TryGetValue(id, out var user)) { result[id] = null; continue; }
            var groupIds = memberships.Where(m => m.UserId == id).Select(m => m.GroupId).ToList();
            var mine = groupIds.ToHashSet();
            var mates = new HashSet<string>(groupMembers.Where(m => mine.Contains(m.GroupId)).Select(m => m.UserId), StringComparer.Ordinal) { id };
            result[id] = new PermissionInputs(user, groupIds, privileges.Where(p => mine.Contains(p.GroupId)).ToList(), personals.GetValueOrDefault(id),
                scopes.Where(s => mine.Contains(s.GroupId)).ToList(), fieldPermissions.Where(p => mine.Contains(p.GroupId)).ToList(), optionScopes, mates,
                actionScopes.Where(s => mine.Contains(s.GroupId)).ToList(), fieldGrants.Where(g => mine.Contains(g.GroupId)).ToList(),
                Org: org, SubjectVia: via, Newer: newer is null ? null : [newer]);
        }
        return result;
    }

    public async Task<PermissionInputs?> LoadProgramInputsAsync(string userId, string programCode, CancellationToken ct)
    {
        var (user, groupIds, groupPrivileges, userPrivilege) = await LoadProgramAsync(userId, programCode, ct);
        return user is null
            ? null
            : new PermissionInputs(user, groupIds, groupPrivileges, userPrivilege,
                [], [], [], new HashSet<string> { userId });
    }

    public Task<List<PermissionGroup>> ListGroupsAsync(CancellationToken ct) =>
        db.Set<PermissionGroup>().AsNoTracking().OrderBy(g => g.Id).ToListAsync(ct);

    public Task<List<UserGroupMapping>> ListMembershipsAsync(CancellationToken ct) =>
        db.Set<UserGroupMapping>().AsNoTracking().OrderBy(m => m.GroupId).ThenBy(m => m.UserId).ToListAsync(ct);

    public Task<List<AppUser>> ListUsersAsync(CancellationToken ct) =>
        db.Set<AppUser>().AsNoTracking().OrderBy(u => u.UserId).ToListAsync(ct);

    public Task<AppUser?> GetUserAsync(string userId, CancellationToken ct) =>
        db.Set<AppUser>().AsNoTracking().FirstOrDefaultAsync(u => u.UserId == userId, ct);

    public async Task<ModulePermissionRows> LoadModuleRowsAsync(Module module, CancellationToken ct)
    {
        var fieldIds = db.Set<Field>().Where(f => f.ModuleId == module.Id).Select(f => f.Id);
        var optionIds = db.Set<FieldOption>().Where(o => fieldIds.Contains(o.FieldId)).Select(o => o.Id);
        return new ModulePermissionRows(
            await db.Set<GroupProgramPrivilege>().AsNoTracking().Where(p => p.ProgramCode == module.ProgramCode).ToListAsync(ct),
            await db.Set<UserProgramPrivilege>().AsNoTracking().Where(p => p.ProgramCode == module.ProgramCode).ToListAsync(ct),
            await db.Set<ModuleDataScope>().AsNoTracking().Where(s => s.ModuleId == module.Id).ToListAsync(ct),
            await db.Set<FieldPermission>().AsNoTracking().Where(p => fieldIds.Contains(p.FieldId)).ToListAsync(ct),
            await db.Set<FieldOptionScope>().AsNoTracking().Where(s => optionIds.Contains(s.OptionId)).ToListAsync(ct));
    }

    public async Task ReplaceModuleRowsAsync(Module module, ModulePermissionRows rows, CancellationToken ct)
    {
        // 授權寫入邊界的批次入口（權限軸設計 §7.4）：系統代碼一律拒絕、不看許可；其餘要 Authorized（或 Seed、Test）
        if (SystemProgramCodes.All.Contains(module.ProgramCode))
            throw new InvalidOperationException($"系統權限代碼 {module.ProgramCode} 不能經模組權限存檔寫入");
        AuthorizationWriteScope.Demand(AuthorizationBatchEntry.ReplaceModuleRows);
        var fieldIds = db.Set<Field>().Where(f => f.ModuleId == module.Id).Select(f => f.Id);
        var optionIds = db.Set<FieldOption>().Where(o => fieldIds.Contains(o.FieldId)).Select(o => o.Id);
        await db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == module.ProgramCode).ExecuteDeleteAsync(ct);
        await db.Set<UserProgramPrivilege>().Where(p => p.ProgramCode == module.ProgramCode).ExecuteDeleteAsync(ct);
        await db.Set<ModuleDataScope>().Where(s => s.ModuleId == module.Id).ExecuteDeleteAsync(ct);
        await db.Set<FieldPermission>().Where(p => fieldIds.Contains(p.FieldId)).ExecuteDeleteAsync(ct);
        await db.Set<FieldOptionScope>().Where(s => optionIds.Contains(s.OptionId)).ExecuteDeleteAsync(ct);

        // ExecuteDelete 不經變更追蹤；同一個 context 先前寫入的列要放掉，否則新列會撞到相同鍵
        // 只放掉 Unchanged，待寫入的 Added／Modified 不會被默默丟棄
        foreach (var entry in db.ChangeTracker.Entries().Where(e => e.State == EntityState.Unchanged
                     && e.Entity is ProgramPrivilege or ModuleDataScope or FieldPermission or FieldOptionScope).ToList())
            entry.State = EntityState.Detached;

        db.Set<GroupProgramPrivilege>().AddRange(rows.GroupPrivileges);
        db.Set<UserProgramPrivilege>().AddRange(rows.UserPrivileges);
        db.Set<ModuleDataScope>().AddRange(rows.Scopes);
        db.Set<FieldPermission>().AddRange(rows.FieldPermissions);
        db.Set<FieldOptionScope>().AddRange(rows.OptionScopes);
    }

    public async Task<SystemPrivilegeRows> LoadSystemPrivilegeRowsAsync(CancellationToken ct)
    {
        var codes = SystemProgramCodes.All.ToList();
        return new SystemPrivilegeRows(
            await db.Set<GroupProgramPrivilege>().AsNoTracking().Where(p => codes.Contains(p.ProgramCode)).ToListAsync(ct),
            await db.Set<UserProgramPrivilege>().AsNoTracking().Where(p => codes.Contains(p.ProgramCode)).ToListAsync(ct));
    }

    public async Task ReplaceSystemRowsAsync(long? groupId, string? userId, IReadOnlyList<ProgramPrivilege> desired, CancellationToken ct)
    {
        if (desired.Any(d => !SystemProgramCodes.All.Contains(d.ProgramCode)))
            throw new InvalidOperationException("系統權限存檔只能寫系統代碼");
        var codes = SystemProgramCodes.All.ToList();
        List<ProgramPrivilege> existing = groupId is { } g
            ? [.. await db.Set<GroupProgramPrivilege>().Where(p => p.GroupId == g && codes.Contains(p.ProgramCode)).ToListAsync(ct)]
            : [.. await db.Set<UserProgramPrivilege>().Where(p => p.UserId == userId && codes.Contains(p.ProgramCode)).ToListAsync(ct)];
        foreach (var code in codes)
        {
            var have = existing.FirstOrDefault(p => p.ProgramCode == code);
            var want = desired.FirstOrDefault(p => p.ProgramCode == code);
            if (want is null)
            {
                if (have is not null) db.Remove(have);
                continue;
            }
            if (have is null)
            {
                have = groupId is { } id
                    ? new GroupProgramPrivilege { GroupId = id, ProgramCode = code }
                    : new UserProgramPrivilege { UserId = userId!, ProgramCode = code };
                db.Add((object)have);
            }
            (have.CanRead, have.CanAdd, have.CanEdit, have.CanDelete) = (want.CanRead, want.CanAdd, want.CanEdit, want.CanDelete);
            (have.CanPrint, have.CanAmt, have.CanApprove) = (false, false, false);
        }
    }

    private async Task<(AppUser? User, List<long> GroupIds, List<GroupProgramPrivilege> Privileges, UserProgramPrivilege? Personal)>
        LoadProgramAsync(string userId, string programCode, CancellationToken ct)
    {
        var user = await db.Set<AppUser>().AsNoTracking().FirstOrDefaultAsync(u => u.UserId == userId, ct);
        if (user is null) return (null, [], [], null);

        var groupIds = await db.Set<UserGroupMapping>().AsNoTracking()
            .Where(m => m.UserId == userId).Select(m => m.GroupId).ToListAsync(ct);
        var privileges = await db.Set<GroupProgramPrivilege>().AsNoTracking()
            .Where(p => p.ProgramCode == programCode && groupIds.Contains(p.GroupId)).ToListAsync(ct);
        var personal = await db.Set<UserProgramPrivilege>().AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId && p.ProgramCode == programCode, ct);
        return (user, groupIds, privileges, personal);
    }
}
