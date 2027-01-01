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
    [InlineData("guide", null)]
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
        { "date-self", "date", true },                           // $parent.$id 是單據本身，不是日期
        { "structure-no-module", "explode.structure", false },
        { "structure-null-output", "explode.structure", false },
        { "structure-null-item", "structures", false },
        { "per-subject-with-lines", "outputs[workorder]", false },
        { "per-subject-no-qty", "$qty", true },
        { "per-subject-subject-optional", "$subject", true },     // 必要的帶值標了整合：夥伴沒開就少帶，執行時才發現
        { "per-subject-qty-optional", "$qty", true },
        { "per-subject-unit-optional", "$unit", true },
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
            case "date-self": materials["date"] = new JsonArray("$parent.$id"); break;
            case "structure-no-module": p["structures"]![0]!.AsObject().Remove("module"); break;
            case "structure-null-output": p["structures"]![0]!["output"] = null; break;
            case "structure-null-item": p["structures"]!.AsArray().Insert(0, null); break;
            case "origin-not-reference": materials["origin"] = JsonNode.Parse("""[ { "field": "$parent.no" } ]"""); break;
            case "origin-no-integration": materials["origin"] = JsonNode.Parse("""[ { "field": "$parent.order" } ]"""); break;
            case "origin-other-module": materials["origin"] = JsonNode.Parse("""[ { "field": "wo-material.item" } ]"""); break;
            case "per-subject-with-lines": plan["outputs"]![0]!["lines"] = "wo-op"; break;
            case "per-subject-no-qty": plan["outputs"]![0]!["set"]!.AsArray().RemoveAt(1); break;
            case "per-subject-subject-optional": plan["outputs"]![0]!["set"]![0]!["integration"] = "fromSales"; break;
            case "per-subject-qty-optional": plan["outputs"]![0]!["set"]![1]!["integration"] = "fromSales"; break;
            case "per-subject-unit-optional": plan["outputs"]![0]!["set"]![2]!["integration"] = "fromSales"; break;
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
    [InlineData("subject-optional", "$subject")]
    [InlineData("qty-optional", "$qty")]
    [InlineData("unit-optional", "$unit")]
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
            case "subject-optional": o["lineSet"]![0]!["integration"] = "fromInventory"; break;
            case "unit-optional": o["lineSet"]![1]!["integration"] = "fromInventory"; break;
            case "qty-optional": o["lineSet"]![2]!["integration"] = "fromInventory"; break;
            case "structure-field": o["structureField"] = "pr.no"; break;
            case "duplicate": g["planOutputs"]!.AsArray().Add(o.DeepClone()); break;
            case "when-foreign": o["when"] = JsonNode.Parse("""{ "all": [ { "field": "pr.no", "op": "isEmpty" } ] }"""); break;
        }
        Errors(p).Should().Contain(e => e.Contains("integrations[fromProduction]") && e.Contains(expected));
    }

    /// <summary>
    /// 匯出就是把宣告寫回 JSON：省略的鍵照樣省略，寫出來的檔案過得了自己的 schema 與匯入驗證，再寫一次內容不變。
    /// 每個對象一張的產出沒有 lineSet，寫成空陣列會被 schema 與伺服器退回。
    /// </summary>
    [Theory]
    [InlineData("production")]
    [InlineData("purchase")]
    public void Exported_package_imports_again(string app)
    {
        string Export(JsonNode p) => System.Text.Json.JsonSerializer.Serialize(AppJson.Parse(p.ToJsonString()).V2, DynamicModules.Application.Dynamic.TemplateService.TemplateJson.Options);
        var exported = JsonNode.Parse(Export(Load(app)))!;
        foreach (var o in exported["plans"]!.AsArray().SelectMany(x => x!["outputs"]!.AsArray()).Concat(exported["integrations"]!.AsArray().SelectMany(g => g!["planOutputs"]?.AsArray() ?? [])))
            (o!["lineSet"] is null).Should().Be((string?)o["per"] == PlanOutputs.PerSubject, (string?)o["code"]);
        Errors(exported).Should().BeEmpty();
        // 匯出會多寫 manifest 的兩個計算值，schema 不認得（格式 43 以前就這樣，和計畫無關）；其餘都要過
        var judged = exported.DeepClone();
        foreach (var computed in new[] { "isMaster", "isTemplate" }) judged["manifest"]!.AsObject().Remove(computed);
        Schema(judged).Should().BeTrue();
        Export(exported).Should().Be(exported.ToJsonString(DynamicModules.Application.Dynamic.TemplateService.TemplateJson.Options));
        // 存進應用程式的那一份（匯出時讀它）也一樣
        var stored = PlanDeclarations.ToJson(AppJson.Parse(Load(app).ToJsonString()).V2!.Plans)!;
        PlanDeclarations.ToJson(PlanDeclarations.Parse(stored)).Should().Be(stored);
        stored.Should().NotContain("\"lineSet\":[]").And.NotContain("\"lineSet\":null");
    }

    /// <summary>每個對象一張的產出自己寫了 lineSet（空的也算）：伺服器與 schema 都退回。</summary>
    [Fact]
    public void Per_subject_with_empty_line_set_is_rejected_by_both()
    {
        var p = Load();
        Plan(p)["outputs"]![0]!["lineSet"] = new JsonArray();
        Schema(p).Should().BeFalse();
        Errors(p).Should().Contain(e => e.Contains("lineSet"));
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
    [InlineData("net")]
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

    /// <summary>夥伴替計畫加的產出也在同意的範圍（D-118）：改了就不同；夥伴改名、關閉、別的整合不影響；沒有夥伴產出的計畫和原本的指紋相同。</summary>
    [Fact]
    public void Fingerprint_covers_partner_outputs()
    {
        static Domain.Entities.Dynamic.App Of(long id, string key, JsonNode package) => new()
        {
            Id = id, Key = key, NameI18n = new Domain.ValueObjects.I18nText(),
            IntegrationsJson = DynamicModules.Application.Dynamic.AppService.Integrations.IntegrationDeclarations.ToJson(AppJson.Parse(package.ToJsonString()).V2!.Integrations),
        };
        var decl = AppJson.Parse(Load().ToJsonString()).V2!.Plans!.Single();
        var production = Of(1, "production", Load());
        string Print(Action<JsonObject>? change = null, Action<Domain.Entities.Dynamic.App>? state = null)
        {
            var p = Load("purchase");
            change?.Invoke(ByCode(p["integrations"], "fromProduction"));
            var purchase = Of(2, "purchase", p);
            state?.Invoke(purchase);
            return PlanFingerprint.Of(production, decl, [production, purchase]);
        }
        static JsonObject Output(JsonObject g) => g["planOutputs"]![0]!.AsObject();
        var original = Print();
        PlanFingerprint.Of(production, decl, [production]).Should().Be(PlanFingerprint.Of(decl)).And.NotBe(original);
        Print(g => g["name"]!["zh-TW"] = "改名").Should().Be(original);
        Print(state: a => a.Status = Domain.Entities.Dynamic.AppStatus.Closed).Should().Be(original, "暫時關閉不算改變");
        new[]
        {
            Print(g => Output(g).Remove("overflow")), Print(g => Output(g).Remove("when")), Print(g => Output(g)["lineSet"]!.AsArray().RemoveAt(3)),
            Print(g => g.Remove("planOutputs")), Print(g => { var o = Output(g).DeepClone(); o["code"] = "more"; g["planOutputs"]!.AsArray().Add(o); }),
        }.Should().NotContain(original).And.OnlyHaveUniqueItems();
        // 產出依宣告順序挑第一個成立的：同樣兩個產出對調順序，開出來的單據就不同；整合之間也一樣
        string Two(bool swapped) => Print(g => { var o = Output(g).DeepClone(); o["code"] = "more"; g["planOutputs"]!.AsArray().Insert(swapped ? 0 : 1, o); });
        Two(true).Should().NotBe(Two(false));
        string Groups(bool swapped) => Print(g =>
        {
            var more = g.DeepClone().AsObject();
            (more["code"], more["planOutputs"]![0]!["code"]) = ("more", "more");
            var all = g.Parent!.AsArray();
            all.Insert(swapped ? 0 : all.Count, more);
        });
        Groups(true).Should().NotBe(Groups(false));
    }

    /// <summary>說明網址由套件提供、畫面直接做成連結：只收 https，其他協定（javascript: 等）與相對路徑一律退回。</summary>
    [Theory]
    [InlineData("https://example.com/manual#mrp", true)]
    [InlineData("https://example.com", true)]
    [InlineData("https://example.com:8443/a?b=c", true)]
    [InlineData("http://example.com", false)]
    [InlineData("https://", false)]
    [InlineData("https:///manual", false)]
    [InlineData("https://?a=b", false)]
    [InlineData("https://#mrp", false)]
    [InlineData("https://exa mple.com", false)]
    [InlineData("https://example.com/a b", false)]
    [InlineData("javascript:alert(1)", false)]
    [InlineData("/manual", false)]
    [InlineData("", false)]
    public void Guide_must_be_https(string url, bool ok)
    {
        foreach (var app in new[] { "production", "purchase" })
        {
            var p = Load(app);
            p["plans"]![0]!["guide"] = url;
            Schema(p).Should().Be(ok);
            (Errors(p).Count == 0).Should().Be(ok);
        }
        // 42 以下的補貨計畫帶了一律拒絕
        var old = Load("purchase");
        AppSchemaTests.StripFormat43(old);
        (old["formatVersion"], old["plans"]![0]!["guide"]) = (42, url);
        Schema(old).Should().BeFalse();
        Errors(old).Should().Contain(e => e.Contains("guide") && e.Contains("43"));
    }

    /// <summary>計畫和夥伴互相引用的東西，啟動時就要對得起來（單一套件的驗證看不到對方）。</summary>
    [Theory]
    [InlineData("sales", "\"openStockQty\"", "\"openStockQtyX\"", "production 的計畫 prod-mrp 引用了夥伴沒有的欄位：sales/order-line.openStockQty")]
    [InlineData("production", "\"submitted\"", "\"sent\"", "production 的計畫 prod-mrp 引用了 purchase/pr-line 沒有的狀態：sent")]
    [InlineData("production", "purchase/requisition", "purchase/requisitions", "項數欄位引用了夥伴沒有的產出：purchase/requisitions")]
    [InlineData("purchase", "production/prod-mrp", "production/prod-plan", "沒有的淨需求計畫：production/prod-plan")]
    // 欄位在、但不是那個用途的欄位：對象、數量、日期、來源、狀態的型別與目標，夥伴的和自己的受同樣檢查
    [InlineData("production", "\"subject\": \"sales/order-line.item\"", "\"subject\": \"sales/order-line.unit\"", "sales/order-line.unit 不是指向 item/item 的參照")]
    [InlineData("production", "\"subject\": \"purchase/po-line.item\"", "\"subject\": \"purchase/po-line.itemName\"", "purchase/po-line.itemName 不是指向 item/item 的參照")]
    [InlineData("production", "\"qty\": \"sales/order-line.openStockQty\"", "\"qty\": \"sales/order-line.itemName\"", "sales/order-line.itemName 不是數字")]
    [InlineData("production", "\"sales/order-line.dueDate\"", "\"sales/order-line.itemName\"", "sales/order-line.itemName 不是日期")]
    [InlineData("production", "\"sales/order-line.dueDate\"", "\"$parent.$id\"", "plans[prod-mrp].demand[orders].date: $parent.$id")]
    [InlineData("production", "\"field\": \"$parent.$id\"", "\"field\": \"sales/order-line.item\"", "sales/order-line.item 不是指向 sales/order 的參照")]
    public void Catalog_checks_partner_symbols(string app, string from, string to, string expected)
    {
        foreach (var file in Directory.GetFiles(Apps, "*.app.json")) File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        AppCatalog.Load(_dir);
        var path = Path.Combine(_dir, $"{app}.app.json");
        File.WriteAllText(path, File.ReadAllText(path).Replace(from, to));
        var act = () => AppCatalog.Load(_dir);
        act.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(expected);
    }

    /// <summary>來源的數量靠索引加總：沒有索引的欄位，匯入（自己的模組）與內建目錄（夥伴的模組）都在裝進去之前就擋。</summary>
    [Fact]
    public void Source_quantity_must_be_indexed()
    {
        static void Unindex(JsonNode p, string module, string field)
        {
            var config = Field(p, module, field)["config"]!.AsObject();
            (config["isFilterable"], config["isSortable"]) = (false, false);
        }
        foreach (var (module, field) in new[] { ("wo-material", "openQty"), ("workorder", "openOutputQty") })
        {
            var p = Load();
            Unindex(p, module, field);
            Errors(p).Should().ContainSingle(e => e.Contains($"{module}.{field}") && e.Contains("篩選或排序"));
        }
        foreach (var file in Directory.GetFiles(Apps, "*.app.json")) File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        foreach (var (app, module) in new[] { ("sales", "order-line"), ("purchase", "po-line") })
        {
            var path = Path.Combine(_dir, $"{app}.app.json");
            var original = File.ReadAllText(path);
            var p = JsonNode.Parse(original)!;
            Unindex(p, module, "openStockQty");
            File.WriteAllText(path, p.ToJsonString());
            FluentActions.Invoking(() => AppCatalog.Load(_dir)).Should().Throw<InvalidOperationException>().Which.Message.Should().Contain($"{module}.openStockQty").And.Contain("篩選或排序");
            File.WriteAllText(path, original);
        }
        AppCatalog.Load(_dir);
    }

    /// <summary>
    /// 來源記錄不一定是列的表頭：普通參照看它實際指向哪裡，全部和帶值目標同一個模組就合法，匯入與內建目錄都收；
    /// 有一個來源指到別處就拒絕，不管是自己的還是夥伴的列。
    /// </summary>
    [Theory]
    [InlineData("sales/order-line.item", "wo-material.item", true)]
    [InlineData("$parent.$id", "wo-material.item", false)]
    [InlineData("sales/order-line.unit", "wo-material.item", false)]
    [InlineData("sales/order-line.item", "wo-material.unit", false)]
    public void Origin_compares_actual_targets(string orders, string materials, bool ok)
    {
        foreach (var file in Directory.GetFiles(Apps, "*.app.json")) File.Copy(file, Path.Combine(_dir, Path.GetFileName(file)));
        var p = Load();
        var source = Field(p, "workorder", "item").DeepClone();
        source["code"] = "sourceItem";
        ByCode(p["modules"], "workorder")["blocks"]![0]!["fields"]!.AsArray().Add(source);
        JsonArray Origin(string field) => new(new JsonObject { ["field"] = field });
        (Plan(p)["demand"]![0]!["origin"], Plan(p)["demand"]![1]!["origin"]) = (Origin(orders), Origin(materials));
        var to = Plan(p)["outputs"]![0]!["set"]!.AsArray().OfType<JsonObject>().Single(x => (string?)x["from"] == "$origin");
        to["to"] = "workorder.sourceItem";
        to.Remove("integration");
        // 匯入時看不到夥伴的欄位，只擋得了自己的那一列
        (Errors(p).Count == 0).Should().Be(ok || materials == "wo-material.item", string.Join("；", Errors(p)));
        File.WriteAllText(Path.Combine(_dir, "production.app.json"), p.ToJsonString());
        var load = FluentActions.Invoking(() => AppCatalog.Load(_dir));
        if (ok) load.Should().NotThrow();
        else load.Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(materials == "wo-material.item" ? "item/item" : "outputs[workorder].set.to");
    }
}
