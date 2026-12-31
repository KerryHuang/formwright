using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Organization;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>
/// T-HR10（HRM 設計 §8.1、§8.2）：本部門系列、沒有部門、群組範圍聯集、偏序與價格遮罩，以及記錄主體展開成範圍物件的條件項。
/// </summary>
public class DepartmentScopeResolveTests
{
    private const string Code = "DYN00007";

    // 組織：10 總部（主管 boss）→ 20 業務部（主管 lead，停用的 30 業務一課在它底下）→ 40 業務二組（在 30 底下）；50 生產部
    private static readonly OrgSnapshot Org = new(
        new Dictionary<long, OrgDepartment>
        {
            [10] = new(10, null, "boss", true),
            [20] = new(20, 10, "lead", true),
            [30] = new(30, 20, null, false),
            [40] = new(40, 30, null, true),
            [50] = new(50, 10, "plant", true),
        },
        new Dictionary<string, long> { ["boss"] = 10, ["lead"] = 20, ["s1"] = 20, ["s2"] = 30, ["s3"] = 40, ["p1"] = 50, ["mate"] = 50 },
        new HashSet<string> { "boss", "lead", "s1", "s2", "s3", "p1", "mate" });

    private static Module MakeModule(long? subjectPerson = null, long? subjectDept = null, params Field[] fields) => new()
    {
        Id = 1, ProgramCode = Code, SubjectPersonFieldId = subjectPerson, SubjectDepartmentFieldId = subjectDept,
        Blocks = [new Block { Fields = [.. fields] }]
    };

    private static PermissionInputs Inputs(string me, (long Group, DataScope Scope)[] scopes, string[]? mates = null,
        OrgSnapshot? org = null, ModuleActionScope[]? acts = null, SubjectVia? via = null) =>
        new(new AppUser { UserId = me }, scopes.Select(s => s.Group).ToList(),
            scopes.Select(s => new GroupProgramPrivilege { GroupId = s.Group, ProgramCode = Code, CanRead = true, CanAmt = true }).ToList(), null,
            scopes.Select(s => new ModuleDataScope { ModuleId = 1, GroupId = s.Group, Scope = s.Scope }).ToList(), [], [],
            new HashSet<string>(mates ?? [me]), acts ?? [], [], Org: org, SubjectVia: via);

    private static IReadOnlySet<string> OwnersOf(RecordScope scope) => scope.Owners()!;

    [Fact]
    public void NoDepartmentAndNotAManager_DepartmentScopesAreOwn()
    {
        foreach (var scope in new[] { DataScope.Department, DataScope.DepartmentTree })
        {
            var r = PermissionResolver.Resolve(MakeModule(), Inputs("loner", [(1, scope)], org: Org));
            OwnersOf(r.Records).Should().BeEquivalentTo(["loner"], $"{scope}：沒有部門也不是主管等同本人（HRM-4）");
        }
    }

    [Fact]
    public void MissingOrgSnapshot_DepartmentScopeFallsBackToOwn()
    {
        var r = PermissionResolver.Resolve(MakeModule(), Inputs("lead", [(1, DataScope.DepartmentTree)], org: null));
        OwnersOf(r.Records).Should().BeEquivalentTo(["lead"], "讀不到組織時不放寬（fail closed）");
    }

    [Fact]
    public void Department_IsMembersOfOwnAndManagedActiveDepartments()
    {
        // boss 屬總部、也是總部主管；lead 屬業務部且是業務部主管
        OwnersOf(PermissionResolver.Resolve(MakeModule(), Inputs("lead", [(1, DataScope.Department)], org: Org)).Records)
            .Should().BeEquivalentTo(["lead", "s1"]);
        OwnersOf(PermissionResolver.Resolve(MakeModule(), Inputs("s1", [(1, DataScope.Department)], org: Org)).Records)
            .Should().BeEquivalentTo(["lead", "s1"], "一般成員看到所屬部門");
    }

    [Fact]
    public void DepartmentTree_WalksThroughInactiveChildren()
    {
        var r = PermissionResolver.Resolve(MakeModule(), Inputs("lead", [(1, DataScope.DepartmentTree)], org: Org));
        OwnersOf(r.Records).Should().BeEquivalentTo(["lead", "s1", "s2", "s3"], "停用的業務一課照算成員與下級（HRM-4）");
        var root = PermissionResolver.Resolve(MakeModule(), Inputs("boss", [(1, DataScope.DepartmentTree)], org: Org));
        OwnersOf(root.Records).Should().BeEquivalentTo(["boss", "lead", "s1", "s2", "s3", "p1", "mate"]);
    }

    [Fact]
    public void InactiveManagedDepartment_DoesNotCount()
    {
        var org = Org with { Departments = new Dictionary<long, OrgDepartment>(Org.Departments) { [30] = new(30, 20, "x", false) } };
        OwnersOf(PermissionResolver.Resolve(MakeModule(), Inputs("x", [(1, DataScope.Department)], org: org)).Records)
            .Should().BeEquivalentTo(["x"], "擔任主管的部門只算啟用中的（HRM-3 選 A）");
    }

