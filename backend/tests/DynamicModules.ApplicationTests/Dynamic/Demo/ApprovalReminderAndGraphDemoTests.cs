using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.NotificationService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>預置簽核單示範得到的兩件事：逾期通知（#55）與順序流程的進度圖（#58）。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class ApprovalReminderAndGraphDemoTests(DemoGeneratedFixture fx)
{
    /// <summary>#55：預置停在第二關的大額單第 2 關期限已過，manager01 讀通知時補上「簽核逾期」。</summary>
    [Fact]
    public async Task Demo_Manager01_GetsOverdueNotice_OnFirstRead()
    {
        fx.Generated();
        await using var host = await DemoSnapshot.CreateHostAsync();
        using var _ = ActingScope.Begin("manager01");

        var read = await host.Send(new EnsureNotificationUpkeepRequest());

        read.IsSuccess.Should().BeTrue(read.Message);
        (await host.Db.Context.Set<Notification>().AsNoTracking()
            .Where(n => n.UserId == "manager01" && n.Kind == NotificationKinds.ApprovalOverdue).CountAsync()).Should().Be(1);
    }

    /// <summary>#58：Demo 裡一條直線的順序流程，單據簽核回應照樣帶進度圖。</summary>
    [Fact]
    public async Task Demo_SequentialApproval_HasProgressGraph()
    {
        fx.Generated();
        var db = fx.Host.Db.Context;
        var large = await db.Set<ApprovalFlow>().AsNoTracking().SingleAsync(f => f.Key == "inv-po-large");
        var instance = await db.Set<ApprovalInstance>().AsNoTracking()
            .SingleAsync(i => i.FlowId == large.Id && i.Status == ApprovalInstanceStatus.Pending);

        var r = await fx.As("admin", new GetRecordApprovalRequest(instance.RecordId));

        var graph = ((RecordApprovalResponse)r.Data!).Current!.Graph;
        graph.Should().NotBeNull();
        graph!.Nodes.Select(n => n.Kind).Should().Contain("approval").And.NotContain("fork", "這條流程沒有分支");
    }
}
