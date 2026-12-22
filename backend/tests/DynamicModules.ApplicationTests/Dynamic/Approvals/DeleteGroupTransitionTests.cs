using DynamicModules.Application.Dynamic.AccountService.Commands.DeleteGroup;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic.Approvals;

/// <summary>
/// 刪除群組時處理狀態轉移的可推進群組（#534）。不變式：刪群組不能讓轉移的群組清單由有限制變成空的，空清單代表有修改權限的人都能推進。
/// </summary>
public class DeleteGroupTransitionTests : ApprovalTestBase
{
    /// <summary>草稿 → 已確認（需簽核）與 已確認 → 部分進貨 限定 <paramref name="groups"/>；其餘不限群組。</summary>
    private async Task<PurchaseRig> Rig(bool approval, params long[] groups)
    {
        var r = await BuildPurchase();
        if (approval) await SeedFlow(r, "po-g", r.Confirmed, 1, Def(null, Stage("mgr", Manager(1))));
        var wf = await SaveWorkflow(r, [
            approval
                ? new WorkflowTransition(r.Draft, r.Confirmed, [.. groups], new TransitionApproval(true, ApprovalNoMatch.Direct))
                : Plain(r.Draft, r.Confirmed),
            approval ? Plain(r.Confirmed, r.Partial) : new WorkflowTransition(r.Confirmed, r.Partial, [.. groups]),
            Plain(r.Partial, r.Received)
        ]);
        wf.IsSuccess.Should().BeTrue(Dump(wf));
        Db.Context.ChangeTracker.Clear();
        return r;
    }

    private async Task<Workflow> Stored(PurchaseRig r)
    {
        Db.Context.ChangeTracker.Clear();
        return await Db.Context.Set<Workflow>().AsNoTracking().SingleAsync(w => w.ModuleId == r.ModuleId);
    }

    private Task<bool> Exists(long groupId) => Db.Context.Set<PermissionGroup>().AsNoTracking().AnyAsync(g => g.Id == groupId);

    private static WorkflowTransition Restricted(Workflow wf, PurchaseRig r, bool approval) =>
        approval ? wf.Find(r.Draft, r.Confirmed)! : wf.Find(r.Confirmed, r.Partial)!;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Other_groups_remain_removes_only_the_deleted_group(bool approval)
    {
        var r = await Rig(approval, BoardGroup, PurchaseLeadGroup);

        var res = await Send(new DeleteGroupRequest(BoardGroup));

        res.IsSuccess.Should().BeTrue(Dump(res));
        (await Exists(BoardGroup)).Should().BeFalse();
        var wf = await Stored(r);
        Restricted(wf, r, approval).GroupIds.Should().Equal(PurchaseLeadGroup);
        (Restricted(wf, r, approval).Approval is not null).Should().Be(approval, "只動群組清單，簽核設定保留");
        wf.Find(r.Partial, r.Received)!.GroupIds.Should().BeEmpty("本來就不限群組的轉移不受影響");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Only_group_of_a_transition_is_blocked_and_nothing_changes(bool approval)
    {
        var r = await Rig(approval, BoardGroup);

        var res = await Send(new DeleteGroupRequest(BoardGroup));

        res.IsConflict.Should().BeTrue(Dump(res));
        res.Message.Should().Contain(approval ? "草稿 → 已確認" : "已確認 → 部分進貨").And.NotContain("部分進貨 → 已進貨");
        (await Exists(BoardGroup)).Should().BeTrue();
        Restricted(await Stored(r), r, approval).GroupIds.Should().Equal(BoardGroup);
    }

    /// <summary>清單裡只剩以前刪群組留下的舊 Id 時，等於沒有別的群組，一樣擋下。</summary>
    [Fact]
    public async Task Leftover_ids_of_deleted_groups_do_not_count_as_remaining()
    {
        var r = await Rig(false, BoardGroup);
        var wf = await Db.Context.Set<Workflow>().SingleAsync(w => w.ModuleId == r.ModuleId);
        wf.Transitions = wf.Transitions.Select(t => t.GroupIds.Count > 0 ? t with { GroupIds = [BoardGroup, 999999] } : t).ToList();
        await Db.Context.SaveForTestsAsync();

        (await Send(new DeleteGroupRequest(BoardGroup))).IsConflict.Should().BeTrue();
        (await Exists(BoardGroup)).Should().BeTrue();
    }

    /// <summary>移除時順便清掉舊 Id，不然下次存流程會被「群組必須存在」擋下。</summary>
    [Fact]
    public async Task Leftover_ids_are_cleaned_when_other_groups_remain()
    {
        var r = await Rig(false, BoardGroup, PurchaseLeadGroup);
        var wf = await Db.Context.Set<Workflow>().SingleAsync(w => w.ModuleId == r.ModuleId);
        wf.Transitions = wf.Transitions.Select(t => t.GroupIds.Count > 0 ? t with { GroupIds = [BoardGroup, PurchaseLeadGroup, 999999] } : t).ToList();
        await Db.Context.SaveForTestsAsync();

        (await Send(new DeleteGroupRequest(BoardGroup))).IsSuccess.Should().BeTrue();
        Restricted(await Stored(r), r, false).GroupIds.Should().Equal(PurchaseLeadGroup);
    }

    /// <summary>同一流程混著可移除與會變空的轉移，另有狀態的可修改群組：整筆擋下，三處都不變，訊息只列會變空的那條。</summary>
    [Fact]
    public async Task Mixed_references_are_blocked_as_a_whole()
    {
        var r = await BuildPurchase();
        var states = AllStates(r).Select(s => s.OptionId == r.Draft ? s with { EditGroupIds = [BoardGroup] } : s).ToList();
        var saved = await SaveWorkflow(r, [
            new WorkflowTransition(r.Draft, r.Confirmed, [BoardGroup, PurchaseLeadGroup]),
            new WorkflowTransition(r.Confirmed, r.Partial, [BoardGroup]),
            Plain(r.Partial, r.Received)
        ], states: states);
        saved.IsSuccess.Should().BeTrue(Dump(saved));
        Db.Context.ChangeTracker.Clear();
        var moduleName = (await Detail(r.Module)).Name.Resolve("zh-TW");

        var res = await Send(new DeleteGroupRequest(BoardGroup));

        res.IsConflict.Should().BeTrue(Dump(res));
        res.Message.Should().Contain($"{moduleName}：已確認 → 部分進貨").And.NotContain("草稿 → 已確認");
        Db.Context.ChangeTracker.HasChanges().Should().BeFalse("先檢查完所有轉移才寫入");
        var wf = await Stored(r);
        wf.Find(r.Draft, r.Confirmed)!.GroupIds.Should().Equal(BoardGroup, PurchaseLeadGroup);
        wf.Find(r.Confirmed, r.Partial)!.GroupIds.Should().Equal(BoardGroup);
        wf.EditGroupsOf(r.Draft).Should().Equal(BoardGroup);
    }

    [Fact]
    public async Task Unreferenced_group_is_deleted_without_touching_transitions()
    {
        var r = await Rig(false, BoardGroup);

        (await Send(new DeleteGroupRequest(FinanceGroup))).IsSuccess.Should().BeTrue();
        Restricted(await Stored(r), r, false).GroupIds.Should().Equal(BoardGroup);
    }
}
