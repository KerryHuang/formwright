using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 套件格式 42（ac2r 設計 §9）：linePick.where 的數字條件（R-01）、linePick.remainingOnly（#531）、upgradeTogether（R-03）、
/// 頂層 traceTotals 的唯一鍵加上 sum（§5.9）。用和會計無關的測試套件（訂單與帳單），證明平台不認得任何模組代號。
/// </summary>
public class AppFormat42Tests
{
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "r42-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    private static JsonNode Load() => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": 42,
          "manifest": { "id": "test-r42", "version": "1.0.0", "name": { "zh-TW": "格式 42（測試）" } },
          "groups": [],
          "modules": [
            {{Module("order", "no", Field("no", "text"))}},
            {{Module("oline", "memo", Field("order", "reference", """{ "refTarget": { "kind": "module", "key": "order" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("qty", "decimal", """{ "scale": 2 }"""), Field("done", "decimal", """{ "scale": 2 }"""))}},
            {{Module("bill", "no", Field("no", "text"), Field("fromOrder", "reference", """{ "refTarget": { "kind": "module", "key": "order" }, "readOnly": true }"""))}},
            {{Module("bline", "memo", Field("bill", "reference", """{ "refTarget": { "kind": "module", "key": "bill" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("qty", "decimal", """{ "scale": 2 }"""),
                Field("src", "reference", """
                  { "refTarget": { "kind": "module", "key": "oline" }, "relation": "lineTrace",
                    "linePick": { "pickerFields": ["memo", "qty"] } }
                  """))}}
          ],
          "conversions": [
            { "code": "r42-oline-to-bline", "name": { "zh-TW": "訂單轉帳單" }, "active": true, "source": "order", "target": "bill",
              "header": { "sourceField": "bill.fromOrder", "copy": [] },
              "lines": { "sourceModule": "oline", "targetModule": "bline", "sourceLineField": "bline.src",
                "quantity": { "from": "oline.qty", "to": "bline.qty" }, "copy": [] } }
          ]
        }
        """)!;

    private static JsonObject Src(JsonNode p) => p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "bline")!["blocks"]![0]!["fields"]!.AsArray()
        .Single(f => (string?)f!["code"] == "src")!.AsObject();

    private static JsonObject Pick(JsonNode p) => Src(p)["config"]!["linePick"]!.AsObject();

    private static List<string> Errors(JsonNode p)
    {
        var parsed = AppJson.Parse(p.ToJsonString());
        return parsed.Errors.Count > 0 ? parsed.Errors.ToList() : AppPackageValidator.Validate(parsed.V2!).Errors.ToList();
    }

    private static bool Schema(JsonNode p) => Evaluator.Evaluate(p).IsValid;

    [Fact]
    public void Current_format_is_42() => AppPackageData.CurrentFormatVersion.Should().Be(42);

    [Fact]
    public void Base_package_is_valid()
    {
        var p = Load();
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
    }

    // ── R-01：數字條件 ──

    [Theory]
    [InlineData("""{ "field": "oline.done", "op": "lt", "compareTo": { "field": "oline.qty" } }""")]
    [InlineData("""{ "field": "oline.qty", "op": "gt", "value": 0 }""")]
    [InlineData("""{ "field": "oline.qty", "op": "ne", "value": 0 }""")]
    public void R01_numeric_where_is_accepted_in_42(string where)
    {
        var p = Load();
        Pick(p)["where"] = JsonNode.Parse(where);
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
    }

    [Fact]
    public void R01_numeric_where_is_rejected_below_42()
    {
        var p = Load();
        Pick(p)["where"] = JsonNode.Parse("""{ "field": "oline.qty", "op": "gt", "value": 0 }""");
        p["formatVersion"] = 41;
        Errors(p).Should().Contain(e => e.Contains("42"));
        Schema(p).Should().BeFalse();
    }

    [Theory]
    [InlineData("""{ "field": "oline.memo", "op": "gt", "value": 0 }""")]                                        // T-AR29：指向文字欄位
    [InlineData("""{ "field": "oline.qty", "op": "between", "value": 0 }""")]                                    // 不認得的運算子
    [InlineData("""{ "field": "oline.qty", "op": "gt" }""")]                                                     // 沒有比較對象
    [InlineData("""{ "field": "oline.qty", "op": "gt", "value": 0, "compareTo": { "field": "oline.done" } }""")] // 兩個都寫
    [InlineData("""{ "field": "oline.qty", "op": "gt", "value": null }""")]                                      // null 不當沒寫
    [InlineData("""{ "field": "oline.qty", "op": "gt", "value": "0" }""")]                                       // 不是數字
    [InlineData("""{ "field": "oline.qty", "op": "gt", "value": 0, "in": ["x"] }""")]                            // 混用下拉條件
    [InlineData("""{ "field": "oline.qty", "op": "lt", "compareTo": { "field": "oline.memo" } }""")]             // 比較對象不是數字
    [InlineData("""{ "field": "oline.qty", "op": "lt", "compareTo": { "field": "order.no" } }""")]               // 不是同一記錄
    [InlineData("""{ "field": "oline.qty", "op": "lt", "compareTo": { "field": "oline.done", "x": 1 } }""")]     // 多的鍵
    [InlineData("""{ "field": "oline.qty", "value": 0 }""")]                                                     // 只有比較對象、沒有運算子
    public void R01_bad_numeric_where_is_rejected(string where)
    {
        var p = Load();
        Pick(p)["where"] = JsonNode.Parse(where);
        Errors(p).Should().NotBeEmpty(where);
    }

    /// <summary>T-AR13：轉換與事件的明細條件和 linePick 共用型別的部分，帶數字鍵要拒收、不能默默略過。</summary>
    [Fact]
    public void R01_T_AR13_numeric_where_on_conversion_lines_is_rejected()
    {
        var p = Load();
        p["conversions"]![0]!["lines"]!["where"] = JsonNode.Parse("""{ "field": "oline.qty", "op": "gt", "value": 0 }""");
        Errors(p).Should().NotBeEmpty();
        Schema(p).Should().BeFalse();
    }

    // ── #531：已無可轉量的列不列出 ──

    [Fact]
    public void P531_remainingOnly_is_accepted_in_42_and_rejected_below()
    {
        var p = Load();
        Pick(p)["remainingOnly"] = true;
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
        p["formatVersion"] = 41;
        Errors(p).Should().Contain(e => e.Contains("42"));
        Schema(p).Should().BeFalse();
    }

    [Theory]
    [InlineData("\"yes\"")]
    [InlineData("null")]
    public void P531_remainingOnly_must_be_boolean(string value)
    {
        var p = Load();
        Pick(p)["remainingOnly"] = JsonNode.Parse(value);
        Errors(p).Should().NotBeEmpty(value);
    }

    /// <summary>沒有以這個欄位當追溯欄位的明細轉換，宣告就永遠不生效：套件驗證直接拒絕。</summary>
    [Fact]
    public void P531_remainingOnly_needs_a_line_conversion_using_this_field()
    {
        var p = Load();
        Pick(p)["remainingOnly"] = true;
        p["conversions"] = new JsonArray();
        Errors(p).Should().Contain(e => e.Contains("remainingOnly"));
    }

    // ── R-03：一起套用的項目 ──

    [Fact]
    public void R03_upgradeTogether_is_accepted_in_42_and_rejected_below()
    {
        var p = Load();
        p["upgradeTogether"] = JsonNode.Parse("""[ { "items": ["field:oline.qty", "field:oline.done"] } ]""");
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
        p["formatVersion"] = 41;
        Errors(p).Should().Contain(e => e.Contains("upgradeTogether"));
        Schema(p).Should().BeFalse();
    }

    [Theory]
    [InlineData("""[ { "items": ["field:oline.qty", "field:oline.nope"] } ]""")]                                                                 // 識別打錯
    [InlineData("""[ { "items": ["field:oline.qty"] } ]""")]                                                                                     // 只有一項
    [InlineData("""[ { "items": ["field:oline.qty", "field:oline.qty"] } ]""")]                                                                  // 同一項寫兩次
    [InlineData("""[ { "items": ["field:oline.qty", "field:oline.done"] }, { "items": ["field:oline.done", "field:oline.memo"] } ]""")]           // 同一項在兩組
    [InlineData("""[ { "items": ["field:oline.qty", null] } ]""")]
    [InlineData("""[ { "items": ["field:oline.qty", "field:oline.done"], "x": 1 } ]""")]
    [InlineData("""[ null ]""")]
    [InlineData("null")]
    public void R03_bad_upgradeTogether_is_rejected(string groups)
    {
        var p = Load();
        p["upgradeTogether"] = JsonNode.Parse(groups);
        Errors(p).Should().NotBeEmpty(groups);
    }

    /// <summary>帶群組的項目用套件的群組代號識別；寫編號一律拒絕（編號是各客戶自己的，寫了也對不到）。</summary>
    [Theory]
    [InlineData("fieldAccess:oline.done:viewer", true)]
    [InlineData("permission:order:viewer", true)]
    [InlineData("fieldAccess:oline.done:1", false)]
    [InlineData("permission:order:1", false)]
    [InlineData("fieldAccess:oline.done:nobody", false)]
    [InlineData("field:oline.done:viewer", false)]
    public void R03_group_items_use_the_package_group_code(string id, bool accepted)
    {
        var p = Load();
        p["groups"] = JsonNode.Parse("""[ { "code": "viewer", "name": { "zh-TW": "檢視" } } ]""");
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "order")!["permissions"] = JsonNode.Parse("""
            [ { "group": "viewer", "privileges": { "read": true, "add": false, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false }, "scope": "all" } ]
            """);
        p["fieldAccess"] = JsonNode.Parse("""[ { "field": "oline.done", "group": "viewer", "access": "hidden" } ]""");
        Errors(p).Should().BeEmpty("夾具本身要合法");
        p["upgradeTogether"] = new JsonArray(new JsonObject { ["items"] = new JsonArray(id, "field:oline.qty") });
        if (accepted) Errors(p).Should().BeEmpty();
        else Errors(p).Should().ContainSingle().Which.Should().Contain(id);
    }

    // ── 格式錯誤訊息的語系 ──

    /// <summary>格式 42 新增的每一種格式錯誤都有四語（匯入畫面照使用者的語系顯示），不是只有繁中。</summary>
    [Theory]
    [InlineData("where", """{ "field": "oline.done", "op": "lt", "value": 1, "in": ["a"] }""")]
    [InlineData("where", """{ "op": "lt", "value": 1 }""")]
    [InlineData("where", """{ "field": "oline.done", "op": "like", "value": 1 }""")]
    [InlineData("where", """{ "field": "oline.done", "op": "lt" }""")]
    [InlineData("where", """{ "field": "oline.done", "op": "lt", "value": "x" }""")]
    [InlineData("where", """{ "field": "oline.done", "op": "lt", "compareTo": { "field": "bill.no" } }""")]
    [InlineData("where", """{ "field": "oline.memo", "op": "lt", "value": 1 }""")]
    [InlineData("remainingOnly", "\"yes\"")]
    [InlineData("conversions", "[]")]
    [InlineData("upgradeTogether", """[ { "items": ["field:oline.qty"] } ]""")]
    [InlineData("upgradeTogether", """[ { "items": ["field:oline.qty", "field:oline.qty"] } ]""")]
    [InlineData("upgradeTogether", """[ { "items": ["field:oline.qty", "field:oline.nope"] } ]""")]
    public void Format_errors_are_localized(string key, string value)
    {
        var p = Load();
        if (key == "conversions") Pick(p)["remainingOnly"] = true;
        if (key is "conversions" or "upgradeTogether") p[key] = JsonNode.Parse(value);
        else Pick(p)[key] = JsonNode.Parse(value);
        var parsed = AppJson.Parse(p.ToJsonString());
        parsed.Errors.Should().BeEmpty("這些是驗證器的錯誤，不是解析的錯誤");
        var refs = AppPackageValidator.Validate(parsed.V2!).ErrorRefs;
        refs.Should().NotBeEmpty();
        foreach (var locale in new[] { "en-US", "th", "vi" })
            refs.Select(r => r.Resolve(locale)).Should().NotContain(t => System.Text.RegularExpressions.Regex.IsMatch(t, "[\\u4e00-\\u9fff]"), locale);
    }

    // ── §5.9：頂層 traceTotals 的唯一鍵加上 sum ──

    private static JsonNode TwoSources(string secondSum)
    {
        var p = Load();
        Src(p)["config"]!.AsObject().Remove("linePick");
        Src(p)["config"]!["readOnly"] = true;
        var done = p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "oline")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "done")!.AsObject();
        done["config"] = JsonNode.Parse("""{ "scale": 2, "readOnly": true, "traceTotal": { "manual": "none" } }""");
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == "bline")!["blocks"]![0]!["fields"]!.AsArray()
            .Add(JsonNode.Parse(Field("extra", "decimal", """{ "scale": 2 }""")));
        p["traceTotals"] = new JsonArray(
            JsonNode.Parse("""{ "target": "oline.done", "module": "bline", "trace": "bline.src", "sum": "bline.qty" }"""),
            JsonNode.Parse($$"""{ "target": "oline.done", "module": "bline", "trace": "bline.src", "sum": "{{secondSum}}" }"""));
        return p;
    }

    [Fact]
    public void Sec59_two_sources_differing_only_by_sum_are_accepted_in_42_and_rejected_below()
    {
        var p = TwoSources("bline.extra");
        Errors(p).Should().BeEmpty();
        p["formatVersion"] = 41;
        Errors(p).Should().Contain(e => e.Contains("重複宣告"));
    }

    [Fact]
    public void Sec59_identical_sources_are_rejected_in_42() =>
        Errors(TwoSources("bline.qty")).Should().Contain(e => e.Contains("重複宣告"));
}
