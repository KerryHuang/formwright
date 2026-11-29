using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.DomainTests.Modules;

/// <summary>狀態機的取消類狀態（pb1 設計 D-04）：只有標了 Cancelled 的狀態算，沒有值、不在狀態列都不算。</summary>
public class WorkflowCancelledTests
{
    private static Workflow Wf() => new()
    {
        StatusFieldId = 7, InitialOptionId = 1,
        States = [new WorkflowState(1), new WorkflowState(2, ReadOnly: true), new WorkflowState(3, ReadOnly: true, Cancelled: true)]
    };

    private static Dictionary<string, JsonElement?> Values(string? status) =>
        new() { ["f_7"] = status is null ? null : JsonSerializer.SerializeToElement(status) };

    [Fact]
    public void IsCancelledState_ReturnsTrueOnlyForFlaggedState()
    {
        var wf = Wf();
        wf.IsCancelledState(3).Should().BeTrue();
        wf.IsCancelledState(2).Should().BeFalse("唯讀但不是取消類");
        wf.IsCancelledState(1).Should().BeFalse();
        wf.IsCancelledState(null).Should().BeFalse();
        wf.IsCancelledState(99).Should().BeFalse("不在狀態列");
    }

    [Fact]
    public void IsCancelled_ReadsStatusField()
    {
        var wf = Wf();
        wf.IsCancelled(Values("opt_3")).Should().BeTrue();
        wf.IsCancelled(Values("opt_2")).Should().BeFalse();
        wf.IsCancelled(Values(null)).Should().BeFalse();
        wf.IsCancelled(new Dictionary<string, JsonElement?>()).Should().BeFalse();
    }
}
