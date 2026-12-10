using DynamicModules.Domain.Entities.Dynamic;

namespace DynamicModules.Domain.Repositories.Dynamic;

/// <summary>期間鎖定的全部定義（不追蹤）：鎖定組、成員、授權。表很小，一個請求讀一次（s3b 設計 §4.5「快取」）。</summary>
public sealed record PeriodLockSnapshot(
    IReadOnlyList<PeriodLockGroup> Groups, IReadOnlyList<PeriodLockMember> Members, IReadOnlyList<PeriodLockGrant> Grants);

/// <summary>期間鎖定（s3b 設計 §4.2）。刪除一律逐列追蹤刪除，不用批次指令（授權表 <c>Dynamic_PeriodLockGrant</c> 走寫入許可）。</summary>
public interface IPeriodLockRepository
{
    Task<PeriodLockSnapshot> LoadAsync(CancellationToken ct);

    /// <summary>追蹤中的鎖定組；沒有回 null。</summary>
    Task<PeriodLockGroup?> GetTrackedAsync(string code, CancellationToken ct);

    Task<List<PeriodLockMember>> ListMembersTrackedAsync(long groupId, CancellationToken ct);

    Task<List<PeriodLockGrant>> ListGrantsTrackedAsync(long groupId, CancellationToken ct);

    Task<int> CountAsync(CancellationToken ct);

    /// <summary>新到舊，分頁；回傳 (這頁, 總筆數)。</summary>
    Task<(List<PeriodLockHistory> Items, int Total)> ListHistoryAsync(long groupId, int page, int size, CancellationToken ct);

    void Add(PeriodLockGroup group);
    void AddMember(PeriodLockMember member);
    void RemoveMember(PeriodLockMember member);
    void AddGrant(PeriodLockGrant grant);
    void RemoveGrant(PeriodLockGrant grant);
    void AddHistory(PeriodLockHistory history);

    /// <summary>刪除鎖定組與它的成員、授權、歷程（追蹤刪除，呼叫端存檔）。</summary>
    Task RemoveGroupAsync(PeriodLockGroup group, CancellationToken ct);

    /// <summary>某個應用程式宣告的鎖定組（追蹤）。</summary>
    Task<List<PeriodLockGroup>> ListByAppTrackedAsync(long appId, CancellationToken ct);

    /// <summary>使用者群組被刪除時移除它的授權（追蹤刪除，呼叫端存檔）；不移除的話之後重用同一個 Id 的群組會繼承授權。</summary>
    Task RemoveGrantsOfUserGroupAsync(long userGroupId, CancellationToken ct);
}

/// <summary>
/// 鎖定組列的列鎖（s3b 設計 D-06）：寫入後盾以共享鎖讀、鎖定與解鎖以排他鎖取同一列，鎖定與寫入兩者之一先完成、另一個看到結果。
/// PostgreSQL 是 <c>FOR SHARE</c>／<c>FOR UPDATE</c>；SQLite 單一寫入者，不必另外鎖（no-op）。呼叫時一定在交易內。
/// </summary>
public interface IPeriodLockRowLocks
{
    Task ShareAsync(IReadOnlyCollection<long> groupIds, CancellationToken ct);
    Task ExclusiveAsync(long groupId, CancellationToken ct);
}
