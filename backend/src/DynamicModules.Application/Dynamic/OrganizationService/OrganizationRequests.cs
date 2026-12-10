using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Audit;
using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Dynamic.OrganizationService;

/// <summary>登入者都可讀（簽核設計器與使用者選單要用）；增改刪限系統管理員或「組織管理」（HRM 設計 §7.3）。</summary>
public record ListDepartmentsRequest : IRequest<ServiceResult>;

/// <summary>組織頁的人員清單：系統管理員或「組織管理」持有者（選主管、調動部門用，不含帳號管理資訊）。</summary>
public record ListOrganizationPeopleRequest : IRequest<ServiceResult>, IOrganizationAdminRequest;

public record CreateDepartmentRequest(DepartmentInput Input) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("department.create", AuditTargets.Department, Input?.Code);
}

public record UpdateDepartmentRequest(long Id, DepartmentInput Input) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("department.update", AuditTargets.Department, Id);
}

public record DeleteDepartmentRequest(long Id) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("department.delete", AuditTargets.Department, Id);
}

/// <summary>DepartmentId 為 null 代表移除所屬部門。</summary>
public record SetUserDepartmentRequest(string UserId, long? DepartmentId) : IRequest<ServiceResult>, ITransactionalRequest, IOrganizationAdminRequest, IAuditedRequest
{
    public AuditAction Audit => AuditAction.For("department.setUser", AuditTargets.User, UserId);
}
