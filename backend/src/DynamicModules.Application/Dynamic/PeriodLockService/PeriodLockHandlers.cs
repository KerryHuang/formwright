using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.PeriodLocks;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.PeriodLockService;

/// <summary>期間鎖定頁的清單（§12.2）：自己有鎖定或解鎖授權的組，系統管理員看全部；每組帶最近 5 筆歷程。</summary>
public sealed class ListPeriodLocksHandler(
    PeriodLockIndex index, PeriodLockAccess access, IPeriodLockRepository repository, IModuleRepository modules, IBusinessTime time,
    CachedSystemPolicy policies) : IRequestHandler<ListPeriodLocksRequest, ServiceResult>
{
    public const int RecentHistory = 5;

    public async Task<ServiceResult> Handle(ListPeriodLocksRequest request, CancellationToken ct)
    {
        var snapshot = await index.SnapshotAsync(ct);
        var admin = await access.IsAdminAsync(ct);
        var result = new List<PeriodLockGroupDto>();
        foreach (var group in snapshot.Groups.OrderBy(g => g.Code, StringComparer.Ordinal))
        {
            var grants = snapshot.Grants.Where(g => g.GroupId == group.Id).ToList();
            var canLock = await access.CanAsync(group, grants, unlock: false, ct);
            var canUnlock = await access.CanAsync(group, grants, unlock: true, ct);
            if (!admin && !canLock && !canUnlock) continue;
            var members = new List<PeriodLockMemberDto>();
            foreach (var m in snapshot.Members.Where(m => m.GroupId == group.Id).OrderBy(m => m.Id))
                if (await modules.GetByIdAsync(m.ModuleId, includeChildren: true, ct) is { } module
                    && PeriodLockIndex.FieldOf(module, m.DateFieldId) is { } field)
                    members.Add(new PeriodLockMemberDto(module.Key, module.NameI18n, field.Key, field.LabelI18n, field.Config.Required, m.OpenStateOptionIds));
            var (history, _) = await repository.ListHistoryAsync(group.Id, 1, RecentHistory, ct);
            result.Add(new PeriodLockGroupDto(
                group.Code, group.NameI18n, group.LockedThrough, group.AllowOpenRecords, group.AppId is not null, group.RowVersion, members,
                grants.Where(g => g.CanLock).Select(g => g.UserGroupId).ToList(), grants.Where(g => g.CanUnlock).Select(g => g.UserGroupId).ToList(),
                canLock, canUnlock, PeriodLockRules.DefaultLockDate(group.LockedThrough, time.Today), history.Select(h => h.ToDto()).ToList()));
        }
        return ServiceResult.Success(new PeriodLockListResponse(
            result, admin, time.Today, await policies.IntAsync(PolicyCatalog.DesignMaxPeriodLockGroups, ct)));
    }
}

/// <summary>鎖定組與授權：找不到回 404；沒有鎖定也沒有解鎖授權（系統管理員除外）也回 404，不透露存在。</summary>
public sealed class PeriodLockLookup(PeriodLockIndex index, PeriodLockAccess access)
{
    public async Task<(PeriodLockGroup? Group, IReadOnlyList<PeriodLockGrant> Grants, ServiceResult? Failure)> FindAsync(string code, CancellationToken ct)
    {
        var snapshot = await index.SnapshotAsync(ct);
        var group = snapshot.Groups.FirstOrDefault(g => g.Code == code);
        if (group is null) return (null, [], NotFound);
        var grants = snapshot.Grants.Where(g => g.GroupId == group.Id).ToList();
        if (!await access.IsAdminAsync(ct) && !await access.CanAsync(group, grants, false, ct) && !await access.CanAsync(group, grants, true, ct))
            return (null, [], NotFound);
        return (group, grants, null);
    }

    public static ServiceResult NotFound => ServiceResult.NotFound(PeriodLockMessages.Of(MessageText.PeriodLockNotFound));
}

/// <summary>
/// 數一個鎖定組在 (from, to] 之間各成員的筆數（鎖前檢查）。from 為 null 表示從頭算。成員模組或依據欄位找不到就略過（守衛保證存在）。
/// </summary>
public sealed class PeriodLockPreviewer(IModuleRepository modules, PeriodLockCounter counter)
{
    public async Task<PeriodLockPreviewResponse> PreviewAsync(
        PeriodLockGroup group, IEnumerable<PeriodLockMember> members, DateOnly? from, DateOnly to, CancellationToken ct)
    {
        var rows = new List<PeriodLockCountRow>();
        foreach (var m in members.OrderBy(m => m.Id))
        {
            if (await modules.GetByIdAsync(m.ModuleId, includeChildren: true, ct) is not { } module
                || PeriodLockIndex.FieldOf(module, m.DateFieldId) is not { } field) continue;
            var (count, open) = await counter.CountAsync(module, field, m.OpenStateOptionIds, from, to, ct);
            rows.Add(new PeriodLockCountRow(module.Key, module.NameI18n, count, open));
        }
        var openTotal = rows.Sum(r => r.Open);
        return new PeriodLockPreviewResponse(from, to, rows, openTotal, openTotal > 0 && !group.AllowOpenRecords);
    }
}

