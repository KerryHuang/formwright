using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 和採購、庫存無關的測試套件（實驗室耗材）：自己的品項、收發帳、申請單與一個計畫，證明計畫核心不靠任何內建應用程式（T-P40、鐵則 3）。
/// 沒有批量、沒有單位換算、沒有夥伴，也沒有單據來源，只看自己的收發帳餘額。
/// </summary>
internal static class RefillPackage
{
    public const string Id = "test-refill", PlanKey = "test-refill.top-up";
    public const string Thing = "trf-thing", Move = "trf-move", Ask = "trf-ask", AskLine = "trf-ask-line", Run = "trf-run", RunLine = "trf-run-line";
    public const string Batch = "trf-batch", Recipe = "trf-recipe", RecipeLine = "trf-recipe-line", Need = "trf-need";
    public const string Coming = "trf-coming", Unit = "trf-unit", Pack = "trf-pack";
    public static readonly string[] Headers = [Thing, Move, Ask, Run];

    private static string L(string zh) => $$"""{ "zh-TW": "{{zh}}", "en-US": "{{zh}}", "th": "{{zh}}", "vi": "{{zh}}" }""";
    private static string Field(string code, string type, string label, string config = "{}", string? options = null) =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": {{L(label)}}, {{(options is null ? "" : $"\"options\": [{options}], ")}}"config": {{config}} }""";
    private static string Option(string code, string label) => $$"""{ "code": "{{code}}", "label": {{L(label)}}, "color": null }""";
    private static string Module(string code, string key, string name, string title, params string[] fields) =>
        $$"""{ "code": "{{code}}", "key": "{{key}}", "name": {{L(name)}}, "kind": "standalone", "titleField": "{{title}}", "blocks": [ { "code": "main", "label": {{L("基本")}}, "fields": [ {{string.Join(",\n", fields)}} ] } ] }""";
    private const string Ro = "{ \"readOnly\": true }", Dec = "{ \"readOnly\": true, \"scale\": 3 }";
    private static string To(string module, string more = "") => $$"""{ "refTarget": { "kind": "module", "key": "{{module}}" }{{more}} }""";

    public static string Json(string version = "1.0.0") => $$"""
    {
      "format": "formwright-app", "formatVersion": 41,
      "manifest": { "id": "{{Id}}", "version": "{{version}}", "name": {{L("耗材（測試）")}} },
      "groups": [],
      "modules": [
        {{Module("thing", Thing, "耗材", "name", Field("name", "text", "名稱", "{ \"required\": true }"), Field("min", "decimal", "下限", "{ \"scale\": 3 }"))}},
        {{Module("move", Move, "收發帳", "note", Field("thing", "reference", "耗材", To("thing", ", \"required\": true, \"isFilterable\": true")),
            Field("qty", "decimal", "數量", "{ \"scale\": 3, \"required\": true, \"isFilterable\": true }"), Field("note", "text", "說明"), Field("reverses", "reference", "沖銷", To("move", ", \"readOnly\": true")))}},
        {{Module("ask", Ask, "申請單", "no", Field("no", "autonumber", "單號", "{ \"format\": \"ASK-{0000}\" }"), Field("due", "date", "希望日"))}},
        {{Module("ask-line", AskLine, "申請明細", "note", Field("ask", "reference", "申請單", To("ask", ", \"relation\": \"detail\"")), Field("thing", "reference", "耗材", To("thing")),
            Field("qty", "decimal", "數量", "{ \"scale\": 3 }"), Field("note", "text", "說明"))}},
        {{Module("run", Run, "補充檢查", "no", Field("no", "autonumber", "檢查單號", "{ \"format\": \"T-{0000}\" }"), Field("date", "date", "執行日", Ro),
            Field("status", "enum", "狀態", Ro, Option("ok", "成功") + "," + Option("bad", "失敗")), Field("by", "enum", "觸發", Ro, Option("hand", "手動") + "," + Option("clock", "排程")),
            Field("checked", "integer", "檢查數", Ro), Field("below", "integer", "不足數", Ro), Field("suggested", "integer", "建議數", Ro), Field("count", "integer", "張數", Ro),
            Field("nos", "textarea", "單號清單", Ro), Field("reason", "textarea", "原因", Ro), Field("started", "datetime", "開始", Ro), Field("finished", "datetime", "結束", Ro), Field("note", "text", "備註"))}},
        {{Module("run-line", RunLine, "檢查結果", "seq", Field("run", "reference", "補充檢查", To("run", ", \"relation\": \"detail\"")), Field("seq", "autonumber", "項次", "{ \"format\": \"{0}\", \"scope\": \"parent\" }"),
            Field("thing", "reference", "耗材", To("thing", ", \"readOnly\": true")), Field("min", "decimal", "下限", Dec), Field("stock", "decimal", "現量", Dec), Field("total", "decimal", "合計", Dec), Field("qty", "decimal", "建議量", Dec),
            Field("result", "enum", "結果", Ro, string.Join(",", Option("yes", "已建議"), Option("no", "足夠"), Option("unknown", "算不出"), Option("unit", "單位不可用"))),
            Field("notes", "multienum", "附註", Ro, Option("u1", "單位停用") + "," + Option("u2", "小數位")), Field("ask", "text", "申請單號", Ro))}}
      ],
      "ledgers": [ { "module": "move", "reversalField": "move.reverses", "negate": ["move.qty"], "swap": [], "balance": { "qty": "move.qty", "dims": ["move.thing"] } } ],
      "plans": [ {
        "code": "top-up", "name": {{L("耗材補充")}}, "kind": "reorder", "subject": { "module": "thing" }, "threshold": "thing.min",
        "supply": [ { "code": "stock", "balance": "move", "measure": "available" } ],
        "outputs": [ { "code": "ask", "target": "ask", "lines": "ask-line", "per": "run", "set": [ { "to": "ask.due", "from": "$date" } ],
          "lineSet": [ { "to": "ask-line.thing", "from": "$subject" }, { "to": "ask-line.qty", "from": "$qty" } ] } ],
        "runLog": { "module": "run", "lines": "run-line", "note": "run.note", "rows": "belowMin",
          "header": { "status": { "field": "run.status", "succeeded": "ok", "failed": "bad" }, "reason": "run.reason", "trigger": { "field": "run.by", "manual": "hand", "scheduled": "clock" },
            "date": "run.date", "startedAt": "run.started", "finishedAt": "run.finished", "checked": "run.checked", "below": "run.below", "suggested": "run.suggested", "outputCount": "run.count", "outputs": "run.nos" },
          "columns": { "subject": "run-line.thing", "threshold": "run-line.min", "supply": { "stock": "run-line.stock" }, "total": "run-line.total", "qty": "run-line.qty", "result": "run-line.result", "notes": "run-line.notes", "output": "run-line.ask" },
          "results": { "suggested": "yes", "notNeeded": "no", "incomplete": "unknown", "noUnit": "unit", "unitInactive": "u1", "unitScale": "u2" } },
        "schedule": { "time": "06:00" } } ]
    }
    """;

    private static JsonArray FieldsOf(JsonNode p, string module) =>
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]![0]!["fields"]!.AsArray();

    /// <summary>多一個單據來源：在途單（一般下拉欄位當狀態，沒有狀態流程、沒有明細），「未到」計入。</summary>
    public static void WithDocuments(JsonNode p)
    {
        p["modules"]!.AsArray().Add(JsonNode.Parse(Module("coming", Coming, "在途單", "note", Field("thing", "reference", "耗材", To("thing", ", \"required\": true, \"isFilterable\": true")),
            Field("qty", "decimal", "數量", "{ \"scale\": 3, \"required\": true, \"isFilterable\": true }"),
            Field("state", "enum", "到貨狀態", "{ \"required\": true }", Option("open", "未到") + "," + Option("done", "已到") + "," + Option("void", "作廢")), Field("note", "text", "說明"))));
        FieldsOf(p, "run-line").Add(JsonNode.Parse(Field("coming", "decimal", "在途量", Dec)));
        var plan = p["plans"]![0]!;
        plan["supply"]!.AsArray().Add(JsonNode.Parse("""{ "code": "coming", "module": "coming", "subject": "coming.thing", "qty": "coming.qty", "headerStates": ["open"] }"""));
        plan["runLog"]!["columns"]!["supply"]!["coming"] = "run-line.coming";
    }

    /// <summary>兩種產出各用自己的換算欄位（同一份換算表）：甲類看「甲換算」、乙類看「乙換算」。</summary>
    public static void WithTwoRatios(JsonNode p)
    {
        var modules = p["modules"]!.AsArray();
        modules.Add(JsonNode.Parse(Module("unit", Unit, "單位", "name", Field("name", "text", "名稱", "{ \"required\": true }"), Field("dec", "integer", "小數位"), Field("active", "boolean", "啟用"))));
        modules.Add(JsonNode.Parse(Module("pack", Pack, "換算", "note", Field("thing", "reference", "耗材", To("thing")), Field("unit", "reference", "單位", To("unit")),
            Field("ratioA", "decimal", "甲換算", "{ \"scale\": 3 }"), Field("ratioB", "decimal", "乙換算", "{ \"scale\": 3 }"), Field("active", "boolean", "啟用"), Field("note", "text", "說明"))));
        foreach (var f in new[] { Field("kind", "enum", "類別", "{}", Option("a", "甲") + "," + Option("b", "乙")), Field("base", "reference", "基準單位", To("unit")), Field("buy", "reference", "申請單位", To("unit")) })
            FieldsOf(p, "thing").Add(JsonNode.Parse(f));
        FieldsOf(p, "ask-line").Add(JsonNode.Parse(Field("unit", "reference", "單位", To("unit"))));
        FieldsOf(p, "run-line").Add(JsonNode.Parse(Field("unit", "reference", "單位", To("unit", ", \"readOnly\": true"))));
        FieldsOf(p, "run-line").Add(JsonNode.Parse(Field("unitQty", "decimal", "申請數量", Dec)));
        FieldsOf(p, "run-line").Single(f => (string?)f!["code"] == "result")!["options"]!.AsArray().Add(JsonNode.Parse(Option("other", "不處理")));
        var plan = p["plans"]![0]!;
        var log = plan["runLog"]!;
        (log["columns"]!["unit"], log["columns"]!["unitQty"], log["results"]!["other"]) = ("run-line.unit", "run-line.unitQty", "other");
        plan["otherwise"] = JsonNode.Parse("""[ { "result": "other" } ]""");
        var first = plan["outputs"]![0]!;
        first["lineSet"]!.AsArray().Add(JsonNode.Parse("""{ "to": "ask-line.unit", "from": "$unit" }"""));
        var second = first.DeepClone();
        foreach (var (output, code, kind, ratio) in new[] { (first, "ask", "a", "ratioA"), (second, "ask-b", "b", "ratioB") })
        {
            output["code"] = code;
            output["when"] = JsonNode.Parse($$"""{ "field": "thing.kind", "op": "eq", "value": "opt_{{kind}}" }""");
            output["unit"] = JsonNode.Parse($$"""
                { "field": "thing.buy", "fallback": "thing.base", "decimals": "unit.dec", "active": "unit.active",
                  "ratio": { "module": "pack", "match": [ { "field": "pack.thing", "eq": "$subject" }, { "field": "pack.unit", "eq": "$unit" } ], "value": "pack.{{ratio}}", "active": "pack.active" } }
                """);
        }
        plan["outputs"]!.AsArray().Add(second);
    }

    /// <summary>只看「到期日」已經過去的耗材（條件用到今天）。</summary>
    public static void WithDateCondition(JsonNode p)
    {
        FieldsOf(p, "thing").Add(JsonNode.Parse(Field("until", "date", "到期日")));
        p["plans"]![0]!["subject"]!["where"] = JsonNode.Parse("""{ "field": "thing.until", "op": "beforeToday" }""");
    }

    /// <summary>換成淨需求計畫（s4p5）：需用單是需求，自配的照配方展開、各開一張配製單，其他的合成一張申請單；重跑回收沒人動過的。</summary>
    public static void WithNet(JsonNode p)
    {
        p["formatVersion"] = 43;
        var modules = p["modules"]!.AsArray();
        foreach (var module in new[]
                 {
                     Module("need", Need, "需用單", "note", Field("thing", "reference", "耗材", To("thing", ", \"required\": true, \"isFilterable\": true")),
                         Field("qty", "decimal", "數量", "{ \"scale\": 3, \"required\": true, \"isFilterable\": true }"),
                         Field("state", "enum", "進度", "{ \"required\": true }", Option("open", "未用") + "," + Option("done", "已用")), Field("on", "date", "使用日"), Field("note", "text", "說明")),
                     Module("batch", Batch, "配製單", "no", Field("no", "autonumber", "單號", "{ \"format\": \"B-{0000}\" }"), Field("thing", "reference", "耗材", To("thing")),
                         Field("qty", "decimal", "數量", "{ \"scale\": 3 }"), Field("on", "date", "需要日"), Field("note", "text", "說明")),
                     Module("recipe", Recipe, "配方", "note", Field("thing", "reference", "耗材", To("thing", ", \"required\": true")), Field("base", "decimal", "配製量", "{ \"scale\": 3, \"required\": true }"),
                         Field("from", "date", "生效日", "{ \"required\": true }"), Field("state", "enum", "配方狀態", "{ \"required\": true }", Option("active", "生效") + "," + Option("old", "失效")), Field("note", "text", "說明")),
                     Module("recipe-line", RecipeLine, "配方明細", "note", Field("recipe", "reference", "配方", To("recipe", ", \"relation\": \"detail\"")), Field("part", "reference", "成分", To("thing")),
                         Field("qty", "decimal", "用量", "{ \"scale\": 3, \"required\": true }"), Field("note", "text", "說明"))
                 }) modules.Add(JsonNode.Parse(module));
        FieldsOf(p, "thing").Add(JsonNode.Parse(Field("own", "boolean", "自配")));
        foreach (var f in new[] { Field("level", "integer", "層", Ro), Field("need", "decimal", "總需求", Dec), Field("net", "decimal", "淨需求", Dec), Field("on", "date", "需求日", Ro) }) FieldsOf(p, "run-line").Add(JsonNode.Parse(f));
        FieldsOf(p, "run").Add(JsonNode.Parse(Field("recycled", "integer", "回收數", Ro)));
        var notes = FieldsOf(p, "run-line").Single(f => (string?)f!["code"] == "notes")!["options"]!.AsArray();
        foreach (var (code, label) in new[] { ("n1", "沒有配方"), ("n2", "沒有日期"), ("n3", "已逾期"), ("n4", "上層不完整") }) notes.Add(JsonNode.Parse(Option(code, label)));

        p["structures"] = JsonNode.Parse("""
            [ { "code": "recipe", "module": "recipe", "output": "recipe.thing", "base": "recipe.base", "date": "recipe.from", "status": { "field": "recipe.state", "active": ["active"] },
                "lines": "recipe-line", "component": "recipe-line.part", "qty": "recipe-line.qty" } ]
            """);
        var plan = p["plans"]![0]!.AsObject();
        foreach (var key in new[] { "threshold", "schedule" }) plan.Remove(key);
        const string own = """{ "field": "thing.own", "op": "eq", "value": true }""";
        plan["kind"] = "net";
        plan["recycle"] = true;
        plan["supply"]![0]!["measure"] = "onHand";
        plan["demand"] = JsonNode.Parse("""[ { "code": "need", "module": "need", "subject": "need.thing", "qty": "need.qty", "headerStates": ["open"], "date": ["need.on"] } ]""");
        plan["explode"] = JsonNode.Parse($$"""{ "structure": "recipe", "when": {{own}} }""");
        plan["outputs"]![0]!.AsObject().Remove("set");   // 淨需求的日期是每個對象自己的，彙總成一張的表頭沒有日期可帶
        plan["otherwise"] = JsonNode.Parse("""[ { "result": "other" } ]""");
        plan["outputs"]!.AsArray().Insert(0, JsonNode.Parse($$"""
            { "code": "batch", "when": {{own}}, "target": "batch", "per": "subject",
              "set": [ { "to": "batch.thing", "from": "$subject" }, { "to": "batch.qty", "from": "$qty" }, { "to": "batch.on", "from": "$date" } ] }
            """));
        var log = plan["runLog"]!;
        log["rows"] = "demand";
        log["header"]!.AsObject().Remove("below");
        log["header"]!["recycled"] = "run.recycled";
        var columns = log["columns"]!.AsObject();
        columns.Remove("threshold");
        foreach (var (key, field) in new[] { ("level", "level"), ("demand", "need"), ("net", "net"), ("date", "on") }) columns[key] = $"run-line.{field}";
        FieldsOf(p, "run-line").Single(f => (string?)f!["code"] == "result")!["options"]!.AsArray().Add(JsonNode.Parse(Option("other", "不處理")));
        log["results"]!["other"] = "other";
        foreach (var (key, code) in new[] { ("noStructure", "n1"), ("noDate", "n2"), ("overdue", "n3"), ("upstreamIncomplete", "n4") }) log["results"]![key] = code;
    }

    public static async Task OpenAsync(HttpClient admin, Action<JsonNode>? change = null)
    {
        var package = JsonNode.Parse(Json())!;
        change?.Invoke(package);
        var res = await admin.PostAsync($"{ApiTestKit.Base}/apps/packages/import", new StringContent(package.ToJsonString(), Encoding.UTF8, "application/json"));
        res.StatusCode.Should().Be(HttpStatusCode.Created, SalesRig.Text(await res.Content.ReadAsStringAsync()));
        var opened = await admin.PostAsJsonAsync($"{ApiTestKit.Base}/apps/packages/{Id}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, SalesRig.Text(await opened.Content.ReadAsStringAsync()));
    }
}
