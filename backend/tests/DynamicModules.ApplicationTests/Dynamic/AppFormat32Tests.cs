using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 32（s3c3，s3c 設計 §11.1）：每個新鍵在 31 以下整份拒絕（伺服器與 schema 同案），32 不因格式被擋、schema 收得進來。
/// 以內建 inventory 為基底，只在測試裡加新鍵（不改內建套件）；32 的語意驗證由 WebAPITests 的 CoreTwo* 測試套件證明。
/// </summary>
public class AppFormat32Tests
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

    /// <summary>內建 inventory；31 以下先拿掉它自己用到的格式 32 鍵。</summary>
    private static JsonNode Inventory(int format = 32)
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "inventory.app.json")))!;
        if (format < 39) AppSchemaTests.StripFormat39(p);   // 庫存 4.7.0 起用格式 39 的鍵（fl1 出貨單簽收註記）
        if (format < 32) AppSchemaTests.StripFormat32(p);
        p["formatVersion"] = format;
        return p;
    }

    private static JsonObject Field(JsonNode package, string module, string code) =>
        package["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == code)!.AsObject();

    private static JsonObject Conversion(JsonNode package, string code) =>
        package["conversions"]!.AsArray().Single(c => (string?)c!["code"] == code)!.AsObject();

    private const string Need32 = "formatVersion 32 才支援";

    private static void AssertGate(Action<JsonNode> addKey, string key)
    {
        var ok = Inventory();
        addKey(ok);
        Errors(ok.ToJsonString()).Should().NotContain(e => e.Contains(Need32));
        Evaluator.Evaluate(JsonNode.Parse(ok.ToJsonString())).IsValid.Should().BeTrue();

        var old = Inventory(31);
        addKey(old);
        Errors(old.ToJsonString()).Should().Contain(e => e.Contains(key) && e.Contains(Need32));
        Evaluator.Evaluate(JsonNode.Parse(old.ToJsonString())).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Builtin_inventory_passes_at_32()
    {
        Errors(Inventory().ToJsonString()).Should().BeEmpty();
        Evaluator.Evaluate(Inventory()).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Builtin_inventory_keys_are_rejected_at_31()
    {
        var old = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "inventory.app.json")))!;
        old["formatVersion"] = 31;
        var errors = Errors(old.ToJsonString());
        errors.Should().Contain(e => e.Contains("頂層 traceTotals") && e.Contains(Need32));
        errors.Should().Contain(e => e.Contains("config.linePick.multiple") && e.Contains(Need32));
        Evaluator.Evaluate(old).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Header_trace_relation_needs_format_32() =>
        AssertGate(p => Field(p, "sreturn", "fromShipment")["config"]!["relation"] = "headerTrace", "headerTrace");

    [Fact]
    public void Line_pick_match_and_defaults_need_format_32() =>
        AssertGate(p =>
        {
            var pick = Field(p, "sreturn-line", "sourceLine")["config"]!["linePick"]!.AsObject();
            pick.Remove("multiple");
            pick.Remove("defaults");
            pick["match"] ??= new JsonArray(new JsonObject { ["field"] = "shipment.customer", ["eq"] = "$parent.customer" });
        }, "config.linePick.match");

    [Fact]
    public void Default_chain_when_needs_format_32() =>
        AssertGate(p => Field(p, "receipt", "exchangeRate")["config"]!["defaultChain"]![0]!["when"] =
            new JsonObject { ["field"] = "lotControlled", ["eq"] = true }, "config.defaultChain[].when");

    [Fact]
    public void Conversion_any_of_needs_format_32() =>
        AssertGate(p =>
        {
            var lines = Conversion(p, "inv-shipment-to-sreturn")["lines"]!.AsObject();
            var where = lines["where"]!.DeepClone();
            lines.Remove("where");
            lines["anyOf"] = new JsonArray(where);
        }, "anyOf");

    [Fact]
    public void Conversion_where_on_empty_needs_format_32() =>
        AssertGate(p => Conversion(p, "inv-shipment-to-sreturn")["lines"]!["where"]!["onEmpty"] = "match", "onEmpty");

    [Fact]
    public void Header_condition_auto_transition_needs_format_32()
    {
        static void AddAuto(JsonNode p)
        {
            var transitions = p["workflows"]!.AsArray().First()!["transitions"]!.AsArray();
            var t = transitions.OfType<JsonObject>().First();
            t["auto"] = new JsonObject { ["field"] = "x", ["op"] = "gte", ["compareTo"] = "y" };
        }
        var old = Inventory(31);
        AddAuto(old);
        Errors(old.ToJsonString()).Should().Contain(e => e.Contains("表頭條件") && e.Contains(Need32));
        Evaluator.Evaluate(JsonNode.Parse(old.ToJsonString())).IsValid.Should().BeFalse();
        var ok = Inventory();
        AddAuto(ok);
        Errors(ok.ToJsonString()).Should().NotContain(e => e.Contains(Need32));
    }

    [Theory]
    [InlineData("fail")]
    [InlineData("MATCH")]
    public void Conversion_where_on_empty_takes_only_match_or_skip(string value)
    {
        var p = Inventory();
        Conversion(p, "inv-shipment-to-sreturn")["lines"]!["where"]!["onEmpty"] = value;
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("onEmpty") && e.Contains("match 或 skip"));
    }
}
