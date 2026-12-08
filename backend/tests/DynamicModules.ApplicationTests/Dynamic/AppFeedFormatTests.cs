using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.DataFeedService;
using DynamicModules.TestSupport;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>格式 23 的 feeds（s2ha，tx1a §8.8）：22 以下整份拒絕（伺服器與 schema 同案）；格式 23 只收本積木包的模組、認得的來源與合法對應。</summary>
public class AppFeedFormatTests
{
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static List<string> Errors(string json)
    {
        var parsed = AppJson.Parse(json);
        if (parsed.Errors.Count > 0) return parsed.Errors.ToList();
        return AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    private static string WithFeed(Action<JsonObject> change)
    {
        var feeds = JsonNode.Parse(FeedTestPackages.DefaultFeeds)!.AsArray();
        change(feeds[0]!.AsObject());
        return FeedTestPackages.App(feeds: feeds.ToJsonString());
    }

    [Fact]
    public void Format23_ValidFeed_PassesBothGates()
    {
        Errors(FeedTestPackages.App()).Should().BeEmpty();
        Evaluator.Evaluate(JsonNode.Parse(FeedTestPackages.App())).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Format22_WithFeeds_IsRejectedByServerAndSchema()
    {
        var json = FeedTestPackages.App(formatVersion: 22);
        Errors(json).Should().Contain(e => e.Contains("feeds") && e.Contains("formatVersion 23 才支援"));
        Evaluator.Evaluate(JsonNode.Parse(json)).IsValid.Should().BeFalse();
        // 值是 null 也算（依原始鍵）
        var nullFeeds = FeedTestPackages.App(formatVersion: 22, feeds: "null");
        AppJson.Parse(nullFeeds).Errors.Should().Contain(e => e.Contains("formatVersion 23 才支援 feeds"));
    }

    [Fact]
    public void Format22_WithoutFeeds_StillPasses() => Errors(FeedTestPackages.App(formatVersion: 22, feeds: null)).Should().BeEmpty();

    [Theory]
    [InlineData("provider", "provider")]
    [InlineData("module", "module")]
    [InlineData("detailModule", "不能是明細模組")]
    [InlineData("unknownTarget", "沒有這個欄位")]
    [InlineData("unknownOutput", "沒有輸出欄位")]
    [InlineData("refWithoutLookup", "參照欄位要用 lookup")]
    [InlineData("lookupOtherApp", "lookup")]
    [InlineData("lookupWrongModule", "目標欄位必須是參照 ccy")]
    [InlineData("multiplyNotLooked", "要在同一個來源的 lookup 裡用到")]
    [InlineData("multiplyText", "multiply")]
    [InlineData("keyNotMapped", "必須是 map 裡的欄位")]
    [InlineData("keyEmpty", "key")]
    [InlineData("badCode", "code")]
    [InlineData("badBase", "base")]
    [InlineData("noBase", "必須宣告本位幣所在")]
    [InlineData("badMapShape", "要寫來源欄位名")]
    public void Format23_BadFeed_IsRejected(string change, string expected)
    {
        var json = WithFeed(f =>
        {
            var map = f["map"]!.AsObject();
            switch (change)
            {
                case "provider": f["provider"] = "nope"; break;
                case "module": f["module"] = "elsewhere"; break;
                case "detailModule": break;
                case "unknownTarget": map["nope"] = "rate"; break;
                case "unknownOutput": map["note"] = "nope"; break;
                case "refWithoutLookup": map["currency"] = "currency"; break;
                case "lookupOtherApp": map["currency"] = JsonNode.Parse("""{ "lookup": "other/ccy.code" }"""); break;
                case "lookupWrongModule": map["rateType"] = JsonNode.Parse("""{ "lookup": "ccy.code" }"""); break;
                case "multiplyNotLooked": map.Remove("currency"); map["note"] = "currency"; f["key"] = JsonNode.Parse("""["rateType", "date"]"""); break;
                case "multiplyText": map["rate"] = JsonNode.Parse("""{ "value": "rate", "multiply": "ccy.code" }"""); break;
                case "keyNotMapped": f["key"] = JsonNode.Parse("""["note"]"""); break;
                case "keyEmpty": f["key"] = new JsonArray(); break;
                case "badCode": f["code"] = "Bad_Code"; break;
                case "noBase": f.Remove("base"); break;
                case "badBase": f["base"] = JsonNode.Parse("""{ "flagged": "ccy.code", "value": "ccy.code" }"""); break;
                case "badMapShape": map["date"] = JsonNode.Parse("""{ "value": "date", "nope": "x" }"""); break;
            }
        });
        if (change == "detailModule")
            json = json.Replace(
                "\"code\": \"currency\", \"type\": \"reference\", \"label\": { \"zh-TW\": \"currency\" }, \"config\": { \"required\": true, \"refTarget\"",
                "\"code\": \"currency\", \"type\": \"reference\", \"label\": { \"zh-TW\": \"currency\" }, \"config\": { \"relation\": \"detail\", \"required\": true, \"refTarget\"");
        Errors(json).Should().Contain(e => e.Contains("feeds[") && e.Contains(expected));
    }

    [Fact]
    public void TooManyFeeds_IsRejected()
    {
        var feeds = new JsonArray();
        for (var i = 0; i < AppPackageValidator.MaxFeeds + 1; i++)
        {
            var feed = JsonNode.Parse(FeedTestPackages.DefaultFeeds)!.AsArray()[0]!.AsObject();
            feed["code"] = $"feed-{i}";
            feeds.Add(feed.DeepClone());
        }
        Errors(FeedTestPackages.App(feeds: feeds.ToJsonString())).Should().Contain($"feeds: 最多 {AppPackageValidator.MaxFeeds} 個");
    }

    [Fact]
    public void ProviderCatalog_MatchesTheSchemaEnum()
    {
        var schema = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")))!;
        var listed = schema["properties"]!["feeds"]!["items"]!["properties"]!["provider"]!["enum"]!.AsArray().Select(x => (string)x!).ToList();
        listed.Should().BeEquivalentTo(DataFeedProviderCatalog.Outputs.Keys);
    }
}
