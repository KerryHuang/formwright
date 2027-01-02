using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>
/// 誰能鎖定、解鎖（s3b 設計 §4.7、U-04）：鎖定組各有兩份群組名單，屬於任一群組就可以；系統管理員由政策 <c>periodLock.adminOverride</c> 決定。
/// 不 fail-open：帳號停用、讀不到、AI 連線一律不可以；名單裡的群組被刪掉就少一個人有權。
/// </summary>
public sealed class PeriodLockAccess(ICurrentUser user, IPermissionRepository permissions, CachedSystemPolicy policies, IRequestChannel channel, GrantEpoch epoch)
{
    private (int, int)? _seen;
    private (bool Admin, IReadOnlySet<long> Groups)? _who;

    public bool IsMcp => channel.Channel == RequestChannel.Mcp;

    /// <summary>授權重讀時（取得列鎖之後）群組也要重讀，兩份才是同一時點。</summary>
    public void Forget() => _who = null;

    public async Task<(bool Admin, IReadOnlySet<long> Groups)> WhoAsync(CancellationToken ct)
    {
        if (epoch.Moved(ref _seen)) _who = null;
        if (_who is { } cached) return cached;
        var inputs = await permissions.LoadProgramInputsAsync(user.UserId, SystemProgramCodes.PermissionAdmin, ct);
        _who = inputs is { User.IsActive: true } ? (inputs.User.IsSystemAdmin, inputs.GroupIds.ToHashSet()) : (false, new HashSet<long>());
        return _who.Value;
    }

    /// <summary>系統管理員（帳號啟用中），不看政策；定義只有系統管理員能改（D-09）。</summary>
    public async Task<bool> IsAdminAsync(CancellationToken ct) => !IsMcp && (await WhoAsync(ct)).Admin;

    /// <summary>看得到期間鎖定頁（選單依此顯示，§12.2）：系統管理員，或屬於任一鎖定組的可鎖定、可解鎖群組。</summary>
    public async Task<bool> CanSeePageAsync(IEnumerable<PeriodLockGrant> grants, CancellationToken ct)
    {
        if (IsMcp) return false;
        var (admin, groups) = await WhoAsync(ct);
        return admin || grants.Any(g => (g.CanLock || g.CanUnlock) && groups.Contains(g.UserGroupId));
    }

    public async Task<bool> CanAsync(PeriodLockGroup group, IEnumerable<PeriodLockGrant> grants, bool unlock, CancellationToken ct)
    {
        if (IsMcp) return false;
        var (admin, groups) = await WhoAsync(ct);
        if (admin && await policies.BoolAsync(PolicyCatalog.PeriodLockAdminOverride, ct)) return true;
        return grants.Any(g => g.GroupId == group.Id && groups.Contains(g.UserGroupId) && (unlock ? g.CanUnlock : g.CanLock));
    }
}
