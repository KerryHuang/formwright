using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>
/// 管理類寫入在交易之內再查一次資格（#569）：<see cref="SystemAdminBehavior{TReq,TRes}"/> 與 <see cref="PermissionAdminBehavior{TReq,TRes}"/>
/// 在交易之外，等寫入鎖的期間資格可能已經被別人撤銷。拿到鎖之後沒有人能再改，這裡查到的就是寫入當下的狀態；
/// 不符回同樣的 403，由 <see cref="TransactionBehavior{TReq,TRes}"/> 回滾。巢狀請求也查：外層不一定是管理請求。
/// 使用者要用不追蹤的讀取：同一個 DbContext 已經追蹤的那一筆停在交易之前的值。
/// </summary>
public class AdminRecheckBehavior<TReq, TRes>(
    ICurrentUser current, IAccountRepository accounts, IDynamicAccessGuard guard, PermissionAdminGate gate) : IPipelineBehavior<TReq, TRes>
    where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        if (request is not ITransactionalRequest) return await next();
        if (request is ISystemAdminRequest or IOrganizationAdminRequest
            && !await SystemAdminCheck.AllowedAsync(request, await accounts.GetAsync(current.UserId, ct), guard, ct))
            return (TRes)(object)ServiceResult.Forbidden();
        if (request is IPermissionAdminRequest && await gate.CheckAsync(ct) is var check and not PermissionAdminCheck.Allowed)
            return (TRes)(object)PermissionAdminGate.Denied(check);
        return await next();
    }
}

/// <summary>系統管理與組織管理請求的資格；交易外（<see cref="SystemAdminBehavior{TReq,TRes}"/>）、交易內，與自己分批開交易的清附件共用。</summary>
internal static class SystemAdminCheck
{
    /// <summary>兩個都宣告時取較嚴的系統管理員。</summary>
    public static async Task<bool> AllowedAsync(object request, AppUser? user, IDynamicAccessGuard guard, CancellationToken ct) =>
        user is { IsActive: true, IsSystemAdmin: true }
        || (request is not ISystemAdminRequest && user is { IsActive: true } && await guard.IsOrganizationAdminAsync(ct));
}
