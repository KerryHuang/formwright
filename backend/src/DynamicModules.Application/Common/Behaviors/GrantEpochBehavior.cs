using DynamicModules.Application.Common.Security;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>每個最外層請求換一代權限結果（<see cref="GrantEpoch"/>，#638）；排在所有行為之前，後面的資格檢查才不會沿用上一個請求的結果。</summary>
public class GrantEpochBehavior<TReq, TRes>(GrantEpoch epoch) : IPipelineBehavior<TReq, TRes>
    where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        using var _ = epoch.Enter();
        return await next();
    }
}
