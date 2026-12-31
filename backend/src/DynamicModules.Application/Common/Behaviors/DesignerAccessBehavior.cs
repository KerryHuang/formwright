using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

public class DesignerAccessBehavior<TReq, TRes>(IDynamicAccessGuard guard) : IPipelineBehavior<TReq, TRes>
    where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        if (request is not IDesignerRequest) return await next();
        if (typeof(TRes) != typeof(ServiceResult))
            throw new InvalidOperationException($"{typeof(TReq).Name} 是設計器請求，回傳型別必須是 ServiceResult（fail-closed）");

        return await DesignerCheck.AllowedAsync(request, guard, ct) ? await next() : (TRes)(object)ServiceResult.Forbidden();
    }
}

/// <summary>設計器請求的資格；交易外（<see cref="DesignerAccessBehavior{TReq,TRes}"/>）與交易內（<see cref="AdminRecheckBehavior{TReq,TRes}"/>）共用。</summary>
internal static class DesignerCheck
{
    /// <summary>不是設計器請求時不管，回 true。</summary>
    public static async Task<bool> AllowedAsync(object request, IDynamicAccessGuard guard, CancellationToken ct) =>
        request is not IDesignerRequest designer || (await guard.DesignerActionsAsync(ct)).Contains(designer.RequiredDesignerAction);
}
