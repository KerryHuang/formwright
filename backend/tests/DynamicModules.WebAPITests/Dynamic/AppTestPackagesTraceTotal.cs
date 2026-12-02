namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 履約欄位與可手選追溯的測試積木包（s2e 設計 §4.3、§4.4、§4.7；鐵則 3：和銷售無關的模組跑同一組機制）。
/// 目標擁有者 test-tt-owner：委託單 tt-plan（狀態 open／done〔唯讀、鎖定下游〕，done → open 重開）＋明細 tt-plan-line
/// （qty；got 已交量：baseline、max = qty；made 已做量：none、min = got；兩者 accepts 夥伴的 fromPlan）。
/// 來源積木包 test-tt-partner：交付單 tt-hand（狀態 draft／posted／void〔取消類〕）＋明細 tt-hand-line（qty）；作業 tt-task（amount）。
/// 夥伴的整合 fromPlan：tt-hand-line.planLine（lineTrace，可手選）、tt-task.planLine（可手選，derive 表頭 → tt-task.plan、標題 → tt-task.name），
/// traceTotals：tt-hand-line.qty 經 planLine 計入 got（只算 posted），tt-task.amount 計入 made（未取消都算）。
/// id 都不是內建的，不放進 backend/apps/。
/// </summary>
internal static class AppTestPackagesTraceTotal
{
    public const string Owner = "test-tt-owner", Partner = "test-tt-partner", Integration = "fromPlan";
    public const string Plan = "tt-plan", PlanLine = "tt-plan-line", Hand = "tt-hand", HandLine = "tt-hand-line", Task = "tt-task";