    [Fact]
    public void GroupAndDepartment_AreUnioned_NotMaxed()
    {
        var r = PermissionResolver.Resolve(MakeModule(), Inputs("s1", [(1, DataScope.Group), (2, DataScope.Department)], ["s1", "mate"], Org));
        OwnersOf(r.Records).Should().BeEquivalentTo(["s1", "mate", "lead"], "同群組與本部門互不包含，可見集合是兩者聯集");
        r.Scope.Should().Be(DataScope.Own, "不可比較時範圍標籤取最窄，只供顯示");
    }

    [Fact]
    public void PartialOrder()
    {
        DataScopeOrder.Covers(DataScope.All, DataScope.DepartmentTree).Should().BeTrue();
        DataScopeOrder.Covers(DataScope.DepartmentTree, DataScope.Department).Should().BeTrue();
        DataScopeOrder.Covers(DataScope.Department, DataScope.Own).Should().BeTrue();
        DataScopeOrder.Covers(DataScope.Group, DataScope.Own).Should().BeTrue();
        DataScopeOrder.Covers(DataScope.Group, DataScope.Department).Should().BeFalse();
        DataScopeOrder.Covers(DataScope.Department, DataScope.Group).Should().BeFalse();
        DataScopeOrder.Covers(DataScope.DepartmentTree, DataScope.Group).Should().BeFalse();
        DataScopeOrder.Covers(DataScope.Own, DataScope.Department).Should().BeFalse();
        DataScopeOrder.Wider(DataScope.Group, DataScope.Department).Should().Be(DataScope.Group, "不可比較時保留原值，不擴大");
        DataScopeOrder.Wider(DataScope.Department, DataScope.DepartmentTree).Should().Be(DataScope.DepartmentTree);
    }

    [Fact]
    public void Pricing_IncomparableScopes_AreMasked()
    {
        var module = MakeModule(null, null, new Field { Id = 7, Type = FieldType.Currency });
        ModuleActionScope A(PermissionAction a, DataScope s) => new() { ModuleId = 1, GroupId = 1, Action = a, Scope = s };

        var masked = PermissionResolver.Resolve(module, Inputs("s1", [(1, DataScope.Group)], org: Org,
            acts: [A(PermissionAction.Read, DataScope.Group), A(PermissionAction.Pricing, DataScope.Department)]));
        masked.HiddenFieldIds.Should().Contain(7, "價格範圍本部門不包含讀取範圍同群組（不可比較視同不包含）");

        var shown = PermissionResolver.Resolve(module, Inputs("s1", [(1, DataScope.Department)], org: Org,
            acts: [A(PermissionAction.Read, DataScope.Department), A(PermissionAction.Pricing, DataScope.DepartmentTree)]));
        shown.HiddenFieldIds.Should().NotContain(7, "本部門含下級 ⊇ 本部門");
    }

    [Fact]
    public void Subject_UserField_TermsUseTheField()
    {
        var module = MakeModule(5, null, new Field { Id = 5, Type = FieldType.User });
        var r = PermissionResolver.Resolve(module, Inputs("s1", [(1, DataScope.Own)]));
        r.Records.Canonical().Should().Be("(f5[s1])");
    }

    [Fact]
    public void Subject_DepartmentField_DepartmentScopeUsesTheField()
    {
        var module = MakeModule(5, 6, new Field { Id = 5, Type = FieldType.User }, new Field { Id = 6, Type = FieldType.Reference });
        var r = PermissionResolver.Resolve(module, Inputs("lead", [(1, DataScope.DepartmentTree)], org: Org));
        r.Records.Canonical().Should().Be("(f5[lead]|f6[20,30,40])", "本部門系列含本人，部門比本筆的部門欄位");
    }

    [Fact]
    public void Subject_ViaReference_OneHopToTargetPerson()
    {
        var module = MakeModule(5, null, new Field { Id = 5, Type = FieldType.Reference });
        var r = PermissionResolver.Resolve(module, Inputs("s1", [(1, DataScope.Own)], via: new SubjectVia(9, 91, null)));
        r.Records.Canonical().Should().Be("(r5>9.91[s1])");
    }

    [Fact]
    public void Subject_ViaReferenceWithoutTargetSubject_SeesNothing()
    {
        var module = MakeModule(5, null, new Field { Id = 5, Type = FieldType.Reference });
        var r = PermissionResolver.Resolve(module, Inputs("s1", [(1, DataScope.Own)], via: null));
        r.Records.Canonical().Should().Be("()", "目標模組沒有使用者欄位當主體時，經參照的主體條件不成立（fail closed）");
    }

    [Fact]
    public void Within_IntersectsScopes()
    {
        var a = PermissionResolver.Resolve(MakeModule(), Inputs("s1", [(1, DataScope.Own)]));
        var b = PermissionResolver.Resolve(MakeModule(), Inputs("s1", [(1, DataScope.All)]));
        a.Within(b).Records.Canonical().Should().Be(a.Records.Canonical());
        a.Within(a).Records.Canonical().Should().Be(a.Records.Canonical(), "同一個範圍交集之後不變");
        var c = PermissionResolver.Resolve(MakeModule(), Inputs("s2", [(1, DataScope.Own)]));
        a.Within(c).Records.Clauses.Should().HaveCount(2, "兩個動作的範圍都要成立");
    }
}
