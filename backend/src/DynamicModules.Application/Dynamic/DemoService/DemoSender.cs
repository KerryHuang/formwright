using MediatR;

namespace DynamicModules.Application.Dynamic.DemoService;

/// <summary>
/// 傳給 Demo 步驟的 ISender：每個請求送出前先呼叫 <paramref name="beforeEach"/>（DemoStructure 的 BeginStep），
/// 讓步驟 lambda 內連送的多個請求也像各自獨立的請求（寫入日誌、事件額度、追蹤中的實體都歸零）。
/// 不然同一步內「建立」再「過帳」的日誌會合併成一次 Added，過帳的 transition 事件不觸發（#257）。
/// </summary>
public sealed class DemoSender(ISender inner, Action beforeEach) : ISender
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
