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

    /// <summary>引用嵌在公式的 {…} 裡也算（事件的 formula、amount，欄位的 formula）；同一模組可只寫欄位代號。文字常值裡的大括號不是引用。</summary>
    [Theory]
    [InlineData("""{ "formula": "{inv/ship.done} * 1" }""", true)]
    [InlineData("""{ "chain": [ { "formula": { "side": "line", "expr": "IF({inv/ship.done} > 0, 1, 0)" } } ] }""", true)]
    [InlineData("""{ "formula": "IF({line.x} = \"{inv/ship.done}\", 1, 0)" }""", false)]
    public void FieldInsideFormula_ComesFirst(string config, bool depends) =>
        Order(Node("acc", "a1", Field("line", "y", config)), Node("inv", "b1", Field("ship", "done")))
            .Should().Equal(depends ? ["b1", "a1"] : ["a1", "b1"]);

    [Fact]
    public void BareCodeInFieldFormula_MeansSameModule() =>
        Order(Node("acc", "a1", Field("line", "y", """{ "formula": "{got} * 1" }""")), Node("acc", "b1", Field("line", "got")), Node("acc", "c1", Field("other", "got")))
            .Should().Equal("b1", "a1", "c1");

    /// <summary>挑選清單的欄位只寫代號，指的是參照目標模組的欄位（目標可在本應用程式或夥伴）。</summary>
    [Theory]
    [InlineData("""{ "kind": "module", "app": "inv", "key": "ship" }""", "inv")]
    [InlineData("""{ "kind": "module", "key": "ship" }""", "acc")]
    public void PickerFieldOfTargetModule_ComesFirst(string target, string provider) =>
        Order(Node("acc", "a1", Field("line", "x", $$"""{ "refTarget": {{target}}, "linePick": { "pickerFields": ["done"] } }""")), Node(provider, "b1", Field("ship", "done")))
            .Should().Equal("b1", "a1");

    /// <summary>自己有新增同代號的欄位時，引用指的是自己的，不連到別的整合（否則變成假循環、順序排錯）。</summary>
    [Fact]
    public void FieldAlsoAddedByItself_IsNotADependencyOnTheOther() =>
        Order(Node("acc", "a1", Field("line", "x"), Field("line", "y", """{ "derivedFrom": { "trace": "line.x" } }""")),
              Node("acc", "b1", Field("line", "x"), Field("line", "z", """{ "derivedFrom": { "trace": "line.y" } }""")))
            .Should().Equal("a1", "b1");

    /// <summary>「只新增欄位的先做」疊上相依：f1 要等 n，n 的公式要等 f2，三個都要排在自己引用的後面。</summary>
    [Fact]
    public void FieldsOnlyFirst_StillFollowsDependencies()
    {
        var n = new IntegrationOrder.Node("acc", new AppIntegrationDecl("n", Text("n"), [], null,
            [Field("line", "mid", """{ "formula": "{inv/ship.done} * 1" }""")], null, null, null, [new AppTraceTotal("line.sum", "line", "line.t", "line.qty")]));
        IntegrationOrder.Node[] nodes = [Node("acc", "f1", Field("line", "last", """{ "derivedFrom": { "trace": "line.mid" } }""")), n, Node("inv", "f2", Field("ship", "done"))];
        IntegrationReconciler.Order(nodes, x => x).Select(x => x.Decl!.Code).Should().Equal("f2", "n", "f1");
    }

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

    /// <summary>升級套用用（#552）：照項目自己列的相依排，其餘維持傳入順序；沒勾選的相依略過。</summary>
    [Fact]
    public void Arrange_PutsListedDependenciesFirst_AndIgnoresTheRest()
    {
        (string Id, string[] DependsOn)[] items = [("a", ["c", "field:x"]), ("b", []), ("c", ["d"]), ("d", [])];
        IntegrationOrder.Arrange(items, x => x.Id, x => x.DependsOn).Select(x => x.Id).Should().Equal("d", "c", "a", "b");
    }

    /// <summary>升級預覽用（#552）：借用的欄位逐個列出全部來源；自己也宣告的不算借用。</summary>
    [Fact]
    public void BorrowedFields_ListEveryProviderPerField()
    {
        var picked = Field("line", "pick");
        const string traces = """{ "derivedFrom": { "trace": "line.pick" } }""";
        IntegrationOrder.Node[] nodes = [Node("acc", "a1", Field("line", "y", traces)), Node("acc", "b1", picked), Node("acc", "c1", picked, Field("line", "z", traces))];
        var borrowed = IntegrationOrder.BorrowedFields(nodes);
        borrowed[0].Should().ContainSingle();
        borrowed[0][0].Symbol.Should().Be(IntegrationOrder.SymbolOf("acc", picked));
        borrowed[0][0].Providers.Should().Equal(1, 2);
        borrowed[1].Should().BeEmpty();
        borrowed[2].Should().BeEmpty();
    }
}