    /// <summary><paramref name="accepts"/> 是 got、made 的 accepts 陣列（JSON）。</summary>
    public static string OwnerPackage(string? accepts = null, string version = "1.0.0", int formatVersion = 15)
    {
        accepts ??= $$"""[ { "app": "{{Partner}}", "integration": "{{Integration}}" } ]""";
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Owner}}", "version": "{{version}}", "name": { "zh-TW": "履約目標（測試）" } },
          "groups": [],
          "modules": [
            { "code": "plan", "key": "{{Plan}}", "name": { "zh-TW": "委託單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "open", "label": { "zh-TW": "進行中" }, "color": null },
                               { "code": "done", "label": { "zh-TW": "已結案" }, "color": null } ],
                  "config": { "defaultValue": "opt_open", "required": true } } ] } ] },
            { "code": "plan-line", "key": "{{PlanLine}}", "name": { "zh-TW": "委託明細" }, "kind": "standalone", "titleField": "item",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "plan", "type": "reference", "label": { "zh-TW": "plan" },
                  "config": { "refTarget": { "kind": "module", "key": "plan" }, "relation": "detail" } },
                { "code": "seq", "type": "autonumber", "label": { "zh-TW": "seq" }, "config": { "format": "{0}", "scope": "parent" } },
                { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": { "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },
                { "code": "made", "type": "decimal", "label": { "zh-TW": "made" },
                  "config": { "scale": 3, "readOnly": true, "showInList": true,
                    "traceTotal": { "manual": "none", "min": { "field": "got" }, "accepts": {{accepts}} } } },
                { "code": "got", "type": "decimal", "label": { "zh-TW": "got" },
                  "config": { "scale": 3, "readOnly": true, "showInList": true,
                    "traceTotal": { "manual": "baseline", "max": { "field": "qty" }, "accepts": {{accepts}} } } } ] } ] }
          ],
          "workflows": [ { "module": "plan", "statusField": "status", "initial": "open",
            "states": [ { "option": "open" }, { "option": "done", "readOnly": true, "locksDownstream": true } ],
            "transitions": [ { "from": "open", "to": "done", "groups": [] }, { "from": "done", "to": "open", "groups": [] } ] } ]
        }
        """;
    }

    /// <summary>
    /// 格式 16 的擁有者：委託單多一個狀態 full（已交齊），宣告自動轉移 open ⇄ full（每一列 got ≥ qty；s2e §4.9、T-B9）；
    /// 另有 open → done、full → done 手動結案與 done → open 重開。<paramref name="auto"/> 可整段換掉 auto 宣告。
    /// </summary>
    public static string OwnerAutoPackage(string version = "1.0.0", int formatVersion = 16, string? auto = null, string? extraTransitions = null)
    {
        auto ??= """{ "lines": "plan-line", "match": "all", "field": "plan-line.got", "op": "gte", "compareTo": { "field": "plan-line.qty" } }""";
        return Swap(Swap(Swap(OwnerPackage(version: version, formatVersion: formatVersion),
            """{ "code": "done", "label": { "zh-TW": "已結案" }, "color": null } ],""",
            """{ "code": "full", "label": { "zh-TW": "已交齊" }, "color": null }, { "code": "done", "label": { "zh-TW": "已結案" }, "color": null } ],"""),
            """ "states": [ { "option": "open" }, { "option": "done", "readOnly": true, "locksDownstream": true } ],""",
            """ "states": [ { "option": "open" }, { "option": "full" }, { "option": "done", "readOnly": true, "locksDownstream": true } ],"""),
            """ "transitions": [ { "from": "open", "to": "done", "groups": [] }, { "from": "done", "to": "open", "groups": [] } ] } ]""",
            $$""" "transitions": [ { "from": "open", "to": "full", "groups": [], "auto": {{auto}} }, { "from": "open", "to": "done", "groups": [] }, { "from": "full", "to": "done", "groups": [] }, { "from": "done", "to": "open", "groups": [] }{{extraTransitions}} ] } ]""");
    }

    public const string Kind = "tt-kind";

    /// <summary>
    /// 格式 16 的擁有者（s2e §4.12、T-B3）：多一個主檔 kind（類型 type：goods／service）與委託明細的參照 plan-line.kind。
    /// </summary>
    public static string OwnerKindPackage(string version = "1.0.0") =>
        Swap(Swap(OwnerPackage(version: version, formatVersion: 16),
            "\"modules\": [",
            $$"""
            "modules": [
                { "code": "kind", "key": "{{Kind}}", "name": { "zh-TW": "類型主檔" }, "kind": "standalone", "titleField": "name",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                    { "code": "type", "type": "enum", "label": { "zh-TW": "type" },
                      "options": [ { "code": "goods", "label": { "zh-TW": "實物" }, "color": null },
                                   { "code": "service", "label": { "zh-TW": "服務" }, "color": null } ], "config": {} } ] } ] },
            """),
            """{ "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },""",
            """{ "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } }, { "code": "kind", "type": "reference", "label": { "zh-TW": "kind" }, "config": { "refTarget": { "kind": "module", "key": "kind" } } },""");

    public const string GoodsWhere = $$"""{ "via": "{{Owner}}/plan-line.kind", "field": "{{Owner}}/kind.type", "in": ["goods"] }""";

    /// <summary>格式 16 的來源積木包：got 的來源帶 <paramref name="where"/>（null＝不帶），made 照舊。</summary>
    public static string PartnerWherePackage(string? where = GoodsWhere, string version = "1.0.0") => Swap(PartnerPackage(formatVersion: 16, version: version, traceTotals: $$"""
        [ { "target": "{{Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty", "states": ["posted"]{{(where is null ? "" : $", \"where\": {where}")}} },
          { "target": "{{Owner}}/plan-line.made", "module": "task", "trace": "task.planLine", "sum": "task.amount" } ]
        """), "\"modules\": [\"plan\", \"plan-line\"]", "\"modules\": [\"plan\", \"plan-line\", \"kind\"]");

    /// <summary>字串替換；找不到原文就丟例外（測試夾具寫錯時不默默產出原檔）。</summary>
    public static string Swap(string json, string from, string to) =>
        json.Contains(from, StringComparison.Ordinal) ? json.Replace(from, to, StringComparison.Ordinal) : throw new InvalidOperationException($"夾具找不到：{from}");

    /// <summary><paramref name="traceTotals"/> 是整合的 traceTotals 陣列（JSON，null＝兩條都有）。</summary>
    public const string Conversion = "tt-plan-to-hand";

    /// <summary>整合轉換 委託單 → 交付單（明細追溯 hand-line.planLine，fulfills 指向 got；s2e §4.5）。<paramref name="fulfills"/> null＝不宣告。</summary>
    public static string ConversionJson(string? fulfills = $"{Owner}/plan-line.got", decimal? tolerance = null) => $$"""
        { "code": "{{Conversion}}", "name": { "zh-TW": "委託轉交付" }, "active": true,
          "source": "{{Owner}}/plan", "target": "hand", "sourceStates": ["open"],
          "header": { "sourceField": "hand.plan", "copy": [ { "from": "{{Owner}}/plan.no", "to": "hand.no" } ] },
          "lines": { "sourceModule": "{{Owner}}/plan-line", "targetModule": "hand-line", "sourceLineField": "hand-line.planLine",
                     "quantity": { "from": "{{Owner}}/plan-line.qty", "to": "hand-line.qty" },
                     "copy": [ { "from": "{{Owner}}/plan-line.item", "to": "hand-line.item" } ]{{(tolerance is null ? "" : $", \"tolerancePercent\": {tolerance}")}}{{(fulfills is null ? "" : $", \"fulfills\": \"{fulfills}\"")}} } }
        """;

    /// <summary><paramref name="conversions"/> 是整合的 conversions 陣列（JSON，null＝省略）；有值時交付單多一個唯讀表頭追溯 hand.plan。</summary>
    public static string PartnerPackage(string? traceTotals = null, string version = "1.0.0", int formatVersion = 15, string? conversions = null)
    {
        var headerTrace = conversions is null ? "" : $$"""
              { "module": "hand", "block": "main", "code": "plan", "type": "reference", "label": { "zh-TW": "plan" },
                "config": { "readOnly": true, "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "plan" } } },
            """;
        // 有轉換時交付明細的追溯改由轉換寫入（唯讀、不可手選，同庫存出貨明細）
        var handPick = conversions is null
            ? $$"""
            "linePick": { "headerGuard": { "field": "{{Owner}}/plan.status", "in": ["open"] } }
            """.Trim()
            : "\"readOnly\": true";
        var conversionPart = conversions is null ? "" : $$""", "conversions": {{conversions}}""";
        traceTotals ??= $$"""
            [ { "target": "{{Owner}}/plan-line.got", "module": "hand-line", "trace": "hand-line.planLine", "sum": "hand-line.qty", "states": ["posted"] },
              { "target": "{{Owner}}/plan-line.made", "module": "task", "trace": "task.planLine", "sum": "task.amount" } ]
            """;
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Partner}}", "version": "{{version}}", "name": { "zh-TW": "履約來源（測試）" } },
          "groups": [],
          "integrations": [ { "code": "{{Integration}}", "name": { "zh-TW": "委託單履約" },
            "with": [ { "id": "{{Owner}}", "modules": ["plan", "plan-line"] } ],
            "fields": [{{headerTrace}}
              { "module": "hand-line", "block": "main", "code": "planLine", "type": "reference", "label": { "zh-TW": "planLine" },
                "config": { "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "plan-line" },
                            {{handPick}} } },
              { "module": "task", "block": "main", "code": "plan", "type": "reference", "label": { "zh-TW": "plan" },
                "config": { "readOnly": true, "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "plan" } } },
              { "module": "task", "block": "main", "code": "planLine", "type": "reference", "label": { "zh-TW": "planLine" },
                "config": { "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "plan-line" },
                            "linePick": { "headerGuard": { "field": "{{Owner}}/plan.status", "in": ["open"] }, "pickerFields": ["qty"] },
                            "derive": [ { "from": "{{Owner}}/plan-line.plan", "to": "task.plan" }, { "from": "{{Owner}}/plan-line.item", "to": "task.name" } ] } } ],
            "traceTotals": {{traceTotals}}{{conversionPart}} } ],
          "modules": [
            { "code": "hand", "key": "{{Hand}}", "name": { "zh-TW": "交付單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "posted", "label": { "zh-TW": "已交付" }, "color": null },
                               { "code": "void", "label": { "zh-TW": "作廢" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "hand-line", "key": "{{HandLine}}", "name": { "zh-TW": "交付明細" }, "kind": "standalone", "titleField": "item",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "hand", "type": "reference", "label": { "zh-TW": "hand" },
                  "config": { "refTarget": { "kind": "module", "key": "hand" }, "relation": "detail" } },
                { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": { "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } } ] } ] },
            { "code": "task", "key": "{{Task}}", "name": { "zh-TW": "作業" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": {} },
                { "code": "amount", "type": "decimal", "label": { "zh-TW": "amount" }, "config": { "scale": 3 } } ] } ] }
          ],
          "workflows": [ { "module": "hand", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "posted" }, { "option": "void", "readOnly": true, "cancelled": true } ],
            "transitions": [ { "from": "draft", "to": "posted", "groups": [] }, { "from": "posted", "to": "draft", "groups": [] },
                             { "from": "draft", "to": "void", "groups": [] }, { "from": "posted", "to": "void", "groups": [] } ] } ]
        }
        """;
    }
}
