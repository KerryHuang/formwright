using DynamicModules.Application.Common;
using FluentAssertions;
using MediatR;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>連續寫入執行器（im1 設計 §4 C-01、T-IM06）：停在哪一步、每步與每個請求前的歸零。整條管線的行為在匯入與 Demo 的測試。</summary>
public class SequentialWriterTests
{
    private sealed record Ping : IRequest<ServiceResult>;

    private sealed class Inner(List<string> log) : ISender
    {
        public Task<TResponse> Send<TResponse>(IRequest<TResponse> request, CancellationToken cancellationToken = default)
        {
            log.Add("send");
            return Task.FromResult((TResponse)(object)ServiceResult.Success());
        }

        public Task Send<TRequest>(TRequest request, CancellationToken cancellationToken = default) where TRequest : IRequest => throw new NotSupportedException();
        public Task<object?> Send(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<TResponse> CreateStream<TResponse>(IStreamRequest<TResponse> request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public IAsyncEnumerable<object?> CreateStream(object request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    /// <summary>有沒有回報進度都要指到真正失敗的那一步：匯入靠它換算行號。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Stops_at_the_failing_step_and_reports_its_index(bool withProgress)
    {
        List<int> ran = [], done = [];
        var failure = ServiceResult.Conflict("第三步失敗");
        var steps = Enumerable.Range(0, 5).Select(i => new SequentialStep((_, _) =>
        {
            ran.Add(i);
            return Task.FromResult(i == 2 ? failure : ServiceResult.Success());
        }));

        var stopped = await SequentialWriter.RunAsync(new Inner([]), null, steps, CancellationToken.None, withProgress ? done.Add : null);

        stopped!.Index.Should().Be(2);
        stopped.Result.Should().BeSameAs(failure);
        ran.Should().Equal(0, 1, 2);
        done.Should().Equal(withProgress ? [1, 2] : []);
    }

    [Fact]
    public async Task Resets_before_every_step_and_every_request_inside_it()
    {
        List<string> log = [];
        var sender = new SequentialSender(new Inner(log), () => log.Add("reset"));
        var step = new SequentialStep(async (s, ct) =>
        {
            await s.Send(new Ping(), ct);
            return await s.Send(new Ping(), ct);
        });

        (await SequentialWriter.RunAsync(sender, () => log.Add("step"), [step, step], CancellationToken.None)).Should().BeNull();

        log.Should().Equal("step", "reset", "send", "reset", "send", "step", "reset", "send", "reset", "send");
    }
}
