using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>記錄是否在權限的資料範圍內（#230）：只看解析後的擁有者集合，null 才是不限。</summary>
public class EffectivePermissionsInScopeTests
{
    private static EffectivePermissions P(DataScope scope, params string[]? owners) =>
        new(new HashSet<PermissionAction> { PermissionAction.Read }, scope,
            owners is null ? null : new HashSet<string>(owners),
            new HashSet<long>(), new HashSet<long>(), new HashSet<long>(), "h");

    [Fact]
    public void All_OwnerSetNull_AnyOwnerIsInScope()
    {
        var p = P(DataScope.All, null);
        p.InScope("me").Should().BeTrue();
        p.InScope("someone-else").Should().BeTrue();
    }

    [Fact]
    public void Own_OnlySelfIsInScope()
    {
        var p = P(DataScope.Own, "me");
        p.InScope("me").Should().BeTrue();
        p.InScope("other").Should().BeFalse();
    }

    [Fact]
    public void Group_OnlyGroupMatesAreInScope()
    {
        var p = P(DataScope.Group, "me", "mate");
        p.InScope("mate").Should().BeTrue();
        p.InScope("me").Should().BeTrue();
        p.InScope("stranger").Should().BeFalse();
    }

    [Fact]
    public void EmptyOwnerSet_NothingIsInScope()
    {
        var p = P(DataScope.Own);
        p.InScope("me").Should().BeFalse();
        p.InScope("").Should().BeFalse();
    }

    [Fact]
    public void ScopeLabelWithoutOwnerSet_DoesNotWiden()
    {
        // 範圍判斷只認擁有者集合：Scope 寫 All 但集合有限時，集合外仍拒絕（不因 Scope 欄位 fail-open）
        var p = P(DataScope.All, "me");
        p.InScope("other").Should().BeFalse();
    }

    [Fact]
    public void OwnerComparisonIsExact()
    {
        var p = P(DataScope.Own, "me");
        p.InScope("ME").Should().BeFalse();
        p.InScope("me ").Should().BeFalse();
    }
}
