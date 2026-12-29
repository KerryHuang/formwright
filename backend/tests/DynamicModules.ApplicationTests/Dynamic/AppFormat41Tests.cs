using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PlanService;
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
        { "result-locale-missing", "缺少語系", true },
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
            case "result-locale-missing": Field(p, "reorder-line", "result")["options"]![0]!["label"]!.AsObject().Remove("vi"); break;
            case "rows": log["rows"] = "all"; break;
            case "balance-not-declared": plan["supply"]![0]!["balance"] = "inventory/stocktake"; break;
            case "balance-no-integration": plan["supply"]![0]!.AsObject().Remove("integration"); break;
            case "unknown-state": plan["supply"]![1]!["headerStates"] = new JsonArray("draft", "nope"); break;
            case "qty-not-number": plan["supply"]![1]!["qty"] = "po-line.itemName"; break;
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
