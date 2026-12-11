using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 30（s3c1，s3c 設計 §11.1）：每個新鍵在 29 以下整份拒絕（伺服器與 schema 同案），30 收得進來。
/// 以內建 maintenance 為基底，只在測試裡加新鍵（不改內建套件）。
/// </summary>
public class AppFormat30Tests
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

    private static JsonNode Maintenance(int format = 30)
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "maintenance.app.json")))!;
        p["formatVersion"] = format;
        return p;
    }

    private static JsonObject Field(JsonNode package, string module, string code) =>
        package["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).Single(f => (string?)f!["code"] == code)!.AsObject();

    private static void AssertGate(Action<JsonNode> addKey, string key, Func<int, JsonNode>? package = null)
    {
        package ??= Maintenance;
        var ok = package(30);
        addKey(ok);
        Errors(ok.ToJsonString()).Should().BeEmpty();
        Evaluator.Evaluate(JsonNode.Parse(ok.ToJsonString())).IsValid.Should().BeTrue();

        var old = package(29);
        addKey(old);
        Errors(old.ToJsonString()).Should().Contain(e => e.Contains(key) && e.Contains("formatVersion 30 才支援"));
        Evaluator.Evaluate(JsonNode.Parse(old.ToJsonString())).IsValid.Should().BeFalse();
    }

    [Fact]
    public void Builtin_maintenance_still_passes_at_30()
    {
        Errors(Maintenance().ToJsonString()).Should().BeEmpty();
        Evaluator.Evaluate(Maintenance()).IsValid.Should().BeTrue();
    }

    [Fact]
    public void Pattern_needs_format_30() =>
        AssertGate(p => Field(p, "repair", "otherNote")["config"] = new JsonObject { ["pattern"] = "[A-Z]+" }, "config.pattern");

    [Theory]
    [InlineData("otherNote", "(a)\\1", "有效規則運算式")]
    [InlineData("otherNote", "[a-", "有效規則運算式")]
    public void Pattern_bad_shape_is_rejected(string code, string pattern, string expected)
    {
        var p = Maintenance();
        Field(p, "repair", code)["config"] = new JsonObject { ["pattern"] = pattern };
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains(expected));
    }

    private static JsonNode Inventory(int format = 30)
    {
        var p = JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "inventory.app.json")))!;
        if (format < 31) AppSchemaTests.StripFormat31(p);   // 庫存 4.3.0 起用格式 31 的鍵（s3c3）
        p["formatVersion"] = format;
        return p;
    }

    /// <summary>明細模組加一個公式欄位（K-03 的 {$parent.x} 用）。</summary>
    private static void AddFormula(JsonNode package, string module, string formula)
    {
        var fields = package["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]![0]!["fields"]!.AsArray();
        fields.Add(new JsonObject
        {
            ["code"] = "c1Formula", ["type"] = "formula", ["label"] = new JsonObject { ["zh-TW"] = "c1Formula" },
            ["config"] = new JsonObject { ["formula"] = formula, ["resultType"] = "number" },
        });
    }

    [Fact]
    public void Parent_formula_needs_format_30()
    {
        var ok = Inventory();
        AddFormula(ok, "receipt-line", "{qty} * {$parent.exchangeRate}");
        Errors(ok.ToJsonString()).Should().BeEmpty();
        Evaluator.Evaluate(JsonNode.Parse(ok.ToJsonString())).IsValid.Should().BeTrue();

        var old = Inventory(29);
        AddFormula(old, "receipt-line", "{qty} * {$parent.exchangeRate}");
        Errors(old.ToJsonString()).Should().Contain(e => e.Contains("$parent") && e.Contains("formatVersion 30 才支援"));
        Evaluator.Evaluate(JsonNode.Parse(old.ToJsonString())).IsValid.Should().BeFalse();
    }

    [Theory]
    [InlineData("receipt", "{$parent.exchangeRate}", "只有明細模組")]
    [InlineData("receipt-line", "{$parent.nope}", "不存在的表頭欄位 nope")]
    [InlineData("receipt-line", "{$parent.lineTotal} * 2", "公式循環")]
    public void Parent_formula_bad_use_is_rejected(string module, string formula, string expected)
    {
        var p = Inventory();
        AddFormula(p, module, formula);
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains(expected));
    }

    /// <summary>inv-receipt-post 的 post 效果裡寫 move.warehouse 的那個 set。</summary>
    private static JsonObject WarehouseSet(JsonNode package) =>
        package["events"]!.AsArray().Single(e => (string?)e!["code"] == "inv-receipt-post")!["effects"]!.AsArray()
            .Single(fx => (string?)fx!["code"] == "post")!["set"]!.AsArray().Single(s => (string?)s!["to"] == "move.warehouse")!.AsObject();

    private static JsonObject WarehouseLookup() => new()
    {
        ["module"] = "warehouse", ["match"] = new JsonArray(new JsonObject { ["field"] = "warehouse.code", ["const"] = "W1" }),
        ["value"] = "warehouse.name", ["active"] = "warehouse.active", ["asSystem"] = true,
    };

    [Fact]
    public void Chain_needs_format_30() =>
        AssertGate(p =>
        {
            var set = WarehouseSet(p);
            var from = set["from"]!.DeepClone();
            set.Remove("from");
            set["chain"] = new JsonArray(new JsonObject { ["from"] = from }, new JsonObject { ["lookup"] = WarehouseLookup() });
        }, "set[].chain", Inventory);

    [Fact]
    public void Lookup_needs_format_30() =>
        AssertGate(p =>
        {
            var set = WarehouseSet(p);
            set.Remove("from");
            set["lookup"] = WarehouseLookup();
        }, "set[].lookup", Inventory);

    [Fact]
    public void Lines_need_format_30() =>
        AssertGate(p =>
        {
            var post = p["events"]!.AsArray().Single(e => (string?)e!["code"] == "inv-receipt-post")!["effects"]!.AsArray()
                .Single(fx => (string?)fx!["code"] == "post")!.AsObject();
            post["lines"] = new JsonArray(new JsonObject
            {
                ["module"] = "receipt-line",
                ["set"] = new JsonArray(new JsonObject { ["to"] = "receipt-line.qty", ["const"] = 1 }),
            });
        }, "lines", Inventory);

    [Fact]
    public void Lookup_referencing_unknown_field_is_rejected()
    {
        var p = Inventory();
        var set = WarehouseSet(p);
        set.Remove("from");
        var lookup = WarehouseLookup();
        lookup["value"] = "warehouse.nope";
        set["lookup"] = lookup;
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("warehouse.nope"));
    }

    [Fact]
    public void Pattern_on_non_text_field_is_rejected()
    {
        var p = Maintenance();
        var nonText = p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "repair")!["blocks"]!.AsArray()
            .SelectMany(b => b!["fields"]!.AsArray()).First(f => (string?)f!["type"] is "integer" or "decimal" or "date")!.AsObject();
        var config = nonText["config"] as JsonObject ?? new JsonObject();
        config["pattern"] = "\\d+";
        nonText["config"] = config;
        Errors(p.ToJsonString()).Should().Contain(e => e.Contains("只能用在文字欄位"));
    }
}
