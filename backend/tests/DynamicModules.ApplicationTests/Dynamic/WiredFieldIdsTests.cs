using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>#575、#598：設定裡哪些數字是欄位 id。公式只看 <c>{id}</c>，其他只看存欄位 id 的屬性。</summary>
public class WiredFieldIdsTests
{
    [Theory]
    [InlineData("123 + 1", new long[0], "123 + 1")]
    [InlineData("{123} * 123", new long[] { 123 }, "{0} * 123")]
    [InlineData("{123} * 2", new long[] { 123 }, "{0} * 2")]
    [InlineData("concat({1234}, \"{123}\")", new long[] { 1234 }, "concat({0}, \"{123}\")")]
    [InlineData("{$parent.123} - {45}", new long[] { 123, 45 }, "{$parent.0} - {0}")]
    public void Formula_OnlyBracedIdsAreReferences_575(string formula, long[] ids, string shape)
    {
        WiredFieldIds.Of(new FieldConfig { Formula = formula, MaxLength = 777, Scale = 7 }).Should().BeEquivalentTo(ids);
        var split = WiredFieldIds.Split(nameof(FieldConfig.Formula), JsonValue.Create(formula));
        split.Ids.Should().Equal(ids);
        split.Shape.Should().Be(JsonValue.Create(shape).ToJsonString());
    }

    [Fact]
    public void OtherSettings_OnlyFieldIdProperties_575()
    {
        var node = JsonNode.Parse("""{ "TraceFieldId": 5, "FieldIds": [ 6, 7 ], "Max": 5, "When": { "all": [ { "field": 8, "op": "eq", "value": 5 } ] }, "Pairs": [ { "From": 9, "To": 0 } ] }""");
        WiredFieldIds.Split("Anything", node).Ids.Should().Equal(5, 6, 7, 8, 9);
    }
}
