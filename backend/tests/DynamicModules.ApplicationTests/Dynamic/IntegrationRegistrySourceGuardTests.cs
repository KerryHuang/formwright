using System.Text.RegularExpressions;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.ApplicationTests.Common;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #578：整合的登記（ItemsJson）與宣告（IntegrationsJson）只有 <see cref="IntegrationRegistry"/> 能碰，其他地方拿到的一律是驗過的內容；
/// 自己讀原文會在資料損壞時丟例外變成 500，或把損壞當成空的而放行。限制的是「屬性能在哪個檔出現」，不是解析的寫法，所以先存成變數、換一種解析 API 都躲不過。
/// </summary>
public class IntegrationRegistrySourceGuardTests
{
    /// <summary>可以出現這兩個屬性的檔：唯一入口、實體定義、EF 對應。</summary>
    private static readonly string[] Allowed = ["App.cs", "AppConfigurations.cs", "IntegrationRegistry.cs"];
    private static readonly Regex Property = new(@"\b(ItemsJson|IntegrationsJson)\b", RegexOptions.Compiled);
    /// <summary>字串（含原始字串）整段保留，註解拿掉：字串裡的 // 不是註解，註解裡提到屬性不算使用。</summary>
    private static readonly Regex Comments = new(@"(?<keep>""{3,}[\s\S]*?""{3,}|@""(?:""""|[^""])*""|""(?:\\.|[^""\\\n])*""|'(?:\\.|[^'\\\n])+')|//[^\n]*|/\*[\s\S]*?\*/", RegexOptions.Compiled);

    private static bool Touches(string source) => Property.IsMatch(Comments.Replace(source, m => m.Groups["keep"].Value));

    [Fact]
    public void RegistryProperties_AreTouchedOnlyByTheRegistry_578()
    {
        var separator = Path.DirectorySeparatorChar;
        var files = Directory.EnumerateFiles(Path.Combine(BuiltinServerTextTests.RepoRoot(), "backend", "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Contains($"{separator}obj{separator}") && !f.Contains($"{separator}bin{separator}") && !f.Contains("Migrations")).ToList();
        files.Should().HaveCountGreaterThan(500, "路徑錯了就什麼都掃不到");
        files.Where(f => Touches(File.ReadAllText(f))).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal).Should().Equal(Allowed, "其他地方改用 IntegrationRegistry");
    }

    /// <summary>掃描器本身：各種繞過寫法都要抓到，註解裡提到不算。</summary>
    [Theory]
    [InlineData("var items = JsonSerializer.Deserialize<IntegrationItems>(row.ItemsJson);", true)]
    [InlineData("var raw = row.ItemsJson;\nvar document = JsonDocument.Parse(raw);", true)]
    [InlineData("using Items = X.IntegrationItems;\nvar r = row; var items = Read<Items>(r . ItemsJson);", true)]
    [InlineData("if (row is { ItemsJson: var raw }) Use(raw);", true)]
    [InlineData("Func<App, string?> read = a => a.IntegrationsJson;", true)]
    [InlineData("query.Select(r => EF.Property<string>(r, \"ItemsJson\"));", true)]
    [InlineData("var url = \"http://x\"; Use(row.ItemsJson);", true)]
    [InlineData("// 存進 ItemsJson\nvar x = 1;", false)]
    [InlineData("/// <summary>取自整合的 ItemsJson</summary>\nvar x = 1;", false)]
    [InlineData("/* JsonDocument.Parse(row.ItemsJson)\n */ var x = 1;", false)]
    [InlineData("var x = IntegrationRegistry.Items(row);", false)]
    [InlineData("var x = plan.OtherItemsJson2;", false)]
    public void Scanner_CatchesEveryWayIn_IgnoresComments_578(string source, bool caught) => Touches(source).Should().Be(caught);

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
    [InlineData("""{ "conversions": null, "conversionIds": { "existing": 123 } }""")]
    [InlineData("""{ "fields": [], "events": [], "checks": [], "conversions": null }""")]
    [InlineData("""{ "fields": [], "events": [], "checks": [], "conversions": [], "conversionIds": { "existing": 123 } }""")]
    [InlineData("""{ "fields": null, "events": [], "checks": [] }""")]
    [InlineData("""{ "events": [], "checks": [] }""")]
    [InlineData("""{ "fields": [ { "module": "a", "code": "b" } ], "events": [], "checks": [] }""")]
    [InlineData("""{ "fields": [ { "module": "a", "code": "b", "fieldId": -1 } ], "events": [], "checks": [] }""")]
    [InlineData("""{ "fields": [ { "module": "a", "code": "b", "fieldId": 1 }, { "module": "a", "code": "c", "fieldId": 1 } ], "events": [], "checks": [] }""")]
    [InlineData("""{ "fields": [], "events": [ "e", "e" ], "checks": [] }""")]
    [InlineData("""{ "fields": [], "events": [ "" ], "checks": [] }""")]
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
        IntegrationItems.TryParse("""{ "fields": [ { "module": "a", "code": "b", "fieldId": 1 } ], "events": [ "e" ], "checks": [] }""").Should().NotBeNull("格式 13 之前沒有轉換與之後才加的鍵");
        IntegrationItems.TryParse("""{ "fields": [], "events": [ "e" ], "checks": [], "conversions": [ "c" ], "suspendedActive": null }""").Should().NotBeNull("沒暫停過，也還沒記轉換 id");
        IntegrationItems.TryParse("""{ "fields": [], "events": [ "e" ], "checks": [], "suspendedActive": { "events": [ "e" ], "checks": [] } }""").Should().NotBeNull("暫停紀錄是有轉換之前寫的");
        IntegrationDeclarations.TryParse(null).Should().BeEmpty("沒有整合的積木包");
        IntegrationDeclarations.TryParse("""[ { "code": "a", "name": { "zh-TW": "a" }, "with": [ { "id": "pp", "modules": ["mm"] } ] } ]""").Should().ContainSingle();
    }
}
