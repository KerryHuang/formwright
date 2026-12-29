using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PlanService;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>套件格式 41（s4p4，s4p 設計 §8.1）：計畫 plans。用內建採購套件當樣本，逐項改壞（T-P51、T-P59 第 3 步、T-P30 的套件驗證）。</summary>
public class AppFormat41Tests
{
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(FindApps(), "app.schema.json")));

    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static JsonNode Load() => JsonNode.Parse(File.ReadAllText(Path.Combine(FindApps(), "purchase.app.json")))!;
    private static JsonObject Plan(JsonNode p) => p["plans"]![0]!.AsObject();
    private static JsonObject Module(JsonNode p, string code) => p["modules"]!.AsArray().OfType<JsonObject>().Single(m => (string?)m["code"] == code);
    private static JsonArray Fields(JsonNode p, string module) => Module(p, module)["blocks"]![0]!["fields"]!.AsArray();
    private static JsonObject Field(JsonNode p, string module, string code) => Fields(p, module).OfType<JsonObject>().Single(f => (string?)f["code"] == code);

    private static List<string> Errors(JsonNode p)
    {
        var parsed = AppJson.Parse(p.ToJsonString());
        return parsed.Errors.Count > 0 ? parsed.Errors.ToList() : AppPackageValidator.Validate(parsed.V2!, Masters.Value).Errors.ToList();
    }

    /// <summary>同實際開啟：目錄把內建主檔一起交給驗證器，才檢查得到品項的欄位與選項。</summary>
    private static readonly Lazy<Dictionary<string, AppPackageData>> Masters = new(() => Directory.GetFiles(FindApps(), "*.app.json")
        .Select(f => AppJson.Parse(File.ReadAllText(f)).V2).OfType<AppPackageData>().Where(x => x.Manifest.IsMaster).ToDictionary(x => x.Manifest.Id));

    private static bool Schema(JsonNode p) => Evaluator.Evaluate(p).IsValid;

    [Fact]
    public void Current_format_is_41()
    {
        AppPackageData.CurrentFormatVersion.Should().Be(41);
        AppPackageValidator.PlanFormatVersion.Should().Be(41);
    }

    [Fact]
    public void Builtin_purchase_is_valid()
    {
        var p = Load();
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
    }

    [Fact]
    public void Plans_in_format_40_are_rejected_whole()
    {
        var p = Load();
        p["formatVersion"] = 40;
        Errors(p).Should().Contain(e => e.Contains("formatVersion 41 才支援 plans"));
        Schema(p).Should().BeFalse();
        AppSchemaTests.StripFormat41(p);
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
    }

    /// <summary>顯式 null 也算帶了新鍵。</summary>
    [Fact]
    public void Null_plans_in_format_40_are_rejected()
    {
        var p = Load();
        AppSchemaTests.StripFormat41(p);
        p["formatVersion"] = 40;
        p["plans"] = null;
        Errors(p).Should().Contain(e => e.Contains("plans"));
    }

    // schema 為 true 的列：形狀看不出來、只有伺服器擋得到
    public static TheoryData<string, string, bool> Broken() => new()
    {
        { "schedule-active", "schedule.active", false },          // T-P51
        { "schedule-runas", "schedule.runAs", false },            // T-P51
        { "schedule-time", "schedule.time", false },
        { "results-missing", "runLog.results: 缺少 incomplete", true },   // T-P51
        { "otherwise-unknown", "otherwise[0].result", true },     // T-P51
        { "otherwise-core-code", "otherwise[0].result", true },
        { "otherwise-no-fallback", "otherwise", true },           // T-P51
        { "otherwise-in-output", "", false },                     // T-P59 第 3 步
        { "notes-single-choice", "runLog.columns.notes", true },  // T-P51
        { "note-is-reason", "runLog.note", true },                // T-P51
        { "note-is-line-field", "runLog.note", true },            // T-P51
        { "note-read-only", "runLog.note", true },
        { "bare-option-code", "supplyType", true },               // T-P51
        { "name-locale-missing", "缺少語系", true },
        { "rows", "runLog.rows", false },
        { "balance-not-declared", "with", true },
        { "balance-no-integration", "integration", true },
        { "unknown-state", "headerStates", true },
        { "qty-not-number", "qty", true },
        { "where-foreign-field", "subject.where", true },
        { "log-formula", "公式", true },                          // T-P30
        { "log-workflow", "狀態流程", true },                     // T-P30
        { "log-event-target", "自動動作", true },                 // T-P30
        { "log-conversion-target", "轉換", true },                // T-P30
        { "log-ondelete", "restrict", true },
        { "unknown-key", "", false },
        { "recycle", "", false },
        { "kind-net", "kind", false },
        { "supply-column-missing", "runLog.columns.supply", true },
        { "duplicate-code", "重複", true },
        { "supply-not-indexed", "isFilterable", true },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void Broken_plan_is_rejected_whole(string what, string expected, bool schemaAccepts)
    {
        var p = Load();
        var plan = Plan(p);
        var log = plan["runLog"]!.AsObject();
        switch (what)
        {
            case "schedule-active": plan["schedule"]!["active"] = true; break;
            case "schedule-runas": plan["schedule"]!["runAs"] = "someone"; break;
            case "schedule-time": plan["schedule"]!["time"] = "6:00"; break;
            case "results-missing": log["results"]!.AsObject().Remove("incomplete"); break;
            case "otherwise-unknown": plan["otherwise"]![0]!["result"] = "nope"; break;
            case "otherwise-core-code": plan["otherwise"]![0]!["result"] = "suggested"; break;
            case "otherwise-no-fallback": plan.Remove("otherwise"); break;
            case "otherwise-in-output": plan["outputs"]![0]!["otherwise"] = "selfMade"; break;
            case "notes-single-choice": Field(p, "reorder-line", "notes")["type"] = "enum"; break;
            case "note-is-reason": log["note"] = "reorder-run.reason"; break;
            case "note-is-line-field": log["note"] = "reorder-line.prNo"; break;
            case "note-read-only": Field(p, "reorder-run", "note")["config"] = new JsonObject { ["readOnly"] = true }; break;
            case "bare-option-code": plan["outputs"]![0]!["when"]!["any"]![1]!["value"] = "make"; break;
            case "name-locale-missing": plan["name"]!.AsObject().Remove("vi"); break;
            case "rows": log["rows"] = "all"; break;
            case "balance-not-declared": plan["supply"]![0]!["balance"] = "inventory/stocktake"; break;
            case "balance-no-integration": plan["supply"]![0]!.AsObject().Remove("integration"); break;
            case "unknown-state": plan["supply"]![1]!["headerStates"] = new JsonArray("draft", "nope"); break;
            case "qty-not-number": plan["supply"]![1]!["qty"] = "po-line.itemName"; break;
            case "supply-not-indexed": var qty = Field(p, "po-line", "openStockQty")["config"]!; (qty["isFilterable"], qty["isSortable"]) = (false, false); break;
            case "where-foreign-field": plan["subject"]!["where"] = JsonNode.Parse("""{ "all": [ { "field": "pr.no", "op": "isEmpty" } ] }"""); break;
            case "log-formula": Fields(p, "reorder-line").Add(JsonNode.Parse("""{ "code": "x", "type": "formula", "label": { "zh-TW": "x" }, "config": { "formula": "{qty} * 2", "resultType": "number" } }""")); break;
            case "log-workflow":
                p["workflows"]!.AsArray().Add(JsonNode.Parse("""{ "module": "reorder-run", "statusField": "status", "initial": "succeeded", "states": [ { "option": "succeeded" }, { "option": "failed" } ], "transitions": [] }"""));
                break;
            case "log-event-target":
                p["events"] = JsonNode.Parse("""[ { "code": "x", "name": { "zh-TW": "x" }, "active": true, "source": "pr", "trigger": { "on": "create" }, "when": null, "effects": [ { "code": "a", "kind": "create", "target": "reorder-run", "set": [] } ] } ]""");
                break;
            case "log-conversion-target": p["conversions"]![0]!["target"] = "reorder-run"; break;
            case "log-ondelete": Field(p, "reorder-line", "item")["config"]!["onDelete"] = "setNull"; break;
            case "unknown-key": plan["demand"] = new JsonArray(); break;
            case "recycle": plan["recycle"] = true; break;
            case "kind-net": plan["kind"] = "net"; break;
            case "supply-column-missing": log["columns"]!["supply"]!.AsObject().Remove("open-pr"); break;
            case "duplicate-code": p["plans"]!.AsArray().Add(plan.DeepClone()); break;
            default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
        Errors(p).Should().Contain(e => e.Contains(expected));
        Schema(p).Should().Be(schemaAccepts);
    }

    /// <summary>選填鍵寫 null 不等於省略（schema 本來就不收）：條件寫 null 若當成沒寫，會變成無條件成立。整份拒絕、指出位置。</summary>
    [Theory]
    [InlineData("subject.where")]
    [InlineData("outputs.0.when")]
    [InlineData("outputs.0.unit")]
    [InlineData("outputs.0.set")]
    [InlineData("outputs.0.lineSet.0")]
    [InlineData("otherwise.0.when")]
    [InlineData("otherwise")]
    [InlineData("lot")]
    [InlineData("supply.0.integration")]
    [InlineData("schedule")]
    [InlineData("runLog.columns.lot")]
    [InlineData("")]
    public void Null_is_not_omission(string path)
    {
        var p = Load();
        JsonNode at = p;
        string[] steps = path.Length == 0 ? ["plans"] : ["plans", "0", .. path.Split('.')];
        foreach (var step in steps[..^1]) at = (int.TryParse(step, out var i) ? at[i] : at[step])!;
        if (int.TryParse(steps[^1], out var last)) at[last] = null;
        else at[steps[^1]] = null;
        Schema(p).Should().BeFalse();
        Errors(p).Should().Contain(e => e.StartsWith("plans", StringComparison.Ordinal) && e.Contains("null"));
    }

    /// <summary>條件裡的 value 可以是 null（和條件解析器一致），不算上面那種。</summary>
    [Fact]
    public void Null_inside_condition_is_left_to_condition_rules()
    {
        var p = Load();
        Plan(p)["subject"]!["where"]!["all"]!.AsArray().Add(JsonNode.Parse("""{ "field": "item/item.reorderQty", "op": "isEmpty", "value": null }"""));
        Errors(p).Should().NotContain(e => e.Contains("不能是 null"));
    }

    /// <summary>D-97：執行紀錄依讀者遮住的欄位（供給、合計、單號）不能被套件的其他定義引用；拿掉那個引用就通過。</summary>
    [Theory]
    [InlineData("rollup-total")]
    [InlineData("rollup-condition")]
    [InlineData("fill")]
    [InlineData("formula-parent")]
    [InlineData("check-sum")]
    [InlineData("check-message")]
    [InlineData("task-when")]
    [InlineData("rule-condition")]
    [InlineData("event-lookup")]
    [InlineData("field-lookup")]
    [InlineData("integration-prefixed")]
    [InlineData("line-pick-fields")]
    [InlineData("child-formula-parent")]
    public void Masked_log_fields_cannot_be_referenced(string how)
    {
        var p = Load();
        void Add(string module, string type, string config) => Fields(p, module).Add(JsonNode.Parse(
            $$"""{ "code": "x", "type": "{{type}}", "label": { "zh-TW": "x", "en-US": "x", "th": "x", "vi": "x" }, "config": {{config}} }"""));
        JsonObject Check(string message) => JsonNode.Parse($$"""
            { "code": "t-check", "name": { "zh-TW": "x" }, "active": true, "module": "reorder-line", "groupBy": ["reorder-line.item"], "function": "sum", "field": "reorder-line.qty",
              "where": null, "assert": { "op": "gte", "limit": { "const": 0 } }, "message": { "zh-TW": "{{message}}" } }
            """)!.AsObject();
        switch (how)
        {
            case "rollup-total": Add("pr", "rollup", """{ "rollup": { "sourceField": "reorder-line.item", "function": "sum", "aggregateField": "reorder-line.total" } }"""); break;
            case "rollup-condition": Add("pr", "rollup", """{ "rollup": { "sourceField": "reorder-line.item", "function": "count", "condition": { "all": [ { "field": "prNo", "op": "contains", "value": "PR" } ] } } }"""); break;
            case "fill": Add("pr", "reference", """{ "refTarget": { "kind": "module", "key": "reorder-run" }, "fill": { "mode": "default", "map": [ { "from": "reorder-run.prNos", "to": "pr.note" } ] } }"""); break;
            case "formula-parent": Add("pr", "formula", """{ "formula": "{reorder-line.available} * 2", "resultType": "number" }"""); break;
            case "check-sum": var sum = Check("x"); sum["field"] = "reorder-line.openPo"; p["checks"]!.AsArray().Add(sum); break;
            case "check-message": p["checks"]!.AsArray().Add(Check("{f:total}")); break;
            case "task-when":
                p["taskRules"] = JsonNode.Parse("""[ { "code": "t-task", "name": { "zh-TW": "x" }, "active": true, "module": "reorder-run", "repeat": "once", "trigger": { "on": "onCreate" }, "when": { "all": [ { "field": "reorder-run.prNos", "op": "isNotEmpty" } ] }, "tasks": [ { "code": "a", "title": { "zh-TW": "x" }, "assignee": "reorder-run.note" } ] } ]""");
                break;
            case "rule-condition":
                Module(p, "reorder-line")["rules"] = JsonNode.Parse("""[ { "kind": "visibility", "targets": ["field:min"], "active": true, "options": [], "condition": { "field": "available", "op": "lt", "value": 1 } } ]""");
                break;
            case "event-lookup":
                p["events"] = JsonNode.Parse("""
                    [ { "code": "t-event", "name": { "zh-TW": "x" }, "active": true, "source": "po", "trigger": { "on": "create" }, "effects": [ { "code": "a", "kind": "create", "target": "pr",
                        "set": [ { "to": "pr.note", "lookup": { "module": "reorder-line", "match": [ { "field": "reorder-line.item", "from": { "side": "source", "field": "po.no" } } ], "value": "reorder-line.openPr" } } ] } ] } ]
                    """);
                break;
            case "field-lookup":
                Add("pr-line", "decimal", """{ "lookup": { "module": "reorder-line", "match": [ { "field": "reorder-line.item", "eq": "item" } ], "value": "reorder-line.available" } }""");
                break;
            case "line-pick-fields":
                Add("pr-line", "reference", """{ "refTarget": { "kind": "module", "key": "reorder-line" }, "relation": "lineTrace", "linePick": { "pickerFields": ["min", "available"] } }""");
                break;
            case "child-formula-parent":
                var child = Module(p, "pr-line").DeepClone();
                (child["code"], child["key"], child["titleField"], child["titleTemplate"]) = ("reorder-sub", "pur-reorder-sub", "name", null);
                child["blocks"]![0]!["fields"] = JsonNode.Parse("""
                    [ { "code": "line", "type": "reference", "label": { "zh-TW": "x" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "reorder-line" } } },
                      { "code": "name", "type": "text", "label": { "zh-TW": "x" }, "config": {} },
                      { "code": "x", "type": "formula", "label": { "zh-TW": "x" }, "config": { "formula": "{$parent.available} * 2", "resultType": "number" } } ]
                    """);
                p["modules"]!.AsArray().Add(child);
                break;
            case "integration-prefixed": Add("pr", "formula", """{ "formula": "{purchase/reorder-line.available} * 2", "resultType": "number" }"""); break;
        }
        Errors(p).Should().Contain(e => e.Contains("依讀者的權限隱藏"), how);
    }

    /// <summary>設計端守衛讀得到欄位設定的每一種引用：選取限制、上層過濾、手選明細的狀態、條件、比對、顯示欄位與預設值。</summary>
    [Fact]
    public void Guard_reads_every_reference_of_a_field()
    {
        var guard = new RefGuardConfig(11, [1]);
        var where = new ConversionLineWhere(null, 13, [1]);
        PlanMaskGuard.RefsOf(FieldType.Reference, new FieldConfig { RefGuard = [guard] }).Should().Contain(11);
        PlanMaskGuard.RefsOf(FieldType.Reference, new FieldConfig { ParentFilter = new ParentFilterConfig(21, 22) }).Should().Contain([21, 22]);
        PlanMaskGuard.RefsOf(FieldType.Reference, new FieldConfig { LinePick = new LinePickConfig(new RefGuardConfig(12, [1]), where, [14, 15], true, [new LinePickMatch(16, 99)], [new FillMapping(17, 98)]) })
            .Should().Contain([12, 13, 14, 15, 16, 17]).And.NotContain([98, 99], "寫入的目的與本單的欄位不算讀取");
    }

    /// <summary>純筆數、加總不受遮罩的欄位照常可用。</summary>
    [Fact]
    public void Unmasked_log_fields_can_be_rolled_up()
    {
        var p = Load();
        Fields(p, "pr").Add(JsonNode.Parse("""{ "code": "x", "type": "rollup", "label": { "zh-TW": "x" }, "config": { "rollup": { "sourceField": "reorder-line.item", "function": "sum", "aggregateField": "reorder-line.qty", "condition": { "all": [ { "field": "min", "op": "gt", "value": 0 } ] } } } }"""));
        Errors(p).Should().NotContain(e => e.Contains("依讀者的權限隱藏"));
    }

    /// <summary>U-35：只改名稱、結果文字、備註欄位或出廠時間，指紋不變；對象、來源、門檻、批量、產出、紀錄模組任一改變就不同。</summary>
    [Fact]
    public void Fingerprint_changes_with_scope_only()
    {
        string Of(Action<JsonObject>? change = null)
        {
            var p = Load();
            change?.Invoke(Plan(p));
            return PlanFingerprint.Of(AppJson.Parse(p.ToJsonString()).V2!.Plans!.Single());
        }
        var original = Of();
        Of(p => p["name"]!["zh-TW"] = "改名").Should().Be(original);
        Of(p => p["schedule"]!["time"] = "07:30").Should().Be(original);
        Of(p => p["runLog"]!["results"]!["selfMade"] = "incomplete").Should().Be(original);
        Of(p => { var when = p["outputs"]![0]!["when"]!.DeepClone(); p["outputs"]![0]!.AsObject().Remove("when"); p["outputs"]![0]!["when"] = when; }).Should().Be(original, "鍵的順序不算");
        Action<JsonObject>[] scope =
        [
            p => p["subject"]!["where"]!["all"]!.AsArray().RemoveAt(2),
            p => p["threshold"] = "item/item.reorderQty",
            p => p.Remove("lot"),
            p => p["supply"]![1]!["headerStates"]!.AsArray().RemoveAt(0),
            p => p["outputs"]![0]!["lineSet"]!.AsArray().RemoveAt(4),
            p => p["outputs"]![0]!.AsObject().Remove("unit"),
            p => p["runLog"]!["lines"] = "pr-line",
        ];
        scope.Select(Of).Should().NotContain(original).And.OnlyHaveUniqueItems();
    }
}
