using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.Application.Common;

/// <summary>
/// 連續寫入的一步：執行時才組請求（後一步要用前一步的結果就自己重讀），只拿得到包過的 sender。
/// <paramref name="UserId"/> 有值時這一步以那個使用者的身分執行，<paramref name="At"/> 是那一步的營運時間（null 沿用外層）。
/// </summary>
public sealed record SequentialStep(Func<ISender, CancellationToken, Task<ServiceResult>> Run, string? UserId = null, DateTime? At = null);

/// <summary>停在第幾步（0 起算）與那一步原本的失敗結果。</summary>
public sealed record SequentialFailure(int Index, ServiceResult Result);

/// <summary>
/// 連續寫入執行器（匯入設計 §4 C-01）：在呼叫端的同一個交易、同一個 DI scope 內依序送出一串請求，每個請求都走完整的寫入管線，
/// 和使用者一筆一筆存相同；任一步失敗就停，由外層回滾。Demo 產生器與匯入共用。
/// 外層請求不能是 <see cref="IRecordWriteRequest"/>：寫入後階段已在每個內層請求跑過，外層再跑一次會重播最後一步的日誌。
/// </summary>
public sealed class SequentialWriter(
    ISender sender, IUnitOfWork uow, IWriteJournal journal, EffectBudget budget, ApprovalWriteContext approvalContext, ApprovalLockService approvalLock,
    AttachmentUploadTracker uploadTracker, TaskVisibilityService taskVisibility, TaskReportSource taskReports)
{
    private ISender? _wrapped;

    /// <summary>每個請求送出前都先歸零的 sender。</summary>
    public ISender Sender => _wrapped ??= new SequentialSender(sender, BeginRequest);

    /// <summary>把「每個 HTTP 請求一份」的 scoped 狀態歸零；執行器每個請求前與測試的每次請求共用這一份清單。</summary>
    public static void ResetPerRequestState(IWriteJournal journal, EffectBudget budget,
        ApprovalWriteContext approvalContext, ApprovalLockService approvalLock,
        AttachmentUploadTracker uploadTracker, TaskVisibilityService taskVisibility, TaskReportSource taskReports)
    {
        journal.Clear();
        budget.Reset();
        approvalContext.Clear();
        approvalLock.Reset();
        uploadTracker.Forget();
        taskVisibility.Reset();
        taskReports.Reset();
    }

    /// <summary>下一個請求開始：歸零每請求狀態，放掉追蹤中的實體（累積下來每次存檔都要掃一遍，#200）；先前拿到的實體之後只能讀、不能改。</summary>
    public void BeginRequest()
    {
        ResetPerRequestState(journal, budget, approvalContext, approvalLock, uploadTracker, taskVisibility, taskReports);
        uow.Discard();
    }

    /// <returns>全部成功回 null。</returns>
    public Task<SequentialFailure?> RunAsync(IEnumerable<SequentialStep> steps, CancellationToken ct, Action<int>? stepDone = null) =>
        RunAsync(Sender, BeginRequest, steps, ct, stepDone);

    /// <summary>給已經拿著包過的 sender 的呼叫端（Demo 時間軸）；<paramref name="beginStep"/> 在每一步開始前呼叫。</summary>
    public static async Task<SequentialFailure?> RunAsync(
        ISender sender, Action? beginStep, IEnumerable<SequentialStep> steps, CancellationToken ct, Action<int>? stepDone = null)
    {
        var index = 0;
        foreach (var step in steps)
        {
            ct.ThrowIfCancellationRequested();
            beginStep?.Invoke();
            ServiceResult result;
            using (step.UserId is { } user ? ActingScope.Begin(user, step.At) : null)
                result = await step.Run(sender, ct);
            if (!result.IsSuccess) return new SequentialFailure(index, result);
            index++;
            stepDone?.Invoke(index);
        }
        return null;
    }
}

/// <summary>
/// 每個請求送出前先呼叫 <paramref name="beforeEach"/>：同一步內連送的多個請求也像各自獨立的請求。
/// 不然同一步內「建立」再「過帳」的寫入日誌會合併成一次新增，過帳的 transition 事件不觸發（#257）。
/// </summary>
public sealed class SequentialSender(ISender inner, Action beforeEach) : ISender
{
    public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        beforeEach();
        return inner.Send(request, cancellationToken);
    }

    public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest
    {
        beforeEach();
        return inner.Send(request, cancellationToken);
    }

    public Task<object?> Send(object request, CancellationToken cancellationToken = default)
    {
        beforeEach();
        return inner.Send(request, cancellationToken);
    }

    public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default)
    {
        beforeEach();
        return inner.CreateStream(request, cancellationToken);
    }

    public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default)
    {
        beforeEach();
        return inner.CreateStream(request, cancellationToken);
    }
}