public sealed class PreviewPeriodLockHandler(PeriodLockLookup lookup, PeriodLockIndex index, PeriodLockPreviewer previewer)
    : IRequestHandler<PreviewPeriodLockRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(PreviewPeriodLockRequest request, CancellationToken ct)
    {
        var (group, _, failure) = await lookup.FindAsync(request.Code, ct);
        if (failure is not null) return failure;
        // 只有往後移才有新增鎖定的記錄；解鎖或不變回空清單
        if (request.Through is not { } to || (group!.LockedThrough is { } current && to <= current))
            return ServiceResult.Success(new PeriodLockPreviewResponse(group!.LockedThrough, request.Through, [], 0, false));
        var members = (await index.SnapshotAsync(ct)).Members.Where(m => m.GroupId == group.Id);
        return ServiceResult.Success(await previewer.PreviewAsync(group, members, group.LockedThrough, to, ct));
    }
}

/// <summary>
/// 鎖定與解鎖（§4.6）。先取鎖定組的排他列鎖（PostgreSQL，D-06）再重讀，RowVersion 不符回 409。
/// 鎖定：不能晚於今天；新舊鎖定日之間有未完成記錄且鎖定組不允許時 409。解鎖：原因必填。兩者都寫歷程與稽核。
/// </summary>
public sealed class SetPeriodLockThroughHandler(
    PeriodLockLookup lookup, PeriodLockIndex index, PeriodLockAccess access, IPeriodLockRepository repository, IPeriodLockRowLocks rowLocks,
    PeriodLockPreviewer previewer, IBusinessTime time, ICurrentUser user, IOperationContext operation, IUnitOfWork uow, AuditContext audit,
    RequestLocale requestLocale) : IRequestHandler<SetPeriodLockThroughRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SetPeriodLockThroughRequest request, CancellationToken ct)
    {
        if (access.IsMcp) return ServiceResult.Forbidden(PeriodLockMessages.Of(MessageText.PeriodLockMcpReadOnly));
        var (found, _, failure) = await lookup.FindAsync(request.Code, ct);
        if (failure is not null) return failure;

        await rowLocks.ExclusiveAsync(found!.Id, ct);
        await index.ReloadAsync(ct);
        var group = await repository.GetTrackedAsync(request.Code, ct);
        if (group is null) return PeriodLockLookup.NotFound;
        if (request.RowVersion != group.RowVersion)
            return ServiceResult.Conflict(PeriodLockMessages.Of(MessageText.PeriodLockStale), "stale");

        var from = group.LockedThrough;
        var to = request.Through;
        if (from == to) return ServiceResult.Invalid("through", PeriodLockMessages.Of(MessageText.PeriodLockUnchanged));
        var locking = to is { } t && (from is null || t > from);
        var grants = (await index.SnapshotAsync(ct)).Grants.Where(g => g.GroupId == group.Id).ToList();
        if (!await access.CanAsync(group, grants, unlock: !locking, ct))
            return ServiceResult.Forbidden(PeriodLockMessages.NoRight(group, unlock: !locking));

        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        if (reason is { Length: > PeriodLockHistory.ReasonMaxLength })
            return ServiceResult.Invalid("reason", MessageRef.Of(MessageText.PeriodLockReasonTooLong, PeriodLockHistory.ReasonMaxLength));
        if (locking)
        {
            if (to > time.Today) return ServiceResult.Invalid("through", PeriodLockMessages.Of(MessageText.PeriodLockFutureDate));
            var members = (await index.SnapshotAsync(ct)).Members.Where(m => m.GroupId == group.Id);
            var preview = await previewer.PreviewAsync(group, members, from, to!.Value, ct);
            if (preview.Blocked) return ServiceResult.ConflictWith(PeriodLockMessages.OpenRecords(preview.OpenTotal), preview, "periodLockOpenRecords");
        }
        else
        {
            if (reason is null) return ServiceResult.Invalid("reason", PeriodLockMessages.Of(MessageText.PeriodLockReasonRequired));
            audit.Action("periodLock.unlock");
        }

        group.LockedThrough = to;
        group.RowVersion = Guid.NewGuid().ToString();
        group.StampModified(user.UserId, time.Now);
        repository.AddHistory(new PeriodLockHistory
        {
            GroupId = group.Id, Action = locking ? PeriodLockHistory.Lock : PeriodLockHistory.Unlock, FromDate = from, ToDate = to,
            Reason = reason, UserId = user.UserId, CreatedTime = time.Now, OperationId = operation.OperationId,
        });
        await uow.CommitAsync(ct);
        await index.ReloadAsync(ct);
        audit.Target(label: group.NameI18n.Resolve(requestLocale.SystemDefault));
        audit.Describe(new { lockedThrough = from }, new { lockedThrough = to });
        if (reason is not null) audit.Detail("reason", reason);
        return ServiceResult.Success(new { group.Code, group.LockedThrough, group.RowVersion });
    }
}

public sealed class GetPeriodLockHistoryHandler(PeriodLockLookup lookup, IPeriodLockRepository repository)
    : IRequestHandler<GetPeriodLockHistoryRequest, ServiceResult>
{
    public const int MaxPageSize = 100;

    public async Task<ServiceResult> Handle(GetPeriodLockHistoryRequest request, CancellationToken ct)
    {
        var (group, _, failure) = await lookup.FindAsync(request.Code, ct);
        if (failure is not null) return failure;
        var (items, total) = await repository.ListHistoryAsync(
            group!.Id, Math.Max(1, request.Page), Math.Clamp(request.PageSize, 1, MaxPageSize), ct);
        return ServiceResult.Success(new PeriodLockHistoryPage(items.Select(h => h.ToDto()).ToList(), total));
    }
}
