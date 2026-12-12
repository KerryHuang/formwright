using System.Text.Json;
using DynamicModules.Domain.Conditions;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using static DynamicModules.DomainTests.FieldTypes.HandlerTestKit;

namespace DynamicModules.DomainTests.Conditions;

/// <summary>是我、帳號啟用中（HRM 設計 §8.5，H-09）：只在有讀者的清單篩選可用，解析時改寫成 in。</summary>
public class ViewerOperatorsTests
{
    private static readonly FieldTypeRegistry Registry = FieldTypeRegistry.CreateDefault();
    private static readonly HashSet<string> Users = ["alice", "bob", "carol"];
    private static readonly ConditionViewer Bob = new("bob", new HashSet<string> { "alice", "bob" });

    private static Module Mod() => new()
    {
        Blocks =
        [
            new Block
            {
                Fields =
                [
                    new Field { Id = 9, Key = "owner", Type = FieldType.User, Status = FieldStatus.Active, Config = new FieldConfig { IsFilterable = true } },
                    new Field { Id = 1, Key = "name", Type = FieldType.Text, Status = FieldStatus.Active, Config = new FieldConfig { IsFilterable = true } },
                ]
            }
        ]
    };

    private static ConditionParseResult P(string json, ConditionViewer? viewer, ConditionUsage usage = ConditionUsage.ListFilter) =>
        ConditionParser.Parse(J(json), Mod(), Registry, usage, Users, viewer: viewer);

    private static IEnumerable<string> Keys(ConditionParseResult r)
    {
        var c = r.Node.Should().BeOfType<FieldCondition>().Subject;
        c.Op.Should().Be(FilterOperator.In);
        return c.Values!.Select(v => v.RefKey!);
    }

    [Fact]
    public void SharedFixture_ListsTheViewerOperators()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "shared", "list-filter-operators.json"))) dir = dir.Parent;
        dir.Should().NotBeNull("找不到 shared/list-filter-operators.json");
        var fixture = JsonSerializer.Deserialize<Dictionary<string, string[]>>(
            File.ReadAllText(Path.Combine(dir!.FullName, "shared", "list-filter-operators.json")))!;
        fixture.Keys.Should().Equal("user");
        fixture["user"].Should().Equal(ViewerOperators.ForUser.Select(o => char.ToLowerInvariant(o.ToString()[0]) + o.ToString()[1..]));
    }

    [Fact]
    public void IsMe_RewritesToTheViewer() =>
        Keys(P("""{"field":9,"op":"isMe"}""", Bob)).Should().Equal("bob");

    [Fact]
    public void UserActive_RewritesToActiveOrInactiveUsers()
    {
        Keys(P("""{"field":9,"op":"userActive","value":true}""", Bob)).Should().Equal("alice", "bob");
        Keys(P("""{"field":9,"op":"userActive","value":false}""", Bob)).Should().Equal("carol");
    }

    [Fact]
    public void EmptySet_UsesSentinelInsteadOfEmptyIn() =>
        Keys(P("""{"field":9,"op":"userActive","value":false}""", new ConditionViewer("bob", Users))).Should().Equal(ViewerOperators.NoUser);

    [Theory]
    [InlineData("""{"field":9,"op":"isMe","value":"bob"}""")]
    [InlineData("""{"field":9,"op":"userActive"}""")]
    [InlineData("""{"field":9,"op":"userActive","value":"true"}""")]
    public void BadValue_IsRejected(string json) =>
        P(json, Bob).Error.Should().NotBeNull();

    [Fact]
    public void WithoutViewer_FailsClosed() =>
        P("""{"field":9,"op":"isMe"}""", null).Error.Should().NotBeNull();

    [Fact]
    public void RuleUsage_FailsClosed() =>
        P("""{"field":9,"op":"isMe"}""", Bob, ConditionUsage.Rule).Error.Should().NotBeNull();

    [Fact]
    public void NonUserField_IsRejected() =>
        P("""{"field":1,"op":"isMe"}""", Bob).Error.Should().NotBeNull();
}
