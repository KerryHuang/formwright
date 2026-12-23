using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>整合調和順序（#518）：引用別的整合新增的欄位就排在它後面，不靠代號字母順序。</summary>
public class IntegrationOrderTests
{
    private static I18nText Text(string zh) => new([KeyValuePair.Create("zh-TW", zh)]);

    private static AppIntegrationField Field(string module, string code, string config = "{}") =>
        new(module, "main", code, FieldType.Reference, Text(code), JsonDocument.Parse(config).RootElement);

    private static IntegrationOrder.Node Node(string app, string code, params AppIntegrationField[] fields) =>
        new(app, new AppIntegrationDecl(code, Text(code), [], null, [.. fields], null, null));

    private static List<string> Order(params IntegrationOrder.Node[] nodes) =>
        IntegrationOrder.Sort(nodes).Select(i => nodes[i].Decl!.Code).ToList();

    /// <summary>引用方式不論寫在哪個鍵、巢狀多深，都算相依。</summary>
    [Theory]
    [InlineData("""{ "derivedFrom": { "trace": "line.pick", "field": "other.src" } }""")]
    [InlineData("""{ "derive": [ { "from": "p/x.y", "to": "line.pick" } ] }""")]
    [InlineData("""{ "defaultChain": [ { "ref": "a", "field": "line.pick" } ] }""")]
    public void OwnerFieldOfLaterCode_ComesFirst(string config) =>
        Order(Node("acc", "a1", Field("line", "derived", config)), Node("acc", "b1", Field("line", "pick")))
            .Should().Equal("b1", "a1");

    [Fact]
    public void PartnerQualifiedField_ComesFirst() =>
        Order(Node("acc", "a1", Field("line", "x", """{ "refGuard": { "field": "inv/ship.done" } }""")), Node("inv", "b1", Field("ship", "done")))
            .Should().Equal("b1", "a1");

    [Fact]
    public void SameSymbolOfAnotherApp_IsNotADependency() =>
        Order(Node("acc", "a1", Field("line", "x", """{ "derivedFrom": { "trace": "line.pick" } }""")), Node("inv", "b1", Field("line", "pick")))
            .Should().Equal("a1", "b1");

    [Fact]
    public void Chain_IsFullyOrdered() =>
        Order(Node("acc", "a1", Field("line", "c", """{ "derivedFrom": { "trace": "line.b" } }""")),
              Node("acc", "b1", Field("line", "b", """{ "derivedFrom": { "trace": "line.a" } }""")),
              Node("acc", "c1", Field("line", "a")))
            .Should().Equal("c1", "b1", "a1");

    [Fact]
    public void Independent_KeepsGivenOrder() =>
        Order(Node("acc", "z1", Field("line", "a")), Node("acc", "a1", Field("line", "b")), Node("inv", "m1")).Should().Equal("z1", "a1", "m1");

    /// <summary>引用自己新增的欄位不算相依；循環時每個整合仍各出現一次。</summary>
    [Fact]
    public void SelfReferenceAndCycle_EachAppearsOnce()
    {
        Order(Node("acc", "a1", Field("line", "a"), Field("line", "b", """{ "derivedFrom": { "trace": "line.a" } }"""))).Should().Equal("a1");
        Order(Node("acc", "a1", Field("line", "a", """{ "derivedFrom": { "trace": "line.b" } }""")),
              Node("acc", "b1", Field("line", "b", """{ "derivedFrom": { "trace": "line.a" } }""")))
            .Should().BeEquivalentTo("a1", "b1");
    }

    [Fact]
    public void MissingDeclaration_IsKept() =>
        IntegrationOrder.Sort([new("acc", null), Node("acc", "a1")]).Should().Equal(0, 1);
}
