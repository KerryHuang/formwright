using System.Collections.Concurrent;
using System.Runtime.ExceptionServices;
using DynamicModules.Application.Dynamic.McpService.Tools;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Mcp;

/// <summary>AI 設計器寫入的每分鐘上限（mcp3 設計 §7.5）：固定窗計數與跨分鐘交錯（codex 審查 R6）。</summary>
public sealed class McpDesignRateGateTests
{
    private static readonly DateTimeOffset Minute0 = new(2026, 12, 8, 9, 0, 59, TimeSpan.Zero);
    private static readonly DateTimeOffset Minute1 = Minute0.AddSeconds(2);

    /// <summary>只在同步壞掉時用到，避免測試永遠卡住；正常路徑靠事件與執行緒狀態推進，不靠時間。</summary>
    private static readonly TimeSpan HangGuard = TimeSpan.FromMinutes(1);

    /// <summary>每次取時間回下一個預排值；第一個值回傳前停住，直到測試放行。</summary>
    private sealed class StallingClock(params DateTimeOffset[] values) : TimeProvider
    {
        private int _next;
        public readonly ManualResetEventSlim FirstStarted = new(), Resume = new();
        /// <summary>沒等到放行就逾時：交錯已經不是測試排的那個，測試端要判失敗。</summary>
        public volatile bool ResumeTimedOut;

        public override DateTimeOffset GetUtcNow()
        {
            var i = Interlocked.Increment(ref _next) - 1;
            if (i == 0)
            {
                FirstStarted.Set();
                if (!Resume.Wait(HangGuard)) ResumeTimedOut = true;
            }
            return values[Math.Min(i, values.Length - 1)];
        }
    }

    /// <summary>用專屬執行緒：thread pool 被同行程其他測試占滿時，<c>Task.Run</c> 可能好幾秒排不到（#496）。</summary>
    private static Thread StartThread(Action action, ConcurrentQueue<ExceptionDispatchInfo> errors)
    {
        // 例外逸出 Thread 會打掛整個 test host，收起來由測試端重拋
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception e) { errors.Enqueue(ExceptionDispatchInfo.Capture(e)); }
        }) { IsBackground = true };
        thread.Start();
        return thread;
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

    /// <summary>時間倒退（舊分鐘的時間晚到）時算在較新的窗裡，不能清掉它。不驗取時間是否在鎖內；下一個測試驗跨分鐘交錯的計數結果。</summary>
    [Fact]
    public void OlderTimestamp_DoesNotClearNewerWindow()
    {
        var clock = new FixedClock(Minute1);
        var gate = new McpDesignRateGate(clock);

        gate.TryTake(1, 1).Allowed.Should().BeTrue();
        clock.Now = Minute0;
        gate.TryTake(1, 1).Allowed.Should().BeFalse("舊時間不能清掉新窗");
        clock.Now = Minute1;
        gate.TryTake(1, 1).Allowed.Should().BeFalse("新窗的計數要還在");
    }

    /// <summary>
    /// R6：A 在分鐘切換前取了時間、拿鎖前被暫停；B 在新分鐘用完名額；A 恢復時不能把 B 的新窗當成過期刪掉，
    /// 否則同一分鐘的下一個呼叫又能拿到名額。
    /// </summary>
    [Fact]
    public void CrossMinuteInterleaving_DoesNotResetNewerWindow()
    {
        var clock = new StallingClock(Minute0, Minute1, Minute1, Minute1);
        var gate = new McpDesignRateGate(clock);

        var errors = new ConcurrentQueue<ExceptionDispatchInfo>();
        void ThrowWorkerFailure()
        {
            if (errors.TryPeek(out var error)) error.Throw();
        }

        Thread? a = null, b = null;
        bool aStopped = true, bStopped = true;
        try
        {
            a = StartThread(() => gate.TryTake(1, 1), errors);
            var aStalled = clock.FirstStarted.Wait(HangGuard);
            ThrowWorkerFailure();
            aStalled.Should().BeTrue("A 要停在取時間");
            b = StartThread(() => gate.TryTake(1, 1), errors);
            // B 做完（取時間在鎖外的實作）或卡在 A 持有的鎖上（現行實作），交錯才算排好，這時放行 A。
            // 限制：WaitSleepJoin 只表示 B 在等某個東西，不證明等的是這把鎖；前提是 TryTake 取鎖前沒有別的等待。
            // 日後在取鎖前加了等待，A 會太早放行、交錯消失而測試照樣通過，要改這裡的同步方式。
            var bSettled = SpinWait.SpinUntil(
                () => (b.ThreadState & (ThreadState.Stopped | ThreadState.WaitSleepJoin)) != 0, HangGuard);
            ThrowWorkerFailure();
            bSettled.Should().BeTrue("B 要做完或卡在鎖上");
        }
        finally
        {
            // 這裡只放行與回收，不斷言，免得蓋掉 try 裡的原始失敗
            clock.Resume.Set();
            if (a is not null) aStopped = a.Join(HangGuard);
            if (b is not null) bStopped = b.Join(HangGuard);
        }

        ThrowWorkerFailure();
        clock.ResumeTimedOut.Should().BeFalse("A 要停到測試放行為止");
        aStopped.Should().BeTrue();
        bStopped.Should().BeTrue();

        gate.TryTake(1, 1).Allowed.Should().BeFalse("新分鐘的名額已被用掉，交錯不能把它歸零");
    }
}
