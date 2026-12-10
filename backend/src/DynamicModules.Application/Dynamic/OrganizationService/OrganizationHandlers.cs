using System.Text.RegularExpressions;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Text;
using MediatR;

namespace DynamicModules.Application.Dynamic.OrganizationService;

/// <summary>部門輸入驗證與回應組裝（設計 §11.2）。</summary>
public static partial class DepartmentRules
{
    [GeneratedRegex(CodeFormats.ItemCode)]
    private static partial Regex CodePattern();

    public static bool IsValidCode(string? code) => code is not null && CodePattern().IsMatch(code);

    /// <summary>departmentId 自己與所有下級（不含自己）。</summary>
    public static HashSet<long> Descendants(IReadOnlyList<Department> all, long id)
    {
        var children = all.Where(d => d.ParentId is not null).ToLookup(d => d.ParentId!.Value, d => d.Id);
        var result = new HashSet<long>();
        var stack = new Stack<long>(children[id]);
        while (stack.Count > 0)
        {
            var next = stack.Pop();
            if (next == id || !result.Add(next)) continue;
            foreach (var c in children[next]) stack.Push(c);
        }
        return result;
    }

    /// <summary>從樹根算起的層數（樹根是 1）。</summary>
    public static int DepthOf(IReadOnlyDictionary<long, Department> byId, long id)
    {
        var depth = 0;
        var visited = new HashSet<long>();
        for (long? cur = id; cur is { } c && visited.Add(c) && byId.TryGetValue(c, out var d); cur = d.ParentId) depth++;
        return depth;
    }

    /// <summary>以 id 為根的子樹高度（只有自己是 1）。</summary>
    public static int HeightOf(IReadOnlyList<Department> all, long id)
    {
        var children = all.Where(d => d.ParentId is not null).ToLookup(d => d.ParentId!.Value, d => d.Id);
        var visited = new HashSet<long>();
        int Walk(long n) => visited.Add(n) ? 1 + children[n].Select(Walk).DefaultIfEmpty(0).Max() : 0;
        return Walk(id);
    }

    public static DepartmentResponse ToResponse(Department d, IReadOnlyDictionary<string, long> members) =>
        new(d.Id, d.Code, d.NameI18n, d.ParentId, d.ManagerUserId, d.SortOrder, d.Active,
            members.Where(m => m.Value == d.Id).Select(m => m.Key).Order(StringComparer.Ordinal).ToList());
}

/// <summary>
/// 新增與修改共用的驗證；selfId 為 null 是新增；currentManager 是修改前資料庫裡的主管（主管沒變就不重驗，停用後仍可改其他欄位）。
/// currentParentId 是修改前的上級：層數上限（政策 organization.maxDepth）只在新增或改上級時檢查，調低後已超過的部門照常可改其他欄位；循環每次都檢查。
/// </summary>
public sealed class DepartmentValidator(
    IOrganizationRepository org, IPermissionRepository permissions, IPolicyReader policies, RequiredTextGuard requiredText)
{
    public async Task<Dictionary<string, MessageRef[]>> ValidateAsync(
        long? selfId, DepartmentInput input, CancellationToken ct, string? currentManager = null, long? currentParentId = null,
        DynamicModules.Domain.ValueObjects.I18nText? currentName = null)
    {
        var errors = new Dictionary<string, MessageRef[]>();
        var code = input.Code?.Trim();
        if (!DepartmentRules.IsValidCode(code)) errors["code"] = [OrganizationMessages.CodeInvalid];
        else if (await org.CodeExistsAsync(code!, selfId, ct)) errors["code"] = [OrganizationMessages.CodeExists];
        if (requiredText.CheckRef(input.Name, currentName, MessageRef.Of(MessageText.SubjectName)) is { } nameError) errors["name"] = [nameError];
        var checkDepth = selfId is null || input.ParentId != currentParentId;
        if (await ParentErrorAsync(selfId, input.ParentId, checkDepth, ct) is { } parent) errors["parentId"] = [parent];
        if (CreateDepartmentHandler.NullIfBlank(input.ManagerUserId) is { } manager && manager != currentManager
            && await permissions.GetUserAsync(manager, ct) is not { IsActive: true })
            errors["managerUserId"] = [OrganizationMessages.ManagerInvalid];
        return errors;
    }

    private async Task<string?> ParentErrorAsync(long? selfId, long? parentId, bool checkDepth, CancellationToken ct)
    {
        // 根節點：新建的根部門只有 1 層，不必讀政策；把既有部門移到根時父層深度當 0，仍要檢查子樹高度
        if (parentId is null && (selfId is null || !checkDepth)) return null;
        var all = await org.ListAsync(ct);
        var byId = all.ToDictionary(d => d.Id);
        if (parentId is { } pid)
        {
            if (!byId.ContainsKey(pid)) return OrganizationMessages.NotFound;
            if (selfId is { } id && (pid == id || DepartmentRules.Descendants(all, id).Contains(pid))) return OrganizationMessages.Cycle;
        }
        if (!checkDepth) return null;
        var max = await policies.IntAsync(PolicyCatalog.OrganizationMaxDepth, null, ct);
        var height = selfId is { } self ? DepartmentRules.HeightOf(all, self) : 1;
        var parentDepth = parentId is { } p ? DepartmentRules.DepthOf(byId, p) : 0;
        return parentDepth + height > max ? OrganizationMessages.TooDeep(max) : null;
    }
}

