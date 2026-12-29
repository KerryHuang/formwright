using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.AppService.Upgrade;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 40（s4p3，設計 §12.1）：轉換明細的 limit（K-09）、佔用效果的 locksSource 與 claim 的 inUseHint（K-10）、整合欄位的彙總型別。
/// 39 以下帶了整份拒絕（AppJson、schema 同案）；形狀由驗證器擋。用內建庫存與生產套件當樣本（驗收 T-P48 (c)(e)、T-P57 第 5 步）。
/// </summary>
public class AppFormat40Tests
{
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static JsonNode Load(string id) => JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), $"{id}.app.json")))!;

    private static List<string> Errors(JsonNode p)
    {
        var parsed = AppJson.Parse(p.ToJsonString());
        if (parsed.Errors.Count > 0) return parsed.Errors.ToList();
        return AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    private static JsonObject FromProduction(JsonNode p) =>
        p["integrations"]!.AsArray().OfType<JsonObject>().Single(g => (string?)g["code"] == "fromProduction");

    private static JsonObject Effect(JsonNode events, string ev, string fx) =>
        events.AsArray().OfType<JsonObject>().Single(e => (string?)e["code"] == ev)["effects"]!.AsArray().OfType<JsonObject>().Single(x => (string?)x["code"] == fx);

    private static JsonObject Lines(JsonNode p) => (JsonObject)FromProduction(p)["conversions"]![0]!["lines"]!;

    [Fact]
    public void Current_format_is_40()
    {
        AppPackageData.CurrentFormatVersion.Should().Be(40);
        AppPackageValidator.AllocationSourceFormatVersion.Should().Be(40);
    }

    [Theory]
    [InlineData("inventory")]
    [InlineData("production")]
    public void Builtin_packages_are_valid_at_40(string id)
    {
        var p = Load(id);
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    /// <summary>T-P48 (c) 舊格式寫了 limit、T-P57 第 5 步舊格式寫 locksSource：整份拒絕（AppJson 與 schema）；剝掉格式 40 的內容後合法。</summary>
    [Fact]
    public void Format_39_rejects_limit_locks_source_and_in_use_hint()   // T-P48 (c)、T-P57 第 5 步
    {
        var p = Load("inventory");
        p["formatVersion"] = 39;
        var errors = Errors(p);
        errors.Should().Contain(e => e.Contains("limit") && e.Contains("formatVersion 40"));
        errors.Should().Contain(e => e.Contains("locksSource") && e.Contains("formatVersion 40"));
        errors.Should().Contain(e => e.Contains("inUseHint") && e.Contains("formatVersion 40"));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();

        AppSchemaTests.StripFormat40(p);
        Errors(p).Should().BeEmpty();
        Evaluator.Evaluate(p).IsValid.Should().BeTrue();
    }

    /// <summary>T-P48 (c)：沒寫 limit 當 always（存檔時檢查）；未知值、數字整份拒絕。</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("\"always\"", true)]
    [InlineData("\"onConvert\"", true)]
    [InlineData("\"sometimes\"", false)]
    [InlineData("5", false)]
    public void Limit_values(string? limit, bool accepted)   // T-P48 (c)
    {
        var p = Load("inventory");
        var lines = Lines(p);
        lines.Remove("limit");
        if (limit is not null) lines["limit"] = JsonNode.Parse(limit);
        var errors = Errors(p);
        (errors.Count == 0).Should().Be(accepted, string.Join("；", errors));
        Evaluator.Evaluate(p).IsValid.Should().Be(accepted);
        if (limit is null)
            AppJson.Parse(p.ToJsonString()).V2!.Integrations.Single(g => g.Code == "fromProduction").Conversions!.Single().Lines!.Limit.Should().BeNull("沒寫就是預設 always");
    }

    /// <summary>T-P57 第 5 步：create 效果寫 locksSource 拒絕；inUseHint 只能在 claim、每個語系要有字。</summary>
    [Fact]
    public void Locks_source_only_on_claim_and_release_in_use_hint_only_on_claim()   // T-P57 第 5 步
    {
        var prod = Load("production");
        Effect(prod["events"]!, "prod-wo-materials-from-bom", "materials")["locksSource"] = false;
        Errors(prod).Should().Contain(e => e.Contains("effects[materials].locksSource") && e.Contains("只能用在 claim、release 效果"));

        var inv = Load("inventory");
        var events = FromProduction(inv)["events"]!;
        Effect(events, "inv-wo-reserve", "release")["inUseHint"] = JsonNode.Parse("""{ "zh-TW": "先釋放" }""");
        Errors(inv).Should().Contain(e => e.Contains("effects[release].inUseHint") && e.Contains("只能用在 claim 效果"));

        inv = Load("inventory");
        Effect(FromProduction(inv)["events"]!, "inv-wo-reserve", "reserve")["inUseHint"] = JsonNode.Parse("""{ "zh-TW": " " }""");
        Errors(inv).Should().Contain(e => e.Contains("effects[reserve].inUseHint") && e.Contains("每個語系都要有文字"));

        // 鎖來源（沒寫或 true）的佔用不會有「佔用中不能改」這個提示，寫了整份拒絕（s4p3 審查 S2）
        foreach (var locks in new[] { null, "true" })
        {
            inv = Load("inventory");
            var claim = Effect(FromProduction(inv)["events"]!, "inv-wo-reserve", "reserve");
            claim.Remove("locksSource");
            if (locks is not null) claim["locksSource"] = JsonNode.Parse(locks);
            Errors(inv).Should().Contain(e => e.Contains("effects[reserve].inUseHint") && e.Contains("locksSource: false"));
            claim.Remove("inUseHint");
            Errors(inv).Should().BeEmpty("不寫提示就合法");
        }

        inv = Load("inventory");
        Effect(FromProduction(inv)["events"]!, "inv-wo-reserve", "reserve")["locksSource"] = "no";
        Errors(inv).Should().Contain(e => e.Contains("locksSource"));
        Evaluator.Evaluate(inv).IsValid.Should().BeFalse();
    }

    /// <summary>整合欄位的彙總：39 以下型別拒絕（schema 同案）；40 起 function、sourceField、condition 的欄位解析不到都報錯。</summary>
    [Fact]
    public void Integration_rollup_needs_format_40_and_a_valid_shape()
    {
        var p = Load("inventory");
        AppSchemaTests.StripFormat40(p);
        p["formatVersion"] = 39;
        FromProduction(p)["fields"]!.AsArray().Add(JsonNode.Parse("""
            { "module": "issue", "block": "main", "code": "lineCount", "type": "rollup", "label": { "zh-TW": "列數" },
              "config": { "rollup": { "sourceField": "issue-line.issue", "function": "count" } } }
            """));
        Errors(p).Should().Contain(e => e.Contains("issue.lineCount].type") && e.Contains("格式 40 起可為彙總"));
        Evaluator.Evaluate(p).IsValid.Should().BeFalse();

        var q = Load("inventory");
        var materialLines = FromProduction(q)["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["code"] == "materialLines");
        var rollup = (JsonObject)materialLines["config"]!["rollup"]!;
        rollup["function"] = "avg";
        Errors(q).Should().Contain(e => e.Contains("issue.materialLines") && e.Contains("function 只能是 sum、count、min、max"));
        rollup["function"] = "count";
        rollup["sourceField"] = "issue-line.item";
        Errors(q).Should().Contain(e => e.Contains("issue.materialLines") && e.Contains("sourceField 要是積木包內指向 issue 的明細參照"));
        rollup["sourceField"] = "issue-line.issue";
        rollup["condition"] = JsonNode.Parse("""{ "field": "issue-line.nope", "op": "isNotEmpty" }""");
        Errors(q).Should().Contain(e => e.Contains("issue.materialLines") && e.Contains("issue-line.nope"));
    }

    /// <summary>
    /// 整合彙總條件的寫法和一般模組同一套（s4p3 第二輪審查 N1）：選項值一律 opt_&lt;代號&gt;，單值、陣列、巢狀都一樣；
    /// 沒有前綴、不存在的選項、不存在的 fieldRef、形狀不對，套件驗證就整份拒絕，不留到開啟時才失敗。
    /// </summary>
    [Theory]
    [InlineData("""{ "field": "kind", "op": "eq", "value": "opt_draft" }""", null)]
    [InlineData("""{ "field": "issue-line.kind", "op": "in", "value": ["opt_draft", "opt_done"] }""", null)]
    [InlineData("""{ "field": "qty", "op": "gt", "value": { "fieldRef": "issue-line.stockQty" } }""", null)]
    [InlineData("""{ "field": "woMaterial", "op": "eq", "value": { "fieldRef": "issue-line.returnMaterial" } }""", null)]
    [InlineData("""{ "all": [ { "any": [ { "field": "kind", "op": "eq", "value": "opt_draft" } ] }, { "field": "qty", "op": "gt", "value": 0 } ] }""", null)]
    [InlineData("""{ "field": "kind", "op": "eq", "value": "draft" }""", "draft")]
    [InlineData("""{ "field": "kind", "op": "in", "value": ["opt_draft", "done"] }""", "done")]
    [InlineData("""{ "field": "kind", "op": "eq", "value": 3 }""", "3")]
    [InlineData("""{ "field": "kind", "op": "eq", "value": "opt_nope" }""", "opt_nope")]
    [InlineData("""{ "field": "kind", "op": "in", "value": ["opt_draft", "opt_nope"] }""", "opt_nope")]
    [InlineData("""{ "field": "qty", "op": "gt", "value": { "fieldRef": "nope" } }""", "issue-line.nope")]
    [InlineData("""{ "field": "qty", "op": "gt", "value": { "fieldRef": "issue.no" } }""", "issue.no")]
    [InlineData("""{ "field": "qty", "op": "gt", "value": { "fieldref": "stockQty" } }""", "fieldRef")]
    [InlineData("""{ "field": "nope", "op": "isNotEmpty" }""", "issue-line.nope")]
    [InlineData("""{ "all": [ { "any": [ { "field": "kind", "op": "eq", "value": "draft" } ] } ] }""", "draft")]
    [InlineData("""{ "all": [ { "any": [ { "field": "qty", "op": "gt", "value": { "fieldRef": "nope" } } ] } ] }""", "issue-line.nope")]
    [InlineData("""{ "all": { "field": "qty", "op": "gt", "value": 0 } }""", "格式錯誤")]
    [InlineData("""{ "any": [ "kind" ] }""", "格式錯誤")]
    [InlineData("""{ "op": "isNotEmpty" }""", "欄位")]
    public void N1_Integration_rollup_condition_uses_the_module_condition_syntax(string condition, string? error)
    {
        var p = Load("inventory");
        // 領退料明細多一個下拉欄位當樣本；woMaterial、returnMaterial 是同一個整合先宣告的欄位
        p["modules"]!.AsArray().OfType<JsonObject>().Single(m => (string?)m["code"] == "issue-line")["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse("""
            { "code": "kind", "type": "enum", "label": { "zh-TW": "類別" }, "config": {},
              "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null }, { "code": "done", "label": { "zh-TW": "完成" }, "color": null } ] }
            """));
        var materialLines = FromProduction(p)["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["code"] == "materialLines");
        materialLines["config"]!["rollup"]!["condition"] = JsonNode.Parse(condition);
        var errors = Errors(p);
        if (error is null) errors.Should().BeEmpty();
        else errors.Should().Contain(e => e.Contains("issue.materialLines") && e.Contains("條件") && e.Contains(error));
    }

    /// <summary>
    /// #565：整合彙總條件的寫法錯誤（不認得的運算子、少值或值的形狀不對、不認得的鍵、超過層數或個數上限）套件驗證就拒絕，
    /// 上限與條件解析器同一個來源，不留到開啟時才失敗。
    /// </summary>
    [Theory]
    [InlineData("""{ "field": "qty", "op": "equals", "value": 1 }""")]
    [InlineData("""{ "field": "qty", "op": "contains", "value": "1" }""")]
    [InlineData("""{ "field": "qty", "op": "eq" }""")]
    [InlineData("""{ "field": "qty", "op": "eq", "value": null }""")]
    [InlineData("""{ "field": "qty", "op": "eq", "value": [1, 2] }""")]
    [InlineData("""{ "field": "qty", "op": "between", "value": [1] }""")]
    [InlineData("""{ "field": "qty", "op": "isEmpty", "value": 1 }""")]
    [InlineData("""{ "field": "qty", "op": "eq", "value": "abc" }""")]
    [InlineData("""{ "field": "qty", "op": "eq", "value": 1, "extra": 1 }""")]
    [InlineData("""{ "all": [ { "all": [ { "all": [ { "all": [ { "field": "qty", "op": "gt", "value": 0 } ] } ] } ] } ] }""")]
    [InlineData("tooMany")]
    public void Integration_rollup_condition_mistakes_are_rejected_565(string condition)
    {
        if (condition == "tooMany")
            condition = $$"""{ "all": [ {{string.Join(", ", Enumerable.Repeat("""{ "field": "qty", "op": "gt", "value": 0 }""", 21))}} ] }""";
        var p = Load("inventory");
        var materialLines = FromProduction(p)["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["code"] == "materialLines");
        materialLines["config"]!["rollup"]!["condition"] = JsonNode.Parse(condition);

        Errors(p).Should().Contain(e => e.Contains("issue.materialLines") && e.Contains("條件"));
    }

    /// <summary>#565：count 帶 aggregateField，套件驗證就拒絕（開啟時 FieldRules 不收）。</summary>
    [Fact]
    public void Integration_rollup_count_with_aggregate_field_is_rejected_565()
    {
        var p = Load("inventory");
        var materialLines = FromProduction(p)["fields"]!.AsArray().OfType<JsonObject>().Single(f => (string?)f["code"] == "materialLines");
        materialLines["config"]!["rollup"]!["aggregateField"] = "issue-line.qty";

        Errors(p).Should().Contain(e => e.Contains("issue.materialLines") && e.Contains("count"));
    }

    /// <summary>#565：報表條件對參照欄位寫 fieldRef，套件驗證就拒絕（事件與檢查的條件才收同一筆的另一個參照欄位）。</summary>
    [Theory]
    [InlineData("filters")]
    [InlineData("measure")]
    public void Report_condition_with_reference_field_ref_is_rejected_565(string where)
    {
        var p = Load("inventory");
        var definition = p["reports"]!.AsArray().OfType<JsonObject>().Single(r => (string?)r["code"] == "invStockBalance")["definition"]!;
        var filter = JsonNode.Parse("""{ "field": { "source": "main", "field": "move.warehouse", "via": null }, "op": "eq", "value": { "fieldRef": "move.lot" } }""");
        if (where == "filters") definition["filters"]!.AsArray().Add(filter);
        else definition["measures"]![0]!["condition"] = filter;

        Errors(p).Should().Contain(e => e.Contains("具體記錄") && e.Contains("move.warehouse"));
    }

    /// <summary>T-P48 (e)：升級比較只改 limit 也列出差異。</summary>
    [Fact]
    public void Upgrade_items_list_a_limit_only_change()   // T-P48 (e)
    {
        static string Props(JsonNode p) => JsonSerializer.Serialize(
            UpgradeItems.Extract(AppJson.Parse(p.ToJsonString()).V2!, _ => null, _ => true)["integration:fromProduction"].Props);
        var before = Load("inventory");
        var after = Load("inventory");
        Lines(after)["limit"] = "always";
        Props(after).Should().NotBe(Props(before));
    }
}
