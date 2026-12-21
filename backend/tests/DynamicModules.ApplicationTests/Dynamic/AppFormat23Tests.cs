using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>格式 23（tx1a）：新鍵在 22 以下整份拒絕，schema 與伺服器同案（依原始鍵，值是 null 也算）；格式 23 同樣的寫法通過閘門。</summary>
public class AppFormat23Tests
{
    private static readonly string Dir = FindApps();
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(Dir, "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    /// <summary>以格式 22 的生產套件當基底（銷售已升格式 23）。</summary>
    private static JsonNode Sales(int format)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "production.app.json")))!;
        package["formatVersion"] = format;
        AppSchemaTests.StripProductionBom(package);   // 生產 3.3.0（s4p2）的物料表用到格式 30～37 的寫法
        // 格式 27（s3b4）才有的報表列結構與量值窗口：降到 22／23 當底時先拿掉帶這些鍵的報表，閘門本身不放寬
        if (package["reports"] is JsonArray reports)
            foreach (var report in reports.Where(r => r?["definition"] is JsonObject d &&
                         (d.ContainsKey("layout") || d["measures"] is JsonArray ms && ms.Any(m => m is JsonObject mo && mo.ContainsKey("window")))).ToList())
                reports.Remove(report);
        return package;
    }

    private static JsonObject Config(JsonNode package, string module, string field) =>
        (JsonObject)package["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == field)!["config"]!;

    private static void Apply(JsonNode package, string change)
    {
        var customer = Config(package, "workorder", "item");
        switch (change)
        {
            case "refGuardArray": customer["refGuard"] = JsonNode.Parse("""[ { "field": "partner/partner.status", "in": ["active"] } ]"""); break;
            case "refGuardEq": customer["refGuard"] = JsonNode.Parse("""{ "field": "partner/partner.status", "in": ["active"], "eq": true }"""); break;
            case "flagged": customer["defaultChain"] = JsonNode.Parse("""[ { "flagged": "partner/partner.active" } ]"""); break;
            case "flaggedNull": customer["defaultChain"] = JsonNode.Parse("""[ { "flagged": null } ]"""); break;
            case "onCreateOnly": customer["defaultChain"] = JsonNode.Parse("""[ { "ref": "customer", "field": "partner/partner.code", "onCreateOnly": true } ]"""); break;
            case "convert":
                customer["fill"] = JsonNode.Parse("""{ "mode": "default", "map": [ { "from": "partner/partner.code", "to": "workorder.itemName", "convert": { "multiply": "$parent.rateUnit" } } ] }""");
                break;
            case "roundUp": Config(package, "workorder", "remainingQty")["formula"] = "ROUNDUP({qty} * {completedQty}, 0)"; break;
            case "roundDown": Config(package, "workorder", "remainingQty")["formula"] = "rounddown({qty} * {completedQty}, 0)"; break;
            case "roundField": Config(package, "workorder", "remainingQty")["formula"] = "ROUND({qty} * {completedQty}, {completedQty})"; break;
            case "roundNested": Config(package, "workorder", "remainingQty")["formula"] = "ROUND(ROUND({qty}, 2) * {completedQty}, {qty})"; break;
            default: throw new ArgumentOutOfRangeException(nameof(change));
        }
    }

    [Fact]
    public void BaseSales_AtFormat22_PassesBothGates()
    {
        var package = Sales(22);
        Evaluator.Evaluate(package).IsValid.Should().BeTrue();
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
    }

    [Theory]
    [InlineData("refGuardArray")]
    [InlineData("refGuardEq")]
    [InlineData("flagged")]
    [InlineData("flaggedNull")]
    [InlineData("onCreateOnly")]
    [InlineData("convert")]
    [InlineData("roundUp")]
    [InlineData("roundDown")]
    [InlineData("roundField")]
    [InlineData("roundNested")]
    public void Format22_WithFormat23Key_IsRejectedByServer(string change)
    {
        var package = Sales(22);
        Apply(package, change);
        AppJson.Parse(package.ToJsonString()).Errors.Should().Contain(e => e.Contains("formatVersion 23 才支援"));
    }

    [Theory]
    [InlineData("refGuardArray")]
    [InlineData("refGuardEq")]
    [InlineData("flagged")]
    [InlineData("flaggedNull")]
    [InlineData("onCreateOnly")]
    [InlineData("convert")]
    public void Format22_WithFormat23ConfigKey_IsRejectedBySchema(string change)
    {
        var package = Sales(22);
        Apply(package, change);
        Evaluator.Evaluate(package).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("roundUp")]
    [InlineData("roundDown")]
    [InlineData("roundField")]
    [InlineData("roundNested")]
    public void Format23_SameKeys_PassTheFormatGate(string change)
    {
        var package = Sales(23);
        Apply(package, change);
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
    }

    [Fact]
    public void Format22_RoundWithLiteralDigits_StillAllowed()
    {
        var package = Sales(22);
        Config(package, "workorder", "remainingQty")["formula"] = "ROUND(ROUND({qty} * {completedQty}, 2) + 1, 0)";
        AppJson.Parse(package.ToJsonString()).Errors.Should().BeEmpty();
    }

    [Fact]
    public void Schema_MastersLimit_IsEight()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "app.schema.json")))!;
        schema.ToJsonString().Should().Contain("\"masters\":{\"type\":\"array\",\"maxItems\":8");
    }
}
