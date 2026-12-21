using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>
/// 外部資料來源寫一列（tx1a §7.1）：一個交易內先確認排程租約（手動執行沒有），再以系統身分送記錄的新增或修改請求
/// （<see cref="Inner"/> 是 <see cref="IRecordWriteRequest"/>，守衛、檢查、事件、期間鎖定照常跑；巢狀交易併入這一個）。
/// 內層失敗時回它的結果，這個交易整筆回滾。
/// 狀態的可修改群組（gr1 P1-01）：來源的身分「feed:…」不是使用者、解析不到權限輸入，所以不能以系統身分略過群組鎖——
/// 要修改的記錄處於設了群組清單的狀態就拒絕（fail closed），原因照一般寫入被擋寫進執行結果；新增與其他記錄照舊。
/// </summary>
public sealed record ApplyFeedRowRequest(IRequest<ServiceResult> Inner, JobLeaseFence? Fence) : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class ApplyFeedRowHandler(
    ISender sender, ISystemIdentity system, IScheduledJobRepository jobs, IRecordRepository records, IModuleRepository modules)
    : IRequestHandler<ApplyFeedRowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ApplyFeedRowRequest request, CancellationToken ct)
    {
        if (request.Fence is { } fence && !await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct))
            return ServiceResult.Conflict("排程工作的租約已失效", JobLeaseFence.LostCode);
        if (request.Inner is UpdateRecordRequest update && await records.GetAsync(update.Id, ct) is { } record
            && await modules.GetByIdAsync(record.ModuleId, includeChildren: true, ct) is { } module
            && WorkflowService.StateEditGate.GroupsOf(module, RecordValueProcessor.Parse(record.ValuesJson)) is not null)
            return ServiceResult.Forbidden(MessageRef.Of(MessageText.DataFeedStateEditLocked), WorkflowService.StateEditGate.Code);
        using var identity = system.Enter(null);
        return await sender.Send(request.Inner, ct);
    }
}
