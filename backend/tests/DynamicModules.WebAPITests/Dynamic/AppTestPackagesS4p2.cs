namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p2 核心能力的測試積木包（格式 37）。和生產、銷售無關的代號（鐵則 3、T-P40：空系統建臨時模組就能用）。
/// <list type="bullet">
/// <item>part：零件主檔。</item>
/// <item>plan：配方（版本表頭）＋ plan-step（步驟明細：seq、name、hours、hoursPerUnit 公式 = hours ÷ $parent.baseQty）＋ plan-part（用料明細：part、qty、scrap）。
/// 狀態 draft → active → off、active → draft；status 被引用後鎖 active → draft（K-03）；copy 開啟、重設 from（K-04）；結構 plan（K-02）。</item>
/// <item>job：工作單，plan 參照的預設鏈以查表取「同 part、狀態 active、from ≤ start（空白用今天）」那一張本身（C-01 擴充）；
/// job-step 是明細，src 是指向 plan-step 的唯讀追溯。事件 job-steps-new（新增）、job-steps-edit（plan 或 qty 改了）依 plan 的步驟同步（K-05）。</item>
/// </list>
/// </summary>
internal static class AppTestPackagesS4p2
{
    public const string Id = "test-s4p2";
    public const string Part = "s4-part", Plan = "s4-plan", PlanStep = "s4-plan-step", PlanPart = "s4-plan-part", Job = "s4-job", JobStep = "s4-job-step";

    private static string Text(string code, string extra = "") =>
        $$"""{ "code": "{{code}}", "type": "text", "label": { "zh-TW": "{{code}}" }, "config": { {{extra}} } }""";
    private static string Num(string code, string type = "decimal", string extra = "\"scale\": 3") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": { {{extra}} } }""";
    private static string Ref(string code, string target, string extra = "") =>
        $$"""{ "code": "{{code}}", "type": "reference", "label": { "zh-TW": "{{code}}" }, "config": { "refTarget": { "kind": "module", "key": "{{target}}" }{{(extra.Length > 0 ? ", " + extra : "")}} } }""";

