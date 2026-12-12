using DynamicModules.Application.Dynamic.AppService.SharedMasters;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic.Apps;

/// <summary>
/// hr1b 審查 r1 必修 4：兩個應用程式對同一主檔、同一群組授予讀取，一個「同群組」、一個「本部門」——兩者不可比較，
/// 有效值要保留兩個範圍（展開後取聯集），不能只留先出現的那個；結果與來源順序無關。
/// </summary>
public class MasterGrantScopeUnionTests
{
    private static readonly IReadOnlyDictionary<long, AppStatus> Open = new Dictionary<long, AppStatus> { [1] = AppStatus.Open, [2] = AppStatus.Open };

    private static AppGrant Grant(long app, DataScope scope) => new()
        { SourceKind = GrantSource.App, AppId = app, ModuleId = 9, GroupId = 5, Action = PermissionAction.Read, Scope = scope };

    [Fact]
    public void IncomparableScopes_AreBothKept_RegardlessOfSourceOrder()
    {
        var a = MasterGrants.Effective([Grant(1, DataScope.Group), Grant(2, DataScope.Department)], Open)[(5, PermissionAction.Read)];
        var b = MasterGrants.Effective([Grant(2, DataScope.Department), Grant(1, DataScope.Group)], Open)[(5, PermissionAction.Read)];
        a.Should().BeEquivalentTo(b);
        a.Should().BeEquivalentTo([DataScope.Group, DataScope.Department]);
    }

    [Fact]
    public void ComparableScopes_KeepOnlyTheWidest()
    {
        MasterGrants.Effective([Grant(1, DataScope.Own), Grant(2, DataScope.DepartmentTree), Grant(1, DataScope.Department)], Open)[(5, PermissionAction.Read)]
            .Should().BeEquivalentTo([DataScope.DepartmentTree]);
        MasterGrants.Effective([Grant(1, DataScope.Group), Grant(2, DataScope.All), Grant(1, DataScope.Department)], Open)[(5, PermissionAction.Read)]
            .Should().BeEquivalentTo([DataScope.All]);
    }
}
