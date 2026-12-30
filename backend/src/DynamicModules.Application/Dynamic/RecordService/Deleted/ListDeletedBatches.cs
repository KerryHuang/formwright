using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>一個模組的已刪除記錄（回收區，階段 5 設計 §8.2）：一次刪除一列，新到舊。</summary>
public sealed class ListDeletedBatchesRequest : PagedRequest, IRequest<ServiceResult>
{
    public string ModuleKey { get; init; } = "";
}

/// <param name="Title">決定標題的欄位有任何一個看不到時是 null，畫面改顯示記錄編號。</param>
/// <param name="AlsoDeleted">一起刪除的明細與連帶記錄筆數，不含這筆自己。</param>
public sealed record DeletedBatchResponse(
    long Id, long RecordId, string? Title, int AlsoDeleted, string DeletedBy, DateTime DeletedUtc, int DaysLeft, string RowVersion);

public sealed class ListDeletedBatchesHandler(
    IModuleRepository modules, IRecordDeleteBatchRepository batches, IDynamicAccessGuard guard, IRecordGate gate, DeletedRetention retention,
    DeletedBatchPresenter presenter) : IRequestHandler<ListDeletedBatchesRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ListDeletedBatchesRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module is null || !module.IsReadable() || ModuleRelations.IsDetail(module)) return ServiceResult.NotFound(RecordMapper.ModuleNotFound);
        var access = await guard.AuthorizeAsync(module, PermissionAction.Delete, ct);
        if (access.Permissions is not { } perms) return access.Denied!;

        var (page, size) = (Math.Max(1, request.CurrentPage), Math.Max(1, request.PagesSize));
        var after = retention.NowUtc.AddDays(-await retention.DaysAsync(module.Id, ct));
        var (rows, total) = await batches.ListAsync(module.Id, after, perms.Records, page, size, ct);
        var seen = await gate.OpenAsync(module, ct) is { } view
            ? await view.ByIdsWithDeletedAsync(rows.Select(r => r.Root.Id).ToList(), ct) : new Dictionary<long, VisibleRecord>();
        var names = await presenter.UserNamesAsync(ct);
        var items = new List<DeletedBatchResponse>();
        foreach (var row in rows) items.Add(await presenter.ToResponseAsync(row.Batch, seen.GetValueOrDefault(row.Root.Id)?.Title, names, ct));
        return ServiceResult.Success(new PagedResponse<DeletedBatchResponse>(items, total, page, size));
    }
}

/// <summary>批次列的回應形狀；清單與預覽共用。</summary>
public sealed class DeletedBatchPresenter(IPermissionRepository permissions, DeletedRetention retention)
{
    public async Task<IReadOnlyDictionary<string, string>> UserNamesAsync(CancellationToken ct) =>
        (await permissions.ListUsersAsync(ct)).ToDictionary(u => u.UserId, u => u.DisplayName, StringComparer.Ordinal);

    public async Task<DeletedBatchResponse> ToResponseAsync(
        RecordDeleteBatch batch, string? title, IReadOnlyDictionary<string, string> names, CancellationToken ct) =>
        new(batch.Id, batch.RootRecordId, string.IsNullOrEmpty(title) ? null : title, batch.MemberCount - 1,
            names.GetValueOrDefault(batch.DeletedUserId) is { Length: > 0 } name ? name : batch.DeletedUserId,
            batch.DeletedUtc, retention.DaysLeft(await retention.DueAsync(batch, ct)), batch.RowVersion);
}
