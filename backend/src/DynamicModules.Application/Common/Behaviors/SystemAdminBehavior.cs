using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>
/// 系統管理請求（<see cref="ISystemAdminRequest"/>）限啟用中的系統管理員；組織管理請求（<see cref="IOrganizationAdminRequest"/>）另外放行
/// 「組織管理」持有者（HRM 設計 §7.3）。兩個都宣告時取較嚴的系統管理員。
/// </summary>
public class SystemAdminBehavior<TReq, TRes>(ICurrentUser current, IAccountRepository accounts, IDynamicAccessGuard guard) : IPipelineBehavior<TReq, TRes>
    where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        if (request is not (ISystemAdminRequest or IOrganizationAdminRequest)) return await next();
        if (typeof(TRes) != typeof(ServiceResult))
            throw new InvalidOperationException($"{typeof(TReq).Name} 是系統管理請求，回傳型別必須是 ServiceResult（fail-closed）");

        var user = await accounts.GetTrackedAsync(current.UserId, ct);
        var allowed = user is { IsActive: true, IsSystemAdmin: true }
            || (request is not ISystemAdminRequest && user is { IsActive: true } && await guard.IsOrganizationAdminAsync(ct));
        return allowed ? await next() : (TRes)(object)ServiceResult.Forbidden();
    }
}
