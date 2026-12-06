using DynamicModules.Application.Common.Security;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>s2g5 複審建議：ISystemIdentity.Suspend() 在例外、跨 await、巢狀、無操作者時都正確還原。資料虛構。</summary>
public sealed class SystemIdentitySuspendTests
{
    [Fact]
    public void Suspend_ExceptionInside_RestoresStack()
    {
        var s = new SystemIdentity();
        using (s.Enter("owner-a"))
        {
            var act = () =>
            {
                using (s.Suspend())
                {
                    s.Active.Should().BeFalse();
                    throw new InvalidOperationException("模擬查詢失敗");
                }
            };
            act.Should().Throw<InvalidOperationException>();
            s.Active.Should().BeTrue();
            s.OwnerUserId.Should().Be("owner-a");
        }
        s.Active.Should().BeFalse();
    }

    [Fact]
    public async Task Suspend_AcrossAwait_RestoresStack()
    {
        var s = new SystemIdentity();
        using (s.Enter("owner-a"))
        {
            using (s.Suspend())
            {
                await Task.Yield();
                s.Active.Should().BeFalse();
                await Task.Delay(1);
                s.OwnerUserId.Should().BeNull();
            }
            s.OwnerUserId.Should().Be("owner-a");
        }
    }

    [Fact]
    public void Suspend_NestedEnters_RestoresOrderAndInnerEnterIsolated()
    {
        var s = new SystemIdentity();
        using (s.Enter("outer"))
        using (s.Enter("inner"))
        {
            using (s.Suspend())
            {
                s.Active.Should().BeFalse();
                using (s.Enter("during"))
                {
                    s.OwnerUserId.Should().Be("during");
                    using (s.Suspend()) s.Active.Should().BeFalse();
                    s.OwnerUserId.Should().Be("during");
                }
                s.Active.Should().BeFalse();
            }
            s.OwnerUserId.Should().Be("inner");
        }
        s.Active.Should().BeFalse();
    }

    [Fact]
    public void Suspend_NullOwner_StaysActiveAfterRestore()
    {
        var s = new SystemIdentity();
        using (s.Enter(null))
        {
            using (s.Suspend()) s.Active.Should().BeFalse();
            s.Active.Should().BeTrue();
            s.OwnerUserId.Should().BeNull();
        }
    }

    [Fact]
    public void Suspend_NotActive_NoOpAndDisposeTwiceSafe()
    {
        var s = new SystemIdentity();
        var r = s.Suspend();
        s.Active.Should().BeFalse();
        r.Dispose();
        r.Dispose();
        s.Active.Should().BeFalse();
    }
}
