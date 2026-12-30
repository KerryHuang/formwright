using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Modules;
using DynamicModules.Domain.Repositories.Dynamic;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>通過 <see cref="DeletedRecordGate"/>：批次、根記錄（不追蹤）與所屬模組（含 Blocks／Fields）。</summary>
public sealed record DeletedBatchAccess(RecordDeleteBatch Batch, Record Root, Module Module);

/// <summary>
/// 以刪除批次編號為入口的守門（階段 5 設計 §8.3），判斷同 <see cref="RecordReadGate.ForActionAsync"/> 之於未刪除的記錄：
/// 有刪除權限而且根記錄在刪除範圍內才通過；看得到但沒有刪除權限 → 403；其餘和批次不存在的回應完全相同（404），不洩漏編號存不存在。
/// </summary>
public sealed class DeletedRecordGate(IRecordDeleteBatchRepository batches, IModuleRepository modules, IDynamicAccessGuard guard, DeletedRetention retention)
{
    public async Task<(DeletedBatchAccess? Access, ServiceResult? Failure)> OpenAsync(long batchId, CancellationToken ct)
    {
        if (await batches.GetAsync(batchId, ct) is not { } batch
            || (await batches.ListAnyAsync([batch.RootRecordId], ct)).FirstOrDefault() is not { } root
            || await modules.GetByIdAsync(batch.ModuleId, includeChildren: true, ct) is not { } module
            || !module.IsReadable() || ModuleRelations.IsDetail(module))
            return (null, RecordReadGate.NotFound());

        var delete = await guard.AuthorizeAsync(module, PermissionAction.Delete, ct);
        if (delete.Permissions is { } d)
            return await batches.InScopeAsync(root, d.Records, ct) ? (new DeletedBatchAccess(batch, root, module), null) : (null, RecordReadGate.NotFound());
        var read = (await guard.AuthorizeAsync(module, PermissionAction.Read, ct)).Permissions;
        if (read is null || !await batches.InScopeAsync(root, read.Records, ct)) return (null, RecordReadGate.NotFound());
        // 模組關閉時誰都沒有刪除權：看得到的人先知道是模組關閉（409），和刪除的順序相同
        return (null, await ModuleGate.RejectUnwritableAsync(module, guard, ct) ?? delete.Denied!);
    }

    /// <summary>這一批現在還能不能還原（只看批次自己的狀態）；可以回 null。先講不會再變的原因，最後才是「請重新整理」。</summary>
    public async Task<ServiceResult?> RejectClosedAsync(RecordDeleteBatch batch, CancellationToken ct)
    {
        if (batch.RestoredUtc is not null) return Blocked(MessageText.RestoreAlready);
        if (batch.Origin == RecordDeleteBatch.EffectOrigin || batch.ReversedUtc is not null) return Blocked(MessageText.RestoreReversed);
        return await retention.ExpiredAsync(batch, ct) ? Blocked(MessageText.RestoreExpired) : null;
    }

    internal static ServiceResult Blocked(string key) => ServiceResult.Conflict(MessageRef.Of(key), key);
}
