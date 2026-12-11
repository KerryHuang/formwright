using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>明細公式引用表頭（{$parent.id}，s3c K-03）不洩漏使用者看不到的表頭欄位（review-checklist 權限不 fail open）。</summary>
public class ParentFormulaPermissionTests
{
    private const string Code = "DYN00007";

    private static Field Num(long id) => new() { Id = id, Key = $"f_{id}", Type = FieldType.Decimal, Status = FieldStatus.Active };

    private static Field Formula(long id, string expr) => new()
    {
        Id = id, Key = $"f_{id}", Type = FieldType.Formula, Status = FieldStatus.Active, Config = new FieldConfig { Formula = expr, ResultType = "number" }
    };

    private static readonly Module Header = new() { Id = 1, Key = "h", ProgramCode = Code, Blocks = [new Block { Fields = [Num(10), Num(11)] }] };

    private static Module Line(string headerKey = "h") => new()
    {
        Id = 2, Key = "l", ProgramCode = "DYN00008",
        Blocks = [new Block { Fields = [
            new Field
            {
                Id = 20, Key = "f_20", Type = FieldType.Reference, Status = FieldStatus.Active,
                Config = new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, headerKey), Relation = ReferenceRelation.Detail }
            },
            Formula(21, "{$parent.10} * 2"), Formula(22, "{$parent.11} * 2"), Formula(23, "{21} + 1"),
        ] }]
    };

    private static PermissionInputs Inputs(FieldPermission[]? fp = null, bool admin = false) =>
        new(new AppUser { UserId = "me", IsSystemAdmin = admin }, [1],
            [new GroupProgramPrivilege { GroupId = 1, ProgramCode = Code, CanRead = true }], null,
            [], fp ?? [], [], new HashSet<string>(["me"]), [], []);

    private static readonly FieldPermission[] RateHidden = [new FieldPermission { GroupId = 1, FieldId = 10, Access = FieldAccess.Hidden }];

    [Fact]
    public void Detail_formula_reading_a_hidden_header_field_is_hidden_with_its_dependents()
    {
        var resolved = PermissionResolver.ResolveDetail(Header, Line(), Inputs(RateHidden), Inputs());
        resolved.HiddenFieldIds.Should().Contain([21L, 23L]).And.NotContain(22L);
    }

    [Fact]
    public void Visible_header_fields_leave_detail_formulas_visible()
    {
        PermissionResolver.ResolveDetail(Header, Line(), Inputs(), Inputs()).HiddenFieldIds.Should().NotContain([21L, 22L, 23L]);
    }

    [Fact]
    public void Without_header_permissions_parent_formulas_fail_closed()
    {
        // 直接以明細模組自己的權限解析（不知道表頭看不看得到）
        PermissionResolver.Resolve(Line(), Inputs()).HiddenFieldIds.Should().Contain([21L, 22L, 23L]);
        // 授權模組不是直接表頭（子表以最上層表頭授權）
        PermissionResolver.ResolveDetail(Header, Line("other"), Inputs(), Inputs()).HiddenFieldIds.Should().Contain([21L, 22L]);
    }

    [Fact]
    public void System_admin_sees_everything()
    {
        PermissionResolver.ResolveDetail(Header, Line(), Inputs(RateHidden, admin: true), Inputs(admin: true)).HiddenFieldIds.Should().BeEmpty();
    }
}
