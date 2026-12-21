using DynamicModules.Application.Dynamic.WorkflowService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>狀態的可修改群組的純函式配對（gr1 設計 §4.1、§5.1；T-GR14）。</summary>
public class StateEditGateTests
{
    private static readonly Module Doc = new() { Id = 7, Key = "doc", ProgramCode = "PRG-DOC" };

    private static PermissionInputs Inputs(bool admin = false, long[]? groups = null, GroupProgramPrivilege[]? privileges = null,
        ModuleDataScope[]? scopes = null, ModuleActionScope[]? actionScopes = null) =>
        new(new AppUser { UserId = "u1", IsSystemAdmin = admin }, groups ?? [], privileges ?? [], null, scopes ?? [], [], [],
            new HashSet<string>(), actionScopes);

    private static GroupProgramPrivilege Edit(long group, bool edit = true) =>
        new() { GroupId = group, ProgramCode = Doc.ProgramCode, CanRead = true, CanEdit = edit };

    /// <summary>T-GR14：讀不到權限輸入、狀態有清單 → 不允許（fail closed）。</summary>
    [Fact]
    public void Missing_inputs_are_denied()
    {
        var plan = StateEditGate.Plan([1L], null, Doc);
        plan.Bypass.Should().BeFalse();
        plan.Scopes.Should().BeEmpty();
    }

    [Fact]
    public void System_admin_bypasses() => StateEditGate.Plan([1L], Inputs(admin: true), Doc).Bypass.Should().BeTrue();

    /// <summary>只有「使用者在裡面、在清單裡、有修改權」的群組產生範圍；各自帶自己的範圍，不聯集（T-03）。</summary>
    [Fact]
    public void Only_listed_groups_with_edit_contribute_their_own_scope()
    {
        var inputs = Inputs(groups: [1, 2, 3], privileges: [Edit(1), Edit(2), Edit(3, edit: false)],
            scopes: [new ModuleDataScope { ModuleId = Doc.Id, GroupId = 1, Scope = DataScope.All }, new ModuleDataScope { ModuleId = Doc.Id, GroupId = 2, Scope = DataScope.Own }]);
        var plan = StateEditGate.Plan([2L, 3L, 9L], inputs, Doc);
        plan.Bypass.Should().BeFalse();
        plan.Scopes.Should().ContainSingle("群組 1 不在清單、群組 3 沒有修改權、群組 9 使用者不在裡面");
        plan.Scopes[0].IsAll.Should().BeFalse("群組 2 是本人範圍，不因群組 1（全部）而放寬");
    }

    [Fact]
    public void Group_without_scope_row_is_all_and_empty_list_denies()
    {
        StateEditGate.Plan([1L], Inputs(groups: [1], privileges: [Edit(1)]), Doc).Scopes.Single().IsAll.Should().BeTrue();
        StateEditGate.Plan([], Inputs(groups: [1], privileges: [Edit(1)]), Doc).Scopes.Should().BeEmpty("空清單＝只有系統管理員能改");
    }

    /// <summary>共用主檔模組用該群組的修改動作範圍；沒有修改範圍列的群組不採計（fail closed）。</summary>
    [Fact]
    public void Action_scoped_module_uses_the_edit_scope_of_each_group()
    {
        var inputs = Inputs(groups: [1, 2], privileges: [Edit(1), Edit(2)], actionScopes:
        [
            new ModuleActionScope { ModuleId = Doc.Id, GroupId = 1, Action = PermissionAction.Read, Scope = DataScope.All },
            new ModuleActionScope { ModuleId = Doc.Id, GroupId = 2, Action = PermissionAction.Edit, Scope = DataScope.All }
        ]);
        var plan = StateEditGate.Plan([1L, 2L], inputs, Doc);
        plan.Scopes.Should().ContainSingle().Which.IsAll.Should().BeTrue();
    }

    [Fact]
    public void Edit_groups_of_unknown_or_unset_state_is_null()
    {
        var wf = new Workflow { InitialOptionId = 1, States = [new WorkflowState(1), new WorkflowState(2, EditGroupIds: [5])] };
        wf.EditGroupsOf(1).Should().BeNull();
        wf.EditGroupsOf(2).Should().Equal(5);
        wf.EditGroupsOf(3).Should().BeNull();
        wf.EditGroupsOf(null).Should().BeNull();
    }
}
