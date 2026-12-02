using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.TaskRuleService;
using DynamicModules.Application.Dynamic.TaskService;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic.AutoTransition;

/// <summary>
/// s2e-b1 可行性 V-B7（s2e 設計 §9.3、§10.5 T-34）：自動轉移要在履約寫回（Order 9）之後、檢查之前，所以檢查改 11、任務 12、任務規則 13，
/// Order 10 留給自動轉移階段。
/// </summary>
public class WriteStageOrderTests(TestApp app) : IClassFixture<TestApp>
{
    [Fact]
    public void CheckTaskAndTaskRuleStages_MoveAfterOrder10()
    {
        using var scope = app.Services.CreateScope();
        var stages = scope.ServiceProvider.GetServices<IWriteStage>().ToList();
        stages.OfType<CheckStage>().Single().Order.Should().Be(11);
        stages.OfType<TaskRecordStage>().Single().Order.Should().Be(12);
        stages.OfType<TaskRuleStage>().Single().Order.Should().Be(13);
        stages.Where(s => s.Order == 10).Select(s => s.GetType().Name).Should().BeSubsetOf(["AutoTransitionStage"]);
    }
}
