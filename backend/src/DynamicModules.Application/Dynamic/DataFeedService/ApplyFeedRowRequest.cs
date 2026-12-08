using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.DataFeedService;

/// <summary>
/// 外部資料來源寫一列（tx1a §7.1）：一個交易內先確認排程租約（手動執行沒有），再以系統身分送記錄的新增或修改請求
/// （<see cref="Inner"/> 是 <see cref="IRecordWriteRequest"/>，守衛、檢查、事件、期間鎖定照常跑；巢狀交易併入這一個）。
/// 內層失敗時回它的結果，這個交易整筆回滾。
/// </summary>
public sealed record ApplyFeedRowRequest(IRequest<ServiceResult> Inner, JobLeaseFence? Fence) : IRequest<ServiceResult>, ITransactionalRequest;

public sealed class ApplyFeedRowHandler(ISender sender, ISystemIdentity system, IScheduledJobRepository jobs)
    : IRequestHandler<ApplyFeedRowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ApplyFeedRowRequest request, CancellationToken ct)
    {
        if (request.Fence is { } fence && !await jobs.HoldsLeaseAsync(fence.JobKey, fence.Owner, fence.NowUtc, ct))
            return ServiceResult.Conflict("排程工作的租約已失效", JobLeaseFence.LostCode);
        using var identity = system.Enter(null);
        return await sender.Send(request.Inner, ct);
    }
}