public class ListDepartmentsHandler(IOrganizationRepository org) : IRequestHandler<ListDepartmentsRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ListDepartmentsRequest request, CancellationToken ct)
    {
        var members = await org.ListUserDepartmentsAsync(ct);
        return ServiceResult.Success((await org.ListAsync(ct)).Select(d => DepartmentRules.ToResponse(d, members)).ToList());
    }
}

public class ListOrganizationPeopleHandler(IPermissionRepository permissions, IOrganizationRepository org)
    : IRequestHandler<ListOrganizationPeopleRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(ListOrganizationPeopleRequest request, CancellationToken ct)
    {
        var departments = await org.ListUserDepartmentsAsync(ct);
        return ServiceResult.Success((await permissions.ListUsersAsync(ct)).OrderBy(u => u.UserId, StringComparer.Ordinal)
            .Select(u => new OrganizationPersonResponse(u.UserId, u.DisplayName, u.IsActive, departments.TryGetValue(u.UserId, out var d) ? d : null))
            .ToList());
    }
}

public class CreateDepartmentHandler(
    IOrganizationRepository org, DepartmentValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<CreateDepartmentRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(CreateDepartmentRequest request, CancellationToken ct)
    {
        var input = request.Input;
        if (await validator.ValidateAsync(null, input, ct) is { Count: > 0 } errors) return ServiceResult.Invalid(errors);
        var d = new Department
        {
            Code = input.Code.Trim(), NameI18n = input.Name, ParentId = input.ParentId,
            ManagerUserId = NullIfBlank(input.ManagerUserId), SortOrder = input.SortOrder, Active = input.Active
        };
        d.StampCreated(user.UserId, time.Now);
        org.Add(d);
        await uow.CommitAsync(ct);
        return ServiceResult.Created(DepartmentRules.ToResponse(d, new Dictionary<string, long>()));
    }

    internal static string? NullIfBlank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public class UpdateDepartmentHandler(
    IOrganizationRepository org, DepartmentValidator validator, IUnitOfWork uow, ICurrentUser user, IBusinessTime time)
    : IRequestHandler<UpdateDepartmentRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(UpdateDepartmentRequest request, CancellationToken ct)
    {
        var d = await org.GetTrackedAsync(request.Id, ct);
        if (d is null) return ServiceResult.NotFound(OrganizationMessages.NotFound);
        var input = request.Input;
        if (await validator.ValidateAsync(d.Id, input, ct, d.ManagerUserId, d.ParentId, d.NameI18n) is { Count: > 0 } errors) return ServiceResult.Invalid(errors);
        d.Code = input.Code.Trim();
        d.NameI18n = input.Name;   // 整個重新指派，EF 才偵測得到 JSON 欄位變更
        d.ParentId = input.ParentId;
        d.ManagerUserId = CreateDepartmentHandler.NullIfBlank(input.ManagerUserId);
        d.SortOrder = input.SortOrder;
        d.Active = input.Active;
        d.StampModified(user.UserId, time.Now);
        await uow.CommitAsync(ct);
        return ServiceResult.Success(DepartmentRules.ToResponse(d, await org.ListUserDepartmentsAsync(ct)));
    }
}

public class DeleteDepartmentHandler(IOrganizationRepository org, ITaskViewRepository taskViews, IUnitOfWork uow, EntityReferenceGuard references)
    : IRequestHandler<DeleteDepartmentRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(DeleteDepartmentRequest request, CancellationToken ct)
    {
        var d = await org.GetTrackedAsync(request.Id, ct);
        if (d is null) return ServiceResult.NotFound(OrganizationMessages.NotFound);
        var children = await org.CountChildrenAsync(d.Id, ct);
        var members = await org.CountMembersAsync(d.Id, ct);
        if (children + members > 0) return ServiceResult.Conflict(OrganizationMessages.HasDependents(children, members));
        // 被記錄的部門參照欄位引用時不能刪（HRM 設計 §7.1）
        if (await references.BlockIfReferencedAsync(DepartmentReferenceProvider.Key, d.Id, MessageText.DepartmentReferenced,
                EntityReferenceGuard.DepartmentCode, ct) is { } blocked) return blocked;
        // 看板分享給這個部門的對象一併清掉（看板設計 §6.3）
        await taskViews.RemoveSharesToAsync(TaskViewShareKinds.Department, d.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), ct);
        org.Remove(d);
        await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }
}

public class SetUserDepartmentHandler(IOrganizationRepository org, IPermissionRepository permissions, IUnitOfWork uow, FromUserSync fromUser)
    : IRequestHandler<SetUserDepartmentRequest, ServiceResult>
{
    public async Task<ServiceResult> Handle(SetUserDepartmentRequest request, CancellationToken ct)
    {
        if (await permissions.GetUserAsync(request.UserId, ct) is null) return ServiceResult.NotFound(OrganizationMessages.UserNotFound);
        if (request.DepartmentId is { } id)
        {
            var d = await org.GetTrackedAsync(id, ct);
            if (d is null) return Invalid(OrganizationMessages.NotFound);
            if (!d.Active) return Invalid(OrganizationMessages.InactiveDepartment);
        }
        await org.SetUserDepartmentAsync(request.UserId, request.DepartmentId, ct);
        await uow.CommitAsync(ct);
        // 帶入部門的 follow 欄位跟著調動，同一個交易（HRM 設計 §7.2）
        if (await fromUser.SyncAsync([request.UserId], null, ct) > 0) await uow.CommitAsync(ct);
        return ServiceResult.Success();
    }

    private static ServiceResult Invalid(string message) =>
        ServiceResult.Invalid(new Dictionary<string, MessageRef[]> { ["departmentId"] = [message] });
}
