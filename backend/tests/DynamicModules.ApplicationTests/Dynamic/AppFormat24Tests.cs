using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>格式 24（#277）：查表可以只寫 activeField（只做啟用過濾）；23 以下照舊要求查表模組、條件與取值或候選。</summary>
public class AppFormat24Tests
{
    private static readonly string Dir = FindApps();
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(Dir, "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private const string ActiveOnly = """{ "activeField": "unit.active" }""";

    /// <summary>#260 的舊寫法：排除模式加一個不會成立的條件。</summary>
    private const string Legacy = """
        { "module": "item-uom", "match": [ { "field": "item-uom.unit", "const": 0 } ], "candidates": "item-uom.unit",
          "except": true, "activeField": "unit.active" }
        """;

    /// <summary>以內建品項主檔為基底，換掉換算明細單位欄位的查表。</summary>
    private static JsonNode Item(int format, string lookup, string field = "unit")
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "item.app.json")))!;
        package["formatVersion"] = format;
        var fields = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "item-uom")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).ToList();
        ((JsonObject)fields.Single(f => (string?)f!["code"] == "unit")!["config"]!).Remove("lookup");
        var target = fields.Single(f => (string?)f!["code"] == field)!.AsObject();
        if (target["config"] is not JsonObject config) target["config"] = config = new JsonObject();
        config["lookup"] = JsonNode.Parse(lookup);
        return package;
    }

    private static IReadOnlyList<string> Server(JsonNode package)
    {
        var parsed = AppJson.Parse(package.ToJsonString());
        return parsed.V2 is { } p ? AppPackageValidator.Validate(p).Errors : parsed.Errors;
    }

    [Fact]
    public void BuiltInItem_WritesOnlyActiveField()
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "item.app.json")))!;
        var unit = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "item-uom")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "unit")!;

        ((int)package["formatVersion"]!).Should().Be(24);
        unit["config"]!["lookup"]!.AsObject().Select(p => p.Key).Should().Equal("activeField");
        ((string?)unit["config"]!["lookup"]!["activeField"]).Should().Be("unit.active");
    }

    [Fact]
    public void Format24_ActiveFieldOnly_PassesBothGates()
    {
        var package = Item(24, ActiveOnly);

        Server(package).Should().BeEmpty();
        Evaluator.Evaluate(package).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Format23_ActiveFieldOnly_RejectedByBothGates()
    {
        var package = Item(23, ActiveOnly);

        var errors = Server(package);
        errors.Should().Contain(e => e.Contains("config.lookup.module 必填"));
        errors.Should().Contain(e => e.Contains("config.lookup.match 至少一項"));
        errors.Should().Contain(e => e.Contains("查表至少要設定取值或候選其中一項"));
        Evaluator.Evaluate(package).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData(23)]
    [InlineData(24)]
    public void LegacyShape_StillPassesBothGates(int format)
    {
        var package = Item(format, Legacy);

        Server(package).Should().BeEmpty();
        Evaluator.Evaluate(package).IsValid.Should().BeTrue();
    }

    /// <summary>只要多帶了任何一個鍵（值是 null、false 也算），就照一般查表要求，不默默當成只做啟用過濾。</summary>
    [Theory]
    [InlineData("""{}""")]
    [InlineData("""{ "activeField": null }""")]
    [InlineData("""{ "activeField": 1 }""")]
    [InlineData("""{ "activeField": "unit.active", "except": false }""")]
    [InlineData("""{ "activeField": "unit.active", "except": true }""")]
    [InlineData("""{ "activeField": "unit.active", "asSystem": true }""")]
    [InlineData("""{ "activeField": "unit.active", "module": "item-uom" }""")]
    [InlineData("""{ "activeField": "unit.active", "match": [] }""")]
    [InlineData("""{ "activeField": "unit.active", "candidates": "item-uom.unit" }""")]
    public void Format24_OtherIncompleteShapes_Rejected(string lookup) =>
        Server(Item(24, lookup)).Should().Contain(e => e.Contains("config.lookup"));

    [Theory]
    [InlineData("""{ "activeField": "unit.name" }""", "unit")]
    [InlineData("""{ "activeField": "unit.missing" }""", "unit")]
    [InlineData("""{ "activeField": "unit.active" }""", "ratio")]
    public void Format24_ActiveFieldMustBeBooleanOfTheReferencedModule(string lookup, string field) =>
        Server(Item(24, lookup, field)).Should().Contain(e => e.Contains($"item-uom.{field}.lookup"));

    [Fact]
    public void Format24_DefaultChainLayer_CannotBeActiveFieldOnly()
    {
        var package = Item(24, ActiveOnly);
        var config = (JsonObject)package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "item-uom")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == "unit")!["config"]!;
        config["defaultChain"] = JsonNode.Parse($$"""[ { "lookup": {{ActiveOnly}} } ]""");

        Server(package).Should().Contain(e => e.Contains("查表層要有 value"));
    }
}
