using DynamicModules.Application.Common;
using MediatR;

namespace DynamicModules.Application.Dynamic.DeleteService.Queries.CheckDelete;

/// <summary>擋下項目經 <see cref="DeleteSourceMask"/> 遮罩呼叫者看不到的引用來源（#279）；MCP 刪除預演也送這個預檢，共用同一份遮罩。</summary>
public class CheckDeleteHandler(DeletePlanner planner, DeleteSourceMask mask) : IRequestHandler<CheckDeleteRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CheckDeleteRequest request, CancellationToken ct)
    {
        var plan = await planner.PlanAsync(request.Target, request.Key, request.Id, ct);
        return plan is null
            ? ServiceResult.NotFound(DeleteMessages.NotFound(request.Target))
            : ServiceResult.Success(await mask.ApplyAsync(plan.Check, plan.FieldIds, ct));
    }
}
