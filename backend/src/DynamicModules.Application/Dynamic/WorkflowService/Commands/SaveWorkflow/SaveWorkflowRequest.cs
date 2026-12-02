using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.WorkflowService.Data;
using MediatR;

namespace DynamicModules.Application.Dynamic.WorkflowService.Commands.SaveWorkflow;

/// <param name="FromPackage">積木包開啟與升級：照輸入寫自動轉移（設計器存檔為 false，自動轉移不能改，s2e §4.9）。只供內部使用。</param>
public record SaveWorkflowRequest(string ModuleKey, WorkflowInput Workflow, bool FromPackage = false)
    : IRequest<ServiceResult>, ITransactionalRequest, IDesignerRequest, IMasterDesignRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("workflow.save", AuditTargets.Module, ModuleKey);
    public IReadOnlyList<MasterDesignTarget> MasterTargets => [new(ModuleKey: ModuleKey)];
    public PermissionAction RequiredDesignerAction => PermissionAction.Edit;
}
