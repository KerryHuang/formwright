using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Dynamic.WorkflowService.Commands.DeleteWorkflow;

public class DeleteWorkflowHandler(IModuleRepository modules, IUnitOfWork uow, ICurrentUser user, IBusinessTime time, PendingApprovalGuard pending, LockedDataGuard lockedData,
    WorkflowSaveValidator validator, StateLockGuard stateLocks)
    : IRequestHandler<DeleteWorkflowRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteWorkflowRequest request, CancellationToken ct)
    {
        var module = await modules.GetByKeyAsync(request.ModuleKey, includeChildren: true, ct);
        if (module?.Workflow is not { } workflow) return ServiceResult.NotFound("這個模組沒有狀態流程");
        if (await pending.RejectWorkflowChangeAsync(module, null, ct) is { } pendingApproval) return pendingApproval;
        if (await lockedData.RejectUnlockAsync(module, null, ct) is { } lockedRecords) return lockedRecords;
        // D-05：刪掉狀態機等於停在取消類狀態的記錄都不再是取消類（會重新佔量），同存檔一起擋
        if (await validator.CancelledFlipRecordsAsync(module, null, null, ct) > 0)
            return ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["states"] = [WorkflowMessages.CancelledHasRecords] });
        if (await stateLocks.CheckAsync(module, null, null, null, ct) is { } lockFailure) return lockFailure;
        modules.RemoveWorkflow(workflow);
        module.Workflow = null;
        module.TouchVersion(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}
