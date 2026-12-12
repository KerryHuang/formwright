using DynamicModules.Domain.Authorization;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#172：「看不到的照抄欄位」的放行範圍。</summary>
public class CopiedHiddenTests
{
    private static readonly Module Sample = new()
    {
        Blocks = [new Block { Fields = [new Field { Id = 1, Key = "f_1", Options = [new FieldOption { Id = 10 }] }, new Field { Id = 2, Key = "f_2" }] }]
    };

    private static EffectivePermissions Perms(params long[] hidden) =>
        new(new HashSet<PermissionAction>(), DataScope.All, RecordScope.All, hidden.ToHashSet(), new HashSet<long>(), new HashSet<long> { 10 }, "h");

    [Fact]
    public void VisibleFields_AreNotRelaxed()
    {
        var perms = Perms();
        var (fields, relaxed) = CopiedHidden.Of(Sample, perms, new HashSet<string> { "f_1", "f_2" });
        fields.Should().BeEmpty();
        relaxed.Should().BeSameAs(perms);
    }

    [Fact]
    public void WithoutCopiedKeys_NothingIsRelaxed()
    {
        var perms = Perms(1, 2);
        var (fields, relaxed) = CopiedHidden.Of(Sample, perms, null);
        fields.Should().BeEmpty();
        relaxed.Should().BeSameAs(perms);
    }

    [Fact]
    public void HiddenCopiedFields_AreRelaxed()
    {
        var (fields, relaxed) = CopiedHidden.Of(Sample, Perms(1, 2), new HashSet<string> { "f_1" });
        fields.Should().Equal(1L);
        relaxed.UnselectableOptionIds.Should().BeEmpty();
    }
}
