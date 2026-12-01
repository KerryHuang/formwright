using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using MediatR;

namespace DynamicModules.Application.Dynamic.NotificationService;

/// <summary>最新的通知與未讀數；需要時先送 <see cref="EnsureNotificationUpkeepRequest"/>。不是交易型請求：鈴鐺輪詢不搶寫入鎖。</summary>
public record GetNotificationsRequest(int Take = 20) : IRequest<ServiceResult>;

/// <summary>補寫到期提醒、清掉超過保留天數的通知；各來源在交易內以條件式更新蓋戳記，搶到才寫通知（兩條路徑並行也不重複）。</summary>
/// <remarks>
/// 背景排程送來時帶 <paramref name="Fence"/>：交易一開始先確認工作仍持有租約（失效回 Conflict <see cref="JobLeaseFence.LostCode"/>、交易回滾），
/// 再確認這位使用者仍啟用（停用了就什麼都不寫）。讀通知的惰性路徑不帶。
/// </remarks>
public record EnsureNotificationUpkeepRequest(JobLeaseFence? Fence = null) : IRequest<ServiceResult>, ITransactionalRequest;

public record MarkNotificationReadRequest(long Id) : IRequest<ServiceResult>, ITransactionalRequest;

public record MarkAllNotificationsReadRequest() : IRequest<ServiceResult>, ITransactionalRequest;

/// <summary>
/// 下面三個是 AI 通知工具用的請求（#82）。範圍一律是「自己的、種類在 <c>NotificationKinds.AiVisible</c>、在保留天數內」。
/// 分頁列出；純讀，不補提醒也不清舊通知。
/// </summary>
public sealed record GetNotificationPageRequest(bool UnreadOnly, int Page, int PageSize) : IRequest<ServiceResult>;

/// <summary>指定的幾則現在的已讀狀態；任一則不在範圍內回 NotFound。</summary>
public sealed record GetNotificationStatesRequest(IReadOnlyList<long> Ids) : IRequest<ServiceResult>;

/// <summary>只把指定的幾則標為已讀；任一則不在範圍內整批不寫、回 NotFound。<paramref name="Ids"/> 由呼叫端去重並排序。</summary>
public sealed record MarkNotificationsReadRequest(IReadOnlyList<long> Ids) : IRequest<ServiceResult>, IIdempotentRequest;
