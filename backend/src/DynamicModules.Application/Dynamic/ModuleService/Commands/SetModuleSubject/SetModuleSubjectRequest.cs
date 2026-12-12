using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Dynamic.ModuleService.Commands.SetModuleSubject;

/// <summary>
/// 設定模組的資料範圍依據（記錄主體，HRM 設計 §8.2、§8.4）：改了立即影響所有人看得到什麼，所以只有「權限設定」持有者與系統管理員能改，
/// 只有設計器權限的人 403（依 U-14）；null＝清掉（回到建立者／建立者現在的部門）。
/// </summary>
public record SetModuleSubjectRequest(string Key, long? PersonFieldId, long? DepartmentFieldId)
    : IRequest<ServiceResult>, ITransactionalRequest, IPermissionAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("permission.subject", AuditTargets.Module, Key);
}
