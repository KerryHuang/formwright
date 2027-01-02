using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>
/// 每個最外層請求換一代權限結果（<see cref="GrantEpoch"/>，#638）；排在所有行為之前，後面的資格檢查才不會沿用上一個請求的結果。
/// 換代時一起放掉追蹤中的模組定義（<see cref="IUnitOfWork.ForgetDefinitions"/>）：入口、寫入、落盤後的檢查都重讀到資料庫現在的同一份。
/// 進入時放（請求之前直接用服務讀到的），離開時也放（請求之間直接用服務的人；回滾的請求留下的值也不會被沿用）。請求裡再送的請求不放。
/// </summary>
public class GrantEpochBehavior<TReq, TRes>(GrantEpoch epoch, IUnitOfWork uow) : IPipelineBehavior<TReq, TRes>
    where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        var outermost = epoch.Idle;
        if (outermost) uow.ForgetDefinitions();
        using var _ = epoch.Enter();
        var response = await next();
        if (outermost) uow.ForgetDefinitions();
        return response;
    }
}
