using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.Persistence.Repositories.Dynamic;

public class PeriodLockRepository(DynamicDbContext db) : IPeriodLockRepository
{
    public async Task<PeriodLockSnapshot> LoadAsync(CancellationToken ct)
    {
        var groups = await db.Set<PeriodLockGroup>().AsNoTracking().OrderBy(g => g.Id).ToListAsync(ct);
        if (groups.Count == 0) return new PeriodLockSnapshot([], [], []);
        var members = await db.Set<PeriodLockMember>().AsNoTracking().OrderBy(m => m.Id).ToListAsync(ct);
        var grants = await db.Set<PeriodLockGrant>().AsNoTracking().OrderBy(g => g.Id).ToListAsync(ct);
        return new PeriodLockSnapshot(groups, members, grants);
    }

    public Task<PeriodLockGroup?> GetTrackedAsync(string code, CancellationToken ct) =>
        db.Set<PeriodLockGroup>().FirstOrDefaultAsync(g => g.Code == code, ct);

    public Task<List<PeriodLockMember>> ListMembersTrackedAsync(long groupId, CancellationToken ct) =>
        db.Set<PeriodLockMember>().Where(m => m.GroupId == groupId).OrderBy(m => m.Id).ToListAsync(ct);

    public Task<List<PeriodLockGrant>> ListGrantsTrackedAsync(long groupId, CancellationToken ct) =>
        db.Set<PeriodLockGrant>().Where(g => g.GroupId == groupId).OrderBy(g => g.Id).ToListAsync(ct);

    public Task<int> CountAsync(CancellationToken ct) => db.Set<PeriodLockGroup>().CountAsync(ct);

    public async Task<(List<PeriodLockHistory> Items, int Total)> ListHistoryAsync(long groupId, int page, int size, CancellationToken ct)
    {
        var query = db.Set<PeriodLockHistory>().AsNoTracking().Where(h => h.GroupId == groupId);
        var total = await query.CountAsync(ct);
        var items = await query.OrderByDescending(h => h.Id).Skip((page - 1) * size).Take(size).ToListAsync(ct);
        return (items, total);
    }

    public void Add(PeriodLockGroup group) => db.Set<PeriodLockGroup>().Add(group);
    public void AddMember(PeriodLockMember member) => db.Set<PeriodLockMember>().Add(member);
    public void RemoveMember(PeriodLockMember member) => db.Set<PeriodLockMember>().Remove(member);
    public void AddGrant(PeriodLockGrant grant) => db.Set<PeriodLockGrant>().Add(grant);
    public void RemoveGrant(PeriodLockGrant grant) => db.Set<PeriodLockGrant>().Remove(grant);
    public void AddHistory(PeriodLockHistory history) => db.Set<PeriodLockHistory>().Add(history);

    public async Task RemoveGroupAsync(PeriodLockGroup group, CancellationToken ct)
    {
        db.Set<PeriodLockMember>().RemoveRange(await db.Set<PeriodLockMember>().Where(m => m.GroupId == group.Id).ToListAsync(ct));
        db.Set<PeriodLockGrant>().RemoveRange(await db.Set<PeriodLockGrant>().Where(g => g.GroupId == group.Id).ToListAsync(ct));
        db.Set<PeriodLockHistory>().RemoveRange(await db.Set<PeriodLockHistory>().Where(h => h.GroupId == group.Id).ToListAsync(ct));
        db.Set<PeriodLockGroup>().Remove(group);
    }

    public Task<List<PeriodLockGroup>> ListByAppTrackedAsync(long appId, CancellationToken ct) =>
        db.Set<PeriodLockGroup>().Where(g => g.AppId == appId).OrderBy(g => g.Id).ToListAsync(ct);

    public async Task RemoveGrantsOfUserGroupAsync(long userGroupId, CancellationToken ct) =>
        db.Set<PeriodLockGrant>().RemoveRange(await db.Set<PeriodLockGrant>().Where(g => g.UserGroupId == userGroupId).ToListAsync(ct));
}

/// <summary>SQLite 單一寫入者：鎖定與寫入本來就互斥，不必另外取列鎖（s3b 設計 D-06）。</summary>
public sealed class NoPeriodLockRowLocks : IPeriodLockRowLocks
{
    public Task ShareAsync(IReadOnlyCollection<long> groupIds, CancellationToken ct) => Task.CompletedTask;
    public Task ExclusiveAsync(long groupId, CancellationToken ct) => Task.CompletedTask;
}
