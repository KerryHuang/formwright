using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.OrganizationService;

public sealed record DepartmentInput(string Code, I18nText Name, long? ParentId, string? ManagerUserId, int SortOrder, bool Active);

public sealed record DepartmentResponse(
    long Id, string Code, I18nText Name, long? ParentId, string? ManagerUserId, int SortOrder, bool Active, IReadOnlyList<string> MemberUserIds);

/// <summary>組織頁的人員清單（HRM 設計 §7.3）：選主管、調動部門用；不含帳號、群組、權限等管理資訊。</summary>
public sealed record OrganizationPersonResponse(string UserId, string DisplayName, bool IsActive, long? DepartmentId);
