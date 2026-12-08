using DynamicModules.Application.Dynamic.McpService.Tools;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>AI 設計器寫入的每分鐘上限（mcp3 設計 §7.5）：固定窗計數與跨分鐘交錯（codex 審查 R6）。</summary>
public sealed class McpDesignRateGateTests
{
    private static readonly DateTimeOffset Minute0 = new(2026, 12, 8, 9, 0, 59, TimeSpan.Zero);
    private static readonly DateTimeOffset Minute1 = Minute0.AddSeconds(2);

    /// <summary>每次取時間回下一個預排值；第一個值回傳前停住，最多等另一個執行緒做完（或逾時）。</summary>
    private sealed class StallingClock(params DateTimeOffset[] values) : TimeProvider
    {
        private int _next;
        public readonly ManualResetEventSlim FirstStarted = new(), OthersDone = new();

        public override DateTimeOffset GetUtcNow()
        {
            var i = Interlocked.Increment(ref _next) - 1;
            if (i == 0)
            {
                FirstStarted.Set();
                OthersDone.Wait(TimeSpan.FromMilliseconds(500));
            }
            return values[Math.Min(i, values.Length - 1)];
        }
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public void SameMinute_LimitThenRetryAfter()
    {
        var clock = new FixedClock(Minute1);
        var gate = new McpDesignRateGate(clock);

        gate.TryTake(1, 2).Allowed.Should().BeTrue();
        gate.TryTake(1, 2).Allowed.Should().BeTrue();
        var denied = gate.TryTake(1, 2);
        denied.Allowed.Should().BeFalse();
        denied.RetryAfterSeconds.Should().BeInRange(1, 60);
        gate.TryTake(2, 2).Allowed.Should().BeTrue("別的權杖另計");

        clock.Now = Minute1.AddMinutes(1);
        gate.TryTake(1, 2).Allowed.Should().BeTrue("下一分鐘重新計");
        gate.TrackedTokenCount.Should().Be(1, "過了的窗清掉");
    }

    /// <summary>
    /// R6：A 在分鐘切換前取了時間、拿鎖前被暫停；B 在新分鐘用完名額；A 恢復時不能把 B 的新窗當成過期刪掉，
    /// 否則同一分鐘的下一個呼叫又能拿到名額。
    /// </summary>
    [Fact]
    public async Task CrossMinuteInterleaving_DoesNotResetNewerWindow()
    {
        var clock = new StallingClock(Minute0, Minute1, Minute1, Minute1);
        var gate = new McpDesignRateGate(clock);

        var a = Task.Run(() => gate.TryTake(1, 1));
        clock.FirstStarted.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue();
        var b = Task.Run(() => gate.TryTake(1, 1));
        await Task.Delay(100);
        clock.OthersDone.Set();
        await Task.WhenAll(a, b);

        gate.TryTake(1, 1).Allowed.Should().BeFalse("新分鐘的名額已被用掉，交錯不能把它歸零");
    }
}
