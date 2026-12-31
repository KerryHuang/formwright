using DynamicModules.Domain.ValueObjects;
using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

public interface IAccountRepository
{
    /// <summary>以追蹤模式載入使用者，呼叫端修改後由 IUnitOfWork 提交；不存在回 null。</summary>
    /// <summary>追蹤中，只給要改這個帳號的寫入用。判斷資格用 <see cref="GetAsync"/>：已追蹤的那一筆停在先前的值，看不到別人剛撤銷的資格（#600）。</summary>
    Task<AppUser?> GetTrackedAsync(string userId, CancellationToken ct);

    /// <summary>
    /// 不追蹤的快照讀取；不存在回 null。交易外的預查（重新驗證、忘記密碼）用它：同一個 DbContext 之後的 <see cref="GetTrackedAsync"/>
    /// 才會真的讀資料庫，不會拿到預查時已追蹤的舊實體（au1b 審查 M1）。
    /// </summary>
    Task<AppUser?> GetAsync(string userId, CancellationToken ct);

    /// <summary>Demo 一鍵登入清單：啟用中的 admin 排第一，其後是啟用中的示範帳號（依帳號排序）；唯讀。</summary>
    Task<IReadOnlyList<AppUser>> ListDemoLoginAccountsAsync(CancellationToken ct);

    void AddUser(AppUser user);

    Task<bool> UserExistsAsync(string userId, CancellationToken ct);

    /// <summary>這個帳號存在且啟用中；唯讀。</summary>
    Task<bool> IsActiveAsync(string userId, CancellationToken ct);

    /// <summary>啟用中的使用者帳號，依 UserId 排序；唯讀（背景排程逐人補提醒用）。</summary>
    Task<IReadOnlyList<string>> ListActiveUserIdsAsync(CancellationToken ct);

    /// <summary>啟用中的系統管理員人數；在交易內呼叫，判斷「最後一位」才不會被並行請求繞過。</summary>
    Task<int> CountActiveAdminsAsync(CancellationToken ct);

    /// <summary>把使用者的群組成員關係整組換成 groupIds，回傳原本的群組 id（稽核差異用）；寫入由 IUnitOfWork 提交。</summary>
    Task<List<long>> SetMembershipsAsync(string userId, IReadOnlyCollection<long> groupIds, CancellationToken ct);

    /// <summary>groupIds 全部都是存在的群組。</summary>
    Task<bool> GroupsExistAsync(IReadOnlyCollection<long> groupIds, CancellationToken ct);

    /// <summary>以追蹤模式載入群組；不存在回 null。</summary>
    Task<PermissionGroup?> GetGroupTrackedAsync(long groupId, CancellationToken ct);

    void AddGroup(PermissionGroup group);

    /// <summary>該語系已有群組用同名（忽略大小寫）；excludeId 排除自己（改名用）。</summary>
    Task<bool> GroupNameExistsAsync(string locale, string name, long? excludeId, CancellationToken ct);

    /// <summary>userIds 全部都是存在的使用者。</summary>
    Task<bool> UsersExistAsync(IReadOnlyCollection<string> userIds, CancellationToken ct);

    /// <summary>使用者 id → 顯示名；不存在的 id 不在結果裡。</summary>
    Task<Dictionary<string, string>> GetDisplayNamesAsync(IReadOnlyCollection<string> userIds, CancellationToken ct);

    /// <summary>把群組的成員整組換成 userIds，回傳原本的成員（稽核差異用）；寫入由 IUnitOfWork 提交。</summary>
    Task<List<string>> SetGroupMembersAsync(long groupId, IReadOnlyCollection<string> userIds, CancellationToken ct);

    /// <summary>刪除群組前的影響統計；名稱以 <paramref name="lc"/>（請求語系＋退回鏈，由 handler 傳入）解析。</summary>
    Task<GroupImpact> GetGroupImpactAsync(long groupId, LocaleContext lc, CancellationToken ct);

    /// <summary>明確刪除成員對應、模組授權、欄位例外、資料範圍、選項範圍、報表分享、儀表板指派與群組本身（無 FK cascade）；寫入由 IUnitOfWork 提交。</summary>
    Task DeleteGroupAsync(PermissionGroup group, CancellationToken ct);
}

public record BlockingOption(string Module, string Field, string Option);

/// <summary>Reports、Dashboards 是分享或指派給這個群組的報表與儀表板名稱，依呼叫端給的語系解析。</summary>
public record GroupImpact(
    int MemberCount, List<string> Modules, int FieldPermissionCount, int DataScopeCount, List<BlockingOption> BlockingOptions, List<string> Reports,
    List<string> Dashboards);
