using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ApprovalService;
using DynamicModules.Application.Dynamic.NotificationService;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.ApplicationTests.Dynamic.Approvals.ApprovalGraphTestKit;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>
/// 簽核結束或待簽不再屬於某人時，收回（標已讀）那個實例發給他、還沒讀的「待簽」類通知（#193）。
/// 結果、知會類通知與別張單的通知不動。發起人 buyer1。
/// </summary>
[Trait("Category", "Postgres")]
public class ApprovalNoticeRetractTests : ApprovalTestBase
{
    protected override bool ScopePerRequest => true;

    /// <summary>start → fork f → 分支 a（fin1）、b（buyer2）→ join j → end。</summary>
    private static ApprovalDefinition ForkJoin(string joinMode = ApprovalModes.All) => G(
        [Start(), Fork("f"), Approval("a", Users("fin1")), Approval("b", Users("buyer2")), Join("j", "f", joinMode), End()],
        [E("e0", "start", "f"), E("fa", "f", "a"), E("fb", "f", "b"), E("aj", "a", "j"), E("bj", "b", "j"), E("je", "j", "end")]);

    private async Task<PurchaseRig> Rig(Func<PurchaseRig, Task> seed)
    {
        var r = await BuildPurchase();
        await seed(r);
        (await SaveWorkflow(r, [Needs(r.Draft, r.Confirmed), Plain(r.Confirmed, r.Partial), Plain(r.Partial, r.Received),
            Plain(r.Confirmed, r.Cancelled)])).IsSuccess.Should().BeTrue();
        await GrantEveryone(r.Module, r.Extra);
        return r;
    }

    private Task<PurchaseRig> GraphRig(ApprovalDefinition graph) => Rig(r => SeedGraphFlow(r, "po-g", r.Confirmed, 1, graph));

    private Task<PurchaseRig> SeqRig(params ApprovalStageDef[] stages) => Rig(r => SeedFlow(r, "po-s", r.Confirmed, 1, Def(null, stages)));

    private async Task<long> SubmitAs(PurchaseRig r, string user = "buyer1")
    {
        As(user);
        var po = await NewPo(r, price: 5000);
        return (await MustSubmit(po.Id, r.Confirmed)).InstanceId!.Value;
    }

    private ApprovalTask Open(long id, string user) => TasksOf(id).Single(t => t.AssigneeUserId == user && t.Status == ApprovalTaskStatus.Open);

    private async Task Must(Task<ServiceResult> action)
    {
        var res = await action;
        res.IsSuccess.Should().BeTrue(Dump(res));
    }

    private Task<ServiceResult> Approve(long id, string user)
    {
        As(user);
        return Send(new ApproveTaskRequest(Open(id, user).Id, Inst(id).RowVersion, null, null));
    }

    private Task<ServiceResult> Reject(long id, string user, string to = RejectTaskHandler.ToInitiator)
    {
        As(user);
        return Send(new RejectTaskRequest(Open(id, user).Id, Inst(id).RowVersion, "請重看", to));
    }

    private Task<ServiceResult> Withdraw(long id)
    {
        As("buyer1");
        return Send(new WithdrawApprovalRequest(id, Inst(id).RowVersion, null));
    }

    private List<Notification> Rows(long instanceId, string user) => Db.Context.Set<Notification>().AsNoTracking()
        .Where(n => n.SourceType == ApprovalNotifier.SourceType && n.SourceId == instanceId && n.UserId == user).OrderBy(n => n.Id).ToList();

    /// <summary>這個實例發給這個人、還沒讀的通知種類。</summary>
    private List<string> Unread(long instanceId, string user) => Rows(instanceId, user).Where(n => n.ReadTime is null).Select(n => n.Kind).ToList();

    [Fact]
    public async Task Withdraw_ParallelBranches_PendingRead_RowsKept_ResultUnread_OtherInstanceUntouched()
    {
        var r = await GraphRig(ForkJoin());
        var id = await SubmitAs(r);
        var other = await SubmitAs(r);
        Unread(id, "fin1").Should().Equal(NotificationKinds.ApprovalPending);

        await Must(Withdraw(id));

        foreach (var user in new[] { "fin1", "buyer2" })
        {
            Unread(id, user).Should().Equal(NotificationKinds.ApprovalWithdrawn);
            Rows(id, user).Select(n => n.Kind).Should().Equal(NotificationKinds.ApprovalPending, NotificationKinds.ApprovalWithdrawn);   // 只標已讀、不刪
            Unread(other, user).Should().Equal(NotificationKinds.ApprovalPending);
        }
    }

