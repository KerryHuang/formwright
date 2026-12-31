using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace DynamicModules.Application.Dynamic.RecordService.Deleted;

/// <summary>
/// 還原一個刪除批次（階段 5 設計 §8.3）。不包交易：主批次先在自己的 scope 與交易提交，之後每筆清空的參照各用一個 scope 與交易接回（D-28）——
/// 追蹤狀態與寫入日誌以 scope 為單位，共用的話前一筆被回滾的寫入會讓後一筆也被擋。
/// </summary>
public sealed record RestoreDeletedBatchRequest(long Id, string? RowVersion) : IRequest<ServiceResult>;

/// <summary>沒接回的參照；只列使用者看得到的記錄與欄位。</summary>
public sealed record SkippedRelink(long RecordId, string ModuleKey, string? Title, string FieldLabel, string Reason);

public sealed record RestoreBatchResponse(long RecordId, string ModuleKey, IReadOnlyList<SkippedRelink> SkippedRelinks, int HiddenSkipped);

public sealed class RestoreDeletedBatchHandler(
    IServiceScopeFactory scopes, IRecordDeleteBatchRepository batches, IModuleRepository modules, IRecordGate gate, IMessageCatalog messages,
    RequestLocale locale, ILogger<RestoreDeletedBatchHandler> logger) : IRequestHandler<RestoreDeletedBatchRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(RestoreDeletedBatchRequest request, CancellationToken ct)
    {
        var restored = await SendAsync(new RestoreBatchRequest(request.Id, request.RowVersion), acknowledged: true, ct);
        if (restored is not { IsSuccess: true, Data: RestoredBatch batch }) return restored;

        // 主批次已經提交、不能再還原一次：使用者這時斷線也要把剩下的接完，不跟著請求取消（#597）
        var skipped = new List<SkippedRelink>();
        var hidden = 0;
        foreach (var cleared in batch.ClearedRefs)
        {
            if (await RelinkAsync(batch.RecordId, cleared) is not { } reason) continue;
            if (await DescribeAsync(cleared, reason) is { } row) skipped.Add(row);
            else hidden++;
        }
        return ServiceResult.Success(new RestoreBatchResponse(batch.RecordId, batch.ModuleKey, skipped, hidden));
    }

    /// <summary>接回成功回 null，否則是原因。主批次已經提交，這裡的例外只算這一筆沒接回，不能讓整個請求看起來失敗。</summary>
    private async Task<string?> RelinkAsync(long restoredId, ClearedRef cleared)
    {
        try
        {
            var result = await SendAsync(new RelinkClearedRefRequest(restoredId, cleared), acknowledged: false, CancellationToken.None);
            if (result.IsSuccess) return null;
            var lc = locale.Current;
            return result.IsInvalid ? string.Join(messages.Get(lc, MessageText.UpgradeDetailSeparator), result.ErrorsIn(messages, lc).SelectMany(e => e.Value)) : result.MessageIn(messages, lc) ?? Failed();
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "還原後接回參照失敗：記錄 {RecordId}、欄位 {FieldId}", cleared.RecordId, cleared.FieldId);
            return Failed();
        }

        string Failed() => MessageRef.Of(MessageText.RelinkFailed).Resolve(messages, locale.Current);
    }

    /// <summary>看不到、或說明時出例外回 null（只算筆數）：同 <see cref="RelinkAsync"/>，不能讓已提交的還原看起來失敗、後面的也不接回。</summary>
    private async Task<SkippedRelink?> DescribeAsync(ClearedRef cleared, string reason)
    {
        var ct = CancellationToken.None;
        try
        {
            if ((await batches.ListAnyAsync([cleared.RecordId], ct)).FirstOrDefault() is not { } record
                || await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct) is not { } module
                || module.Blocks.SelectMany(b => b.Fields).FirstOrDefault(f => f.Id == cleared.FieldId) is not { } field
                || await gate.SeeForMessageAsync(module, record, ct, includeDeleted: true) is not { } seen || !seen.CanSee(field)) return null;
            return new SkippedRelink(record.Id, module.Key, seen.Title, field.LabelI18n.Resolve(locale.Current), reason);
        }
        catch (Exception e)
        {
            logger.LogWarning(e, "還原後說明沒接回的參照失敗：記錄 {RecordId}、欄位 {FieldId}", cleared.RecordId, cleared.FieldId);
            return null;
        }
    }

    /// <param name="acknowledged">使用者確認過的警告只算在他按下的那次還原；接回時的警告不代替使用者確認，一律當成擋住。</param>
    private async Task<ServiceResult> SendAsync(IRequest<ServiceResult> request, bool acknowledged, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        if (!acknowledged) scope.ServiceProvider.GetRequiredService<WriteAcknowledgement>().Clear();
        return await scope.ServiceProvider.GetRequiredService<IMediator>().Send(request, ct);
    }
}
