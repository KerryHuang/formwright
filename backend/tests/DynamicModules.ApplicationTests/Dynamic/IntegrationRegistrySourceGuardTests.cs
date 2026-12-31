using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.ApplicationTests.Common;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #578：整合的登記（ItemsJson）與宣告（IntegrationsJson）只能經 <see cref="IntegrationItems.TryParse"/>、<see cref="IntegrationDeclarations.TryParse"/> 讀，
/// 讀不出來回 null、由呼叫端決定略過或拒絕；其他地方自己解析會在資料損壞時丟例外變成 500。
/// </summary>
public class IntegrationRegistrySourceGuardTests
{
    private const string Owner = "IntegrationModels.cs";
    private static readonly Regex Direct = new(
        @"Deserialize(Async)?<\s*(IntegrationItems|(List|IReadOnlyList|IEnumerable)<\s*AppIntegrationDecl\s*>|AppIntegrationDecl(\[\])?)\s*>"
        + @"|(JsonNode|JsonDocument)\.Parse\([^;]*\b(ItemsJson|IntegrationsJson)\b|Deserialize[^;(]*\([^;]*\b(ItemsJson|IntegrationsJson)\b", RegexOptions.Compiled);

    [Fact]
    public void Registry_IsParsedOnlyByTryParse_578()
    {
        var files = Directory.EnumerateFiles(Path.Combine(BuiltinServerTextTests.RepoRoot(), "backend", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")).ToList();
        files.Where(f => Direct.IsMatch(File.ReadAllText(f))).Select(Path.GetFileName).Should().Equal([Owner], "其他地方改用 TryParse／TryFind");
        // 會丟例外的公開入口不能再長出來
        typeof(IntegrationItems).GetMethod("Parse").Should().BeNull();
        typeof(IntegrationDeclarations).GetMethod("Parse").Should().BeNull();
        typeof(IntegrationDeclarations).GetMethod("Find").Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{ broken")]
    [InlineData("""{ "fields": [ null ] }""")]
    [InlineData("""{ "fields": [ { "fieldId": 1 } ] }""")]
    [InlineData("""{ "events": [ null ] }""")]
    [InlineData("""{ "events": "x" }""")]
    [InlineData("""{ "checks": [ null ] }""")]
    [InlineData("""{ "conversions": [ null ] }""")]
    [InlineData("""{ "conversionIds": null }""")]
    [InlineData("""{ "traceTotals": null }""")]
    [InlineData("""{ "notifyGroups": { "e": null } }""")]
    [InlineData("""{ "skippedFromStates": null }""")]
    [InlineData("""{ "suspendedActive": { "events": [ null ] } }""")]
    [InlineData("""{ "rewire": { "fields": { "a.b": null } } }""")]
    public void Items_Damaged_IsNull_578(string? json) => IntegrationItems.TryParse(json).Should().BeNull();

    [Theory]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("[ broken")]
    [InlineData("[ null ]")]
    [InlineData("""[ { "code": "a" } ]""")]
    [InlineData("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [ null ] } ]""")]
    [InlineData("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [], "events": [ null ] } ]""")]
    [InlineData("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [], "fields": [ null ] } ]""")]
    [InlineData("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [], "conversions": [ null ] } ]""")]
    [InlineData("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [], "traceTotals": [ null ] } ]""")]
    public void Declarations_Damaged_IsNull_578(string json) => IntegrationDeclarations.TryParse(json).Should().BeNull();

    [Fact]
    public void Healthy_IsRead_578()
    {
        IntegrationItems.TryParse("{}").Should().NotBeNull("還沒建立東西的登記");
        IntegrationItems.TryParse(IntegrationItems.Empty.ToJson()).Should().NotBeNull();
        IntegrationDeclarations.TryParse(null).Should().BeEmpty("沒有整合的積木包");
        IntegrationDeclarations.TryParse("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [ { "id": "p", "modules": ["m"] } ] } ]""").Should().ContainSingle();
    }
}
