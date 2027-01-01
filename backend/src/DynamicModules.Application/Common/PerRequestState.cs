using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Application.Common;

/// <summary>
/// 「每個 HTTP 請求一份」的 scoped 狀態。同一個 scope 連續送多個獨立請求時（<see cref="SequentialWriter"/>：匯入、Demo 產生器），
/// 每個請求開始前都要歸零，後一個請求才不會看到前一個的殘留。新增帶狀態的 scoped 服務時實作它並用
/// <see cref="PerRequestStateRegistration.AddPerRequestState{T}"/> 登記；整批共用才對的，寫進 <c>PerRequestStateTests</c> 的名單並附理由。
/// </summary>
public interface IPerRequestState
{
    /// <summary>下一個請求開始：忘掉上一個請求的狀態。</summary>
    void BeginRequest();
}

public static class PerRequestStateRegistration
{
    /// <summary>已註冊的 scoped 服務 <typeparamref name="T"/> 加入每請求歸零清單；實作沒有 <see cref="IPerRequestState"/> 時第一次使用就丟例外。</summary>
    public static IServiceCollection AddPerRequestState<T>(this IServiceCollection services) where T : class =>
        services.AddScoped(sp => (IPerRequestState)sp.GetRequiredService<T>());
}