    [Fact]
    public async Task Withdraw_Sequence_UnreadCountDrops()
    {
        var r = await SeqRig(Stage("fin", Group(FinanceGroup)));
        var id = await SubmitAs(r);

        await Must(Withdraw(id));

        As("fin1");
        var list = (NotificationListResponse)(await Send(new GetNotificationsRequest(20))).Data!;
        list.UnreadCount.Should().Be(1);   // 只剩「已撤回」
        list.Items.Single(i => i.Kind == NotificationKinds.ApprovalPending).Read.Should().BeTrue();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RejectToInitiator_PendingRead_InitiatorResultUnread(bool graph)
    {
        var r = graph ? await GraphRig(ForkJoin()) : await SeqRig(Stage("both", Users("fin1", "buyer2"), mode: ApprovalModes.All));
        var id = await SubmitAs(r);

        await Must(Reject(id, "fin1"));

        Unread(id, "fin1").Should().BeEmpty();
        Unread(id, "buyer2").Should().BeEmpty();
        Unread(id, "buyer1").Should().Equal(NotificationKinds.ApprovalRejected);
    }

    [Fact]
    public async Task Approve_ParallelBranches_EachRetractedWhenHandled_ThenCompleted()
    {
        var r = await GraphRig(ForkJoin());
        var id = await SubmitAs(r);

        await Must(Approve(id, "fin1"));
        Unread(id, "fin1").Should().BeEmpty();
        Unread(id, "buyer2").Should().Equal(NotificationKinds.ApprovalPending);   // 另一條分支還在等他

        await Must(Approve(id, "buyer2"));
        Inst(id).Status.Should().Be(ApprovalInstanceStatus.Approved);
        Unread(id, "buyer2").Should().BeEmpty();
        Unread(id, "buyer1").Should().Equal(NotificationKinds.ApprovalApproved);
    }

    [Fact]
    public async Task AnyStage_OtherApproverRetracted_NextStageStaysUnread()
    {
        var r = await SeqRig(Stage("fin", Group(FinanceGroup)), Stage("lead", Group(PurchaseLeadGroup)));
        var id = await SubmitAs(r);

        await Must(Approve(id, "fin1"));

        Unread(id, "fin2").Should().BeEmpty();
        Unread(id, "buyer2").Should().Equal(NotificationKinds.ApprovalPending);
    }

    [Fact]
    public async Task Countersign_OnlyHandledSeatRetracted()
    {
        var r = await SeqRig(Stage("both", Users("fin1", "fin2"), mode: ApprovalModes.All));
        var id = await SubmitAs(r);

        await Must(Approve(id, "fin1"));

        Unread(id, "fin1").Should().BeEmpty();
        Unread(id, "fin2").Should().Equal(NotificationKinds.ApprovalPending);
    }

    [Fact]
    public async Task AnyJoin_CancelledBranchRetracted()
    {
        var r = await GraphRig(ForkJoin(ApprovalModes.Any));
        var id = await SubmitAs(r);

        await Must(Approve(id, "fin1"));

        Unread(id, "buyer2").Should().BeEmpty();
    }

    [Fact]
    public async Task ReturnPrevious_ClosedStageRetracted_ReturnedNoticesStay_ThenWithdrawOrCancelRetractsReturnedForApproverOnly()
    {
        var r = await SeqRig(Stage("fin", Users("fin1")), Stage("lead", Users("buyer2", "fin2"), mode: ApprovalModes.All));
        var id = await SubmitAs(r);
        await Must(Approve(id, "fin1"));

        await Must(Reject(id, "buyer2", RejectTaskHandler.ToPrevious));

        Unread(id, "buyer2").Should().BeEmpty();
        Unread(id, "fin2").Should().BeEmpty();
        Unread(id, "fin1").Should().Equal(NotificationKinds.ApprovalReturned);   // 新的待簽
        Unread(id, "buyer1").Should().Equal(NotificationKinds.ApprovalReturned);   // 發起人的結果通知

        As("admin");
        await Must(Send(new CancelApprovalRequest(id, Inst(id).RowVersion, "改走別的流程")));

        Unread(id, "fin1").Should().Equal(NotificationKinds.ApprovalCancelled);
        Unread(id, "buyer1").Should().Equal(NotificationKinds.ApprovalReturned, NotificationKinds.ApprovalCancelled);
    }

    [Fact]
    public async Task Transfer_And_Reassign_PreviousAssigneeRetracted()
    {
        var r = await SeqRig(Stage("fin", Users("fin1")));
        var id = await SubmitAs(r);

        As("fin1");
        await Must(Send(new TransferTaskRequest(Open(id, "fin1").Id, Inst(id).RowVersion, "fin2", null)));

        Unread(id, "fin1").Should().BeEmpty();
        Unread(id, "fin2").Should().Equal(NotificationKinds.ApprovalTransferred);

        As("admin");
        await Must(Send(new ReassignTaskRequest(Open(id, "fin2").Id, Inst(id).RowVersion, "buyer2", null)));

        Unread(id, "fin2").Should().Equal(NotificationKinds.ApprovalReassignedAway);
        Unread(id, "buyer2").Should().Equal(NotificationKinds.ApprovalTransferred);
    }

    [Fact]
    public async Task Overdue_ReminderRetractedOnCompletion()
    {
        var r = await SeqRig(Stage("fin", Users("fin1")));
        var id = await SubmitAs(r);
        Db.Context.Add(new Notification
        {
            UserId = "fin1", Kind = NotificationKinds.ApprovalOverdue, TitleSnapshot = "單據", SourceType = ApprovalNotifier.SourceType,
            SourceId = id, CreatedTime = SeedTime
        });
        await Db.Context.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();

        await Must(Approve(id, "fin1"));

        Unread(id, "fin1").Should().BeEmpty();
    }

    [Fact]
    public async Task Reroute_OldInstanceRetracted_NewPendingAndReroutedStayUnread()
    {
        var r = await Scenario3();
        As("buyer1");
        var po = await NewPo(r, price: 50000);
        var id = (await MustSubmit(po.Id, r.Confirmed)).InstanceId!.Value;
        As("buyer1");
        await Must(Send(new Application.Dynamic.RecordService.Commands.CreateRecord.CreateRecordRequest(r.Extra,
            V((TitleId(r.Extra), "追加"), (r.ExtraRef, po.Id), (r.ExtraAmount, 120000m)))));

        await Must(Approve(id, "buyer2"));

        var fresh = Db.Context.Set<ApprovalInstance>().AsNoTracking().Single(i => i.RestartedFromInstanceId == id);
        Unread(id, "buyer2").Should().Equal(NotificationKinds.ApprovalRerouted);
        Unread(fresh.Id, "gm").Should().Equal(NotificationKinds.ApprovalPending);
    }
}
