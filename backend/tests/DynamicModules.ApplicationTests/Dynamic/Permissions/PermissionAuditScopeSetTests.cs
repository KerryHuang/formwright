using DynamicModules.Application.Dynamic.PermissionService.Commands.SaveModulePermissions;
using DynamicModules.Application.Dynamic.PermissionService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Permissions;

/// <summary>
/// hr1b 審查 r2 必修 3：共用主檔同一群組、同一動作可以有多個範圍；稽核以每個動作的完整範圍集合（去重、穩定排序）比較，
/// 拿掉非最後一個範圍要記到，只交換列的順序不算變更。
/// </summary>
public class PermissionAuditScopeSetTests
{
    private static readonly PrivilegesDto Edit = new(true, false, true, false, false, false, false);

    private static ModulePermissionsResponse With(params (PermissionAction Action, DataScope Scope)[] scopes) =>
        new([new GroupPermissionDto(5, Edit, DataScope.Group, [.. scopes.Select(s => new ActionScopeDto(s.Action, s.Scope))])],
            [], [], [], SharedMaster: true);

    [Fact]
    public void RemovingANonLastScope_IsRecorded()
    {
        var before = With((PermissionAction.Edit, DataScope.Department), (PermissionAction.Edit, DataScope.Group));
        var after = With((PermissionAction.Edit, DataScope.Group));
        var cells = PermissionAuditCells.Diff(before, after);
        cells.Should().ContainSingle(c => c.Key == "group:5.scope.edit")
            .Which.Should().Be(new PermissionAuditCells.Cell("group:5.scope.edit", "department,group", "group"));
    }

    [Fact]
    public void SwappingRowOrder_IsNotAChange()
    {
        var before = With((PermissionAction.Edit, DataScope.Group), (PermissionAction.Edit, DataScope.Department));
        var after = With((PermissionAction.Edit, DataScope.Department), (PermissionAction.Edit, DataScope.Group), (PermissionAction.Edit, DataScope.Group));
        PermissionAuditCells.Diff(before, after).Should().BeEmpty();
    }
}
