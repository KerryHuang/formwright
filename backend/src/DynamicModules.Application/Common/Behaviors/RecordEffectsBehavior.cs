using DynamicModules.Application.Dynamic.AppService.Integrations;
using MediatR;

namespace DynamicModules.Application.Common.Behaviors;

/// <summary>
/// 寫入後的階段（設計 §2 步驟 8 到 10）。依 <see cref="Order"/> 執行：事件（8）、寫入後盾與履約寫回（9）、自動轉移（10，s2e §4.9）、跨記錄驗證（11）、任務（12）、任務規則（13）。
/// 回傳非 null 就是失敗，整筆回滾（TransactionBehavior 看到非成功的 ServiceResult）。
/// </summary>
public interface IWriteStage
{
    int Order { get; }
    Task<ServiceResult?> RunAsync(CancellationToken ct);
}

/// <summary>放在 Transaction 與 Idempotency 之內，只處理 <see cref="IRecordWriteRequest"/>，對其他請求直接放行。</summary>
public class RecordEffectsBehavior<TReq, TRes>(IEnumerable<IWriteStage> stages, IWriteJournal journal, TemplatePartnerScan templatePartners,
    WriteResponseRefresh refresh, Dynamic.PlanService.PlanRunState plan, Dynamic.EventService.EffectBudget budget)
    : IPipelineBehavior<TReq, TRes> where TReq : notnull
{
    public async Task<TRes> Handle(TReq request, RequestHandlerDelegate<TRes> next, CancellationToken ct)
    {
        var response = await next();
        if (request is not IRecordWriteRequest || response is not ServiceResult { IsSuccess: true } succeeded)
        {
            refresh.Discard(request);
            return response;
        }

        journal.MarkInputEnd();   // handler 的寫入到此為止；之後日誌裡新增的是事件效果
        using var _ = templatePartners.BeginWrite();  // 盤點結果與應用程式清單只在這一筆寫入的各階段之間共用，結束（含例外）就清掉
        foreach (var stage in stages.OrderBy(s => s.Order))
            if (await stage.RunAsync(ct) is { } failure)
            {
                refresh.Discard(request);
                // 計畫執行時超過自動動作的寫入上限：換成說得出和計畫有關的訊息（s4p 設計 §8.2 第 6 點）；其他請求照舊
                if (plan.OutputCount is { } outputs && budget.Max is { } max
                    && (failure.Code == Dynamic.EventService.EventMessages.WriteLimitCode || budget.Refused))
                    return (TRes)(object)Dynamic.PlanService.PlanMessages.TooManyWrites(outputs, max);
                return (TRes)(object)(request is IReversalRequest && stage is Dynamic.CheckService.CheckStage && failure.IsInvalid
                    ? ServiceResult.Conflict(string.Join("；", failure.Errors.SelectMany(e => e.Value)))
                    : failure);
            }
        // 要等各階段跑完才算得準的回應內容（fl1 第四次複審 M5）
        return (TRes)(object)await refresh.ApplyAsync(request, succeeded, ct);
    }
}