    public static string Package(int formatVersion = 37, string version = "1.0.0", string? lockConfig = null, string? copy = null, bool structures = true,
        string title = "\"titleField\": \"label\"", string? workflow = null) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Id}}", "version": "{{version}}", "name": { "zh-TW": "s4p2 核心（測試）" } },
          "groups": [],
          "modules": [
            { "code": "part", "key": "{{Part}}", "name": { "zh-TW": "零件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{Text("name", "\"required\": true")}} ] } ] },
            { "code": "plan", "key": "{{Plan}}", "name": { "zh-TW": "配方" }, "kind": "standalone", {{title}},
              "copy": {{copy ?? """{ "enabled": true, "reset": ["from"] }"""}},
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "autonumber", "label": { "zh-TW": "no" }, "config": { "format": "P-{0000}" } },
                {{Ref("part", "part", "\"required\": true")}},
                {{Text("label", "\"required\": true")}},
                {{Text("secret")}},
                {{Num("go", "integer", "")}},
                { "code": "from", "type": "date", "label": { "zh-TW": "from" }, "config": {} },
                {{Num("baseQty", "decimal", "\"scale\": 3, \"defaultValue\": 1")}},
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "active", "label": { "zh-TW": "生效" }, "color": null },
                               { "code": "off", "label": { "zh-TW": "停用" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true,
                    "lockWhenReferenced": {{lockConfig ?? """{ "by": true, "transitions": [ { "from": "active", "to": "draft" } ] }"""}} } } ] } ] },
            { "code": "plan-step", "key": "{{PlanStep}}", "name": { "zh-TW": "配方步驟" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                {{Ref("plan", "plan", "\"relation\": \"detail\"")}},
                {{Num("seq", "integer", "")}},
                {{Text("name")}},
                {{Num("hours", "decimal", "\"scale\": 2")}},
                { "code": "hoursPerUnit", "type": "formula", "label": { "zh-TW": "hoursPerUnit" }, "config": { "formula": "{hours} / {$parent.baseQty}", "resultType": "number", "scale": 6 } } ] } ] },
            { "code": "plan-part", "key": "{{PlanPart}}", "name": { "zh-TW": "配方用料" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                {{Ref("plan", "plan", "\"relation\": \"detail\"")}},
                {{Ref("part", "part", "\"required\": true")}},
                {{Num("qty")}},
                {{Num("scrap", "percent", "\"scale\": 2")}},
                {{Text("note")}} ] } ] },
            { "code": "job", "key": "{{Job}}", "name": { "zh-TW": "工作單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "autonumber", "label": { "zh-TW": "no" }, "config": { "format": "J-{0000}" } },
                {{Ref("part", "part", "\"required\": true")}},
                { "code": "start", "type": "date", "label": { "zh-TW": "start" }, "config": {} },
                {{Num("qty")}},
                {{Ref("plan", "plan", """
                  "parentFilter": { "sourceField": "job.part", "targetField": "plan.part" },
                  "defaultChain": [ { "lookup": { "module": "plan",
                      "match": [ { "field": "plan.part", "eq": "part" }, { "field": "plan.status", "const": "active" } ],
                      "date": { "field": "plan.from", "onOrBefore": "start", "orToday": true }, "value": "$id" },
                    "onCreateOnly": true } ]
                """)}} ] } ] },
            { "code": "job-step", "key": "{{JobStep}}", "name": { "zh-TW": "工作步驟" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                {{Ref("job", "job", "\"relation\": \"detail\"")}},
                {{Num("seq", "integer", "")}},
                {{Text("name")}},
                {{Num("hours", "decimal", "\"scale\": 2")}},
                {{Ref("src", "plan-step", "\"relation\": \"lineTrace\", \"readOnly\": true")}} ] } ] }
          ],
          "workflows": [ {{workflow ?? DefaultWorkflow}} ],
          {{(structures ? StructuresPart : "")}}
          "events": [ {{SyncEvent("job-steps-new", """{ "on": "create" }""")}},
                      {{SyncEvent("job-steps-edit", """{ "on": "update", "watch": ["job.plan", "job.qty"] }""")}} ]
        }
        """;

    private const string DefaultWorkflow = """
        { "module": "plan", "statusField": "status", "initial": "draft",
          "states": [ { "option": "draft" }, { "option": "active", "readOnly": true }, { "option": "off", "readOnly": true } ],
          "transitions": [ { "from": "draft", "to": "active", "groups": [] }, { "from": "active", "to": "draft", "groups": [] },
                           { "from": "active", "to": "off", "groups": [] }, { "from": "off", "to": "active", "groups": [] } ] }
        """;

    /// <summary>
    /// 生效可編輯、另有「待生效 → 生效」自動轉移（表頭 go ≥ 1）的狀態流程：自動轉移與生效中改值也要經過結構與被引用鎖的檢查（s4p2 修正第一輪）。
    /// 選項只有 draft／active／off，待生效借用 off。
    /// </summary>
    public const string AutoWorkflow = """
        { "module": "plan", "statusField": "status", "initial": "draft",
          "states": [ { "option": "draft" }, { "option": "off" }, { "option": "active" } ],
          "transitions": [ { "from": "draft", "to": "off", "groups": [] }, { "from": "active", "to": "draft", "groups": [] },
                           { "from": "off", "to": "active", "groups": [], "auto": { "field": "plan.go", "op": "gte", "compareTo": { "value": 1 } } } ] }
        """;

    private const string StructuresPart = """
          "structures": [ { "code": "plan", "module": "plan", "output": "plan.part", "base": "plan.baseQty", "date": "plan.from",
            "status": { "field": "plan.status", "active": ["active"] }, "label": "plan.label",
            "lines": "plan-part", "component": "plan-part.part", "qty": "plan-part.qty", "scrap": "plan-part.scrap" } ],
        """;

    public static string SyncEvent(string code, string trigger) => $$"""
        { "code": "{{code}}", "name": { "zh-TW": "{{code}}" }, "active": true, "source": "job", "trigger": {{trigger}}, "when": null,
          "effects": [ { "code": "steps", "kind": "create", "target": "job-step",
            "each": { "via": "job.plan", "lines": "plan-step" }, "trace": "job-step.src", "sync": true,
            "set": [ { "to": "job-step.seq", "from": { "side": "line", "field": "plan-step.seq" } },
                     { "to": "job-step.name", "from": { "side": "line", "field": "plan-step.name" } },
                     { "to": "job-step.hours", "formula": { "side": "line", "expr": "ROUND({plan-step.hoursPerUnit} * {$parent.qty}, 2)" } } ] } ] }
        """;
}
