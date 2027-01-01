using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Application.Dynamic.PlanService;
using FluentAssertions;
using Json.Schema;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>套件格式 43（s4p5，s4p 設計 §8.1、§10、§12.1）：淨需求計畫 net 與整合的 planOutputs。用內建的生產、採購套件當樣本，逐項改壞。</summary>
public class AppFormat43Tests : IDisposable
{
    private static readonly string Apps = FindApps();
    private static readonly JsonSchema Evaluator = JsonSchema.FromText(File.ReadAllText(Path.Combine(Apps, "app.schema.json")));
    private readonly string _dir = Directory.CreateTempSubdirectory("format43-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    /// <summary>schema 不隨程式輸出，讀原始碼目錄裡的那一份。</summary>
    private static string FindApps()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "apps", "app.schema.json"))) return Path.Combine(dir.FullName, "apps");
        throw new FileNotFoundException("找不到 apps/app.schema.json");
    }

    private static JsonNode Load(string app = "production") => JsonNode.Parse(File.ReadAllText(Path.Combine(Apps, $"{app}.app.json")))!;
    private static JsonObject Plan(JsonNode p) => p["plans"]!.AsArray().OfType<JsonObject>().Single(x => (string?)x["kind"] == "net");
    private static JsonObject ByCode(JsonNode? list, string code) => list!.AsArray().OfType<JsonObject>().Single(m => (string?)m["code"] == code);
    private static JsonObject Field(JsonNode p, string module, string code) => ByCode(p["modules"], module)["blocks"]!.AsArray().SelectMany(b => b!["fields"]!.AsArray()).OfType<JsonObject>().Single(f => (string?)f["code"] == code);

    private static readonly Lazy<Dictionary<string, AppPackageData>> Masters = new(() => Directory.GetFiles(Apps, "*.app.json")
        .Select(f => AppJson.Parse(File.ReadAllText(f)).V2).OfType<AppPackageData>().Where(x => x.Manifest.IsMaster).ToDictionary(x => x.Manifest.Id));

    private static List<string> Errors(JsonNode p)
    {
        var parsed = AppJson.Parse(p.ToJsonString());
        return parsed.Errors.Count > 0 ? parsed.Errors.ToList() : AppPackageValidator.Validate(parsed.V2!, Masters.Value).Errors.ToList();
    }

    private static bool Schema(JsonNode p) => Evaluator.Evaluate(p).IsValid;

    [Fact]
    public void Current_format_is_43() => AppPackageData.CurrentFormatVersion.Should().Be(43);

    [Theory]
    [InlineData("production")]
    [InlineData("purchase")]
    public void Builtin_packages_are_valid(string app)
    {
        var p = Load(app);
        ((int)p["formatVersion"]!).Should().Be(AppPackageValidator.NetPlanFormatVersion);
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
    }

    /// <summary>較舊的格式帶了新鍵就整份拒絕（fail closed），schema 與伺服器一致；拿掉新內容就通過。</summary>
    [Theory]
    [InlineData("production", "kind net")]
    [InlineData("purchase", "planOutputs")]
    public void Format_42_with_new_keys_is_rejected_whole(string app, string expected)
    {
        var p = Load(app);
        p["formatVersion"] = 42;
        Errors(p).Should().Contain(e => e.Contains(expected) && e.Contains("43"));
        Schema(p).Should().BeFalse();
        AppSchemaTests.StripFormat43(p);
        Errors(p).Should().BeEmpty();
        Schema(p).Should().BeTrue();
    }

    /// <summary>42 以下的補貨計畫逐一帶上每個新鍵都要拒絕，值是 null 也算。</summary>
    [Theory]
    [InlineData("demand", null)]
    [InlineData("explode", null)]
    [InlineData("recycle", null)]
    [InlineData("supply.1", "date")]
    [InlineData("supply.1", "origin")]
    [InlineData("outputs.0", "structureField")]
    [InlineData("outputs.0", "plan")]
    [InlineData("outputs.0.lineSet.0", "integration")]
    [InlineData("runLog.header", "counts")]
    [InlineData("runLog.header", "recycled")]
    [InlineData("runLog.columns", "level")]
    [InlineData("runLog.columns", "demand")]
    [InlineData("runLog.columns", "net")]
    [InlineData("runLog.columns", "date")]
    [InlineData("runLog.columns", "copy")]
    public void Every_new_key_needs_format_43(string path, string? key)
    {
        var p = Load("purchase");
        AppSchemaTests.StripFormat43(p);
        p["formatVersion"] = 42;
        JsonNode at = p["plans"]![0]!;
        foreach (var step in key is null ? [] : path.Split('.')) at = (int.TryParse(step, out var i) ? at[i] : at[step])!;
        at[key ?? path] = "x";
        Errors(p).Should().Contain(e => e.Contains(key ?? path) && e.Contains("43"));
        Schema(p).Should().BeFalse();
        at[key ?? path] = null;
        Errors(p).Should().Contain(e => e.Contains(key ?? path));
        Schema(p).Should().BeFalse();
    }

    // schema 為 true 的列：形狀看不出來、只有伺服器擋得到
    public static TheoryData<string, string, bool> Broken() => new()
    {
        { "threshold", "threshold", false },
        { "lot", "lot", false },
        { "below", "below", false },
        { "schedule-with-recycle", "recycle", false },           // T-P28：重跑要人確認，不能排程
        { "structure-unknown", "explode.structure", true },
        { "structure-other-subject", "explode.structure", true },
        { "level-without-explode", "runLog.columns.level", true },
        { "recycled-without-recycle", "runLog.header.recycled", true },
        { "partner-without-integration", "integration", true },
        { "partner-not-in-with", "demand[orders].module", true },
        { "partner-qty-elsewhere", "demand[orders].qty", true },
        { "date-on-supply", "date", false },
        { "date-not-date", "date", true },
        { "date-unknown", "date", true },
        { "origin-not-reference", "origin", true },
        { "origin-no-integration", "origin", true },
        { "origin-other-module", "origin 指向同一個模組", true },
        { "per-subject-with-lines", "outputs[workorder]", false },
        { "per-subject-no-qty", "$qty", true },
        { "structure-field-elsewhere", "structureField", true },
        { "demand-column-missing", "runLog.columns.demand", false },
        { "notes-missing", "upstreamIncomplete", true },
        { "rows", "runLog.rows", false },
        { "counts-unknown", "counts", true },
        { "copy-type", "copy", true },
        { "otherwise-no-fallback", "otherwise", true },
        { "demand-empty", "demand", false },
        { "otherwise-core-code", "otherwise[0].result", true },
    };

    [Theory]
    [MemberData(nameof(Broken))]
    public void Broken_net_plan_is_rejected_whole(string what, string expected, bool schemaAccepts)
    {
        var p = Load();
        var plan = Plan(p);
        var log = plan["runLog"]!.AsObject();
        var orders = plan["demand"]![0]!.AsObject();
        var materials = plan["demand"]![1]!.AsObject();
        switch (what)
        {
            case "threshold": plan["threshold"] = "item/item.stockUnit"; break;
            case "lot": plan["lot"] = "item/item.stockUnit"; break;
            case "below": log["header"]!["below"] = "mrp-run.checked"; break;
            case "schedule-with-recycle": plan["schedule"] = new JsonObject { ["time"] = "06:00" }; break;
            case "structure-unknown": plan["explode"]!["structure"] = "nope"; break;
            case "structure-other-subject": p["structures"]![0]!["output"] = "bom.unit"; break;
            case "level-without-explode": plan.Remove("explode"); plan["outputs"]![0]!.AsObject().Remove("structureField"); break;
            case "recycled-without-recycle": plan.Remove("recycle"); break;
            case "partner-without-integration": orders.Remove("integration"); break;
            case "partner-not-in-with": orders["integration"] = "withPurchase"; break;
            case "partner-qty-elsewhere": orders["qty"] = "wo-material.openQty"; break;
            case "date-on-supply": plan["supply"]![3]!["date"] = new JsonArray("workorder.dueDate"); break;
            case "date-not-date": materials["date"] = new JsonArray("$parent.no"); break;
            case "date-unknown": materials["date"] = new JsonArray("$parent.nope"); break;
            case "origin-not-reference": materials["origin"] = JsonNode.Parse("""[ { "field": "$parent.no" } ]"""); break;
            case "origin-no-integration": materials["origin"] = JsonNode.Parse("""[ { "field": "$parent.order" } ]"""); break;
            case "origin-other-module": materials["origin"] = JsonNode.Parse("""[ { "field": "wo-material.item" } ]"""); break;
            case "per-subject-with-lines": plan["outputs"]![0]!["lines"] = "wo-op"; break;
            case "per-subject-no-qty": plan["outputs"]![0]!["set"]!.AsArray().RemoveAt(1); break;
            case "structure-field-elsewhere": plan["outputs"]![0]!["structureField"] = "workorder.item"; break;
            case "demand-column-missing": log["columns"]!.AsObject().Remove("demand"); break;
            case "notes-missing": log["results"]!.AsObject().Remove("upstreamIncomplete"); break;
            case "rows": log["rows"] = "belowMin"; break;
            case "counts-unknown": log["header"]!["counts"]!["nope"] = "mrp-run.checked"; break;
            case "copy-type": log["columns"]!["copy"]![0]!["to"] = "mrp-line.qty"; break;
            case "otherwise-no-fallback": plan["otherwise"]!.AsArray().RemoveAt(2); break;
            case "demand-empty": plan["demand"] = new JsonArray(); break;
            case "otherwise-core-code": plan["otherwise"]![0]!["result"] = "noDate"; break;
            default: throw new ArgumentOutOfRangeException(nameof(what), what, null);
        }
        Errors(p).Should().Contain(e => e.Contains(expected));
        Schema(p).Should().Be(schemaAccepts);
    }

    /// <summary>補貨計畫不能帶淨需求計畫的鍵（在 43 也一樣），不默默忽略。</summary>
    [Theory]
    [InlineData("recycle")]
    [InlineData("demand")]
    [InlineData("explode")]
    public void Reorder_plan_rejects_net_keys(string key)
    {
        var p = Load("purchase");
        p["plans"]![0]![key] = key switch { "recycle" => true, "demand" => Plan(Load())["demand"]!.DeepClone(), _ => new JsonObject { ["structure"] = "bom" } };
        Errors(p).Should().Contain(e => e.Contains($"plans[pur-reorder].{key}"));
        Schema(p).Should().BeFalse();
    }

    [Theory]
    [InlineData("plan-not-partner", "planOutputs[requisition].plan")]
    [InlineData("plan-other-partner", "planOutputs[requisition].plan")]
    [InlineData("target-foreign", "planOutputs[requisition]")]
    [InlineData("no-subject", "$subject")]
    [InlineData("no-qty", "$qty")]
    [InlineData("structure-field", "structureField")]
    [InlineData("duplicate", "planOutputs[requisition].code")]
    [InlineData("when-foreign", "when")]
    public void Broken_partner_output_is_rejected_whole(string what, string expected)
    {
        var p = Load("purchase");
        var g = ByCode(p["integrations"], "fromProduction");
        var o = g["planOutputs"]![0]!.AsObject();
        switch (what)
        {
            case "plan-not-partner": o["plan"] = "prod-mrp"; break;
            case "plan-other-partner": o["plan"] = "sales/prod-mrp"; break;
            case "target-foreign": o["target"] = "production/workorder"; break;
            case "no-subject": o["lineSet"]!.AsArray().RemoveAt(0); break;
            case "no-qty": o["lineSet"]!.AsArray().RemoveAt(2); break;
            case "structure-field": o["structureField"] = "pr.no"; break;
            case "duplicate": g["planOutputs"]!.AsArray().Add(o.DeepClone()); break;
            case "when-foreign": o["when"] = JsonNode.Parse("""{ "all": [ { "field": "pr.no", "op": "isEmpty" } ] }"""); break;
        }
        Errors(p).Should().Contain(e => e.Contains("integrations[fromProduction]") && e.Contains(expected));
    }

    /// <summary>選填鍵寫 null 不等於省略：整份拒絕並指出位置。</summary>
    [Theory]
    [InlineData("production", "plans.0.explode.when")]
    [InlineData("production", "plans.0.demand.0.date")]
    [InlineData("production", "plans.0.demand.1.origin.0.integration")]
    [InlineData("production", "plans.0.recycle")]
    [InlineData("production", "plans.0.runLog.columns.level")]
    [InlineData("purchase", "integrations.1.planOutputs")]
    [InlineData("purchase", "integrations.1.planOutputs.0.when")]
    public void Null_is_not_omission(string app, string path)
    {
        var p = Load(app);
        JsonNode at = p;
        var steps = path.Split('.');
        foreach (var step in steps[..^1]) at = (int.TryParse(step, out var i) ? at[i] : at[step])!;
        at[steps[^1]] = null;
        Schema(p).Should().BeFalse();
        Errors(p).Should().Contain(e => e.Contains("null"));
    }

    /// <summary>D-97 同樣適用總需求：依讀者遮住的欄位不能被套件的其他定義引用。</summary>
    [Theory]
    [InlineData("demand")]
    [InlineData("onHand")]
    [InlineData("total")]
    public void Masked_columns_cannot_be_referenced(string column)
    {
        var p = Load();
        ByCode(p["modules"], "workorder")["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse(
            $$"""{ "code": "x", "type": "rollup", "label": { "zh-TW": "x", "en-US": "x", "th": "x", "vi": "x" }, "config": { "rollup": { "sourceField": "mrp-line.item", "function": "sum", "aggregateField": "mrp-line.{{column}}" } } }"""));
        Errors(p).Should().Contain(e => e.Contains("依讀者的權限隱藏"));
    }

    /// <summary>指紋：需求、展開、回收任一改變就不同；補貨計畫沒有這些鍵，指紋不受新格式影響。</summary>
    [Fact]
    public void Fingerprint_covers_net_scope()
    {
        string Of(Action<JsonObject>? change = null)
        {
            var p = Load();
            change?.Invoke(Plan(p));
            return PlanFingerprint.Of(AppJson.Parse(p.ToJsonString()).V2!.Plans!.Single());
        }
        var original = Of();
        Of(p => p["name"]!["zh-TW"] = "改名").Should().Be(original);
        Action<JsonObject>[] scope =
        [
            p => p["demand"]![0]!["headerStates"]!.AsArray().RemoveAt(1),
            p => p["demand"]![1]!["date"]!.AsArray().RemoveAt(0),
            p => p["explode"]!.AsObject().Remove("when"),
            p => p.Remove("recycle"),
            p => p["outputs"]![0]!["set"]!.AsArray().RemoveAt(4),
        ];
        scope.Select(Of).Should().NotContain(original).And.OnlyHaveUniqueItems();
    }

    /// <summary>計畫和夥伴互相引用的東西，啟動時就要對得起來（單一套件的驗證看不到對方）。</summary>
    [Theory]
    [InlineData("sales", "\"openStockQty\"", "\"openStockQtyX\"", "production 的計畫 prod-mrp 引用了夥伴沒有的欄位：sales/order-line.openStockQty")]
    [InlineData("production", "\"submitted\"", "\"sent\"", "production 的計畫 prod-mrp 引用了 purchase/pr-line 沒有的狀態：sent")]
    [InlineData("production", "purchase/requisition", "purchase/requisitions", "項數欄位引用了夥伴沒有的產出：purchase/requisitions")]
    [InlineData("purchase", "production/prod-mrp", "production/prod-plan", "沒有的淨需求計畫：production/prod-plan")]
    public void Catalog_checks_partner_symbols(string app, string from, string to, string expected)
    {
        foreach (var file in Directory.GetFiles(Apps, "*.app.json")) File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        AppCatalog.Load(_dir);
        var path = Path.Combine(_dir, $"{app}.app.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace(from, to));
        var act = () => AppCatalog.Load(_dir);
        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(expected);
    }
}
