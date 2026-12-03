namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2e-b2 的測試積木包（設計 §4.6、§4.10、§4.11、§4.13～§4.15；驗收 T-B4～T-B8）。和銷售、生產、庫存無關的 id（鐵則 3）。
/// <list type="bullet">
/// <item>觸發方 test-pe-y：類型主檔 kind（type：a／b；mode：make／buy）、申請單 req（draft → approved，void 取消類）＋明細 req-line
/// （kind 參照、qty、due、got：baseline 履約欄位、max = qty、accepts test-pe-x 的 fromY）。</item>
/// <item>擁有者 test-pe-x：作業 job（draft／open／void 取消類；qty、due、note）、報工型分錄 rep（job 參照、good、reverses）。
/// 整合 fromY（夥伴 test-pe-y）：job.reqLine（可手選 lineTrace：headerGuard approved、where type = a；derive req → job.req）、
/// 履約來源 job.qty → got（where type = a），夥伴觸發事件 pe-make（req draft → approved 時對 type = a 且 mode = make 的列建 job，
/// mode 沒值 fail；$row 寫 reqLine；catchUp approved）。
/// 整合 toZ（夥伴 test-pe-z）：job.wh（參照倉）、事件 pe-post（rep 新增且 good &gt; 0 → 夥伴流水帳 mv，倉經 via 讀 job.wh）與
/// pe-undo（rep 新增且 reverses 有值 → 依 ofRecord 沖回 pe-post）。</item>
/// <item>夥伴 test-pe-z：倉 store、流水帳 mv（store、qty、no、reverses）。</item>
/// </list>
/// </summary>
internal static class AppTestPackagesPartnerEvent
{
    public const string Y = "test-pe-y", X = "test-pe-x", Z = "test-pe-z", FromY = "fromY", ToZ = "toZ";
    public const string Kind = "pe-kind", Req = "pe-req", ReqLine = "pe-req-line", Job = "pe-job", Rep = "pe-rep", Store = "pe-store", Mv = "pe-mv";
    public const string Make = "pe-make", Post = "pe-post", Undo = "pe-undo";

    private const string DispatchOption = """ { "code": "dispatched", "label": { "zh-TW": "派工中" }, "color": null },""";
    private const string DispatchState = """ { "option": "dispatched" },""";
    private const string DispatchTransition =
        """ { "from": "approved", "to": "dispatched", "auto": { "lines": "req-line", "match": "any", "field": "req-line.got", "op": "gt", "compareTo": { "value": 0 } } },""";

    /// <summary><paramref name="autoDispatch"/>：申請單多一個狀態 dispatched（派工中），approved ⇄ dispatched 依明細 got 自動轉移，
    /// 形狀是 match any、op gt、常數 0（至少派出一件就算派工中；T-B9，與銷售的 all／gte／欄位比較刻意不同）。</summary>
    public static string YPackage(string version = "1.0.0", int formatVersion = 17, bool autoDispatch = false) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Y}}", "version": "{{version}}", "name": { "zh-TW": "觸發方（測試）" } },
          "groups": [],
          "modules": [
            { "code": "kind", "key": "{{Kind}}", "name": { "zh-TW": "類型主檔" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "type", "type": "enum", "label": { "zh-TW": "類型" },
                  "options": [ { "code": "a", "label": { "zh-TW": "甲" }, "color": null }, { "code": "b", "label": { "zh-TW": "乙" }, "color": null } ], "config": {} },
                { "code": "mode", "type": "enum", "label": { "zh-TW": "方式" },
                  "options": [ { "code": "make", "label": { "zh-TW": "建" }, "color": null }, { "code": "buy", "label": { "zh-TW": "買" }, "color": null } ], "config": {} } ] } ] },
            { "code": "req", "key": "{{Req}}", "name": { "zh-TW": "申請單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "approved", "label": { "zh-TW": "已核准" }, "color": null },{{(autoDispatch ? DispatchOption : "")}}
                               { "code": "void", "label": { "zh-TW": "作廢" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "req-line", "key": "{{ReqLine}}", "name": { "zh-TW": "申請明細" }, "kind": "standalone", "titleField": "item",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "req", "type": "reference", "label": { "zh-TW": "req" },
                  "config": { "refTarget": { "kind": "module", "key": "req" }, "relation": "detail" } },
                { "code": "seq", "type": "autonumber", "label": { "zh-TW": "seq" }, "config": { "format": "{0}", "scope": "parent" } },
                { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": {} },
                { "code": "kind", "type": "reference", "label": { "zh-TW": "kind" }, "config": { "refTarget": { "kind": "module", "key": "kind" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },
                { "code": "due", "type": "date", "label": { "zh-TW": "due" }, "config": {} },
                { "code": "got", "type": "decimal", "label": { "zh-TW": "got" },
                  "config": { "scale": 3, "readOnly": true, "showInList": true,
                    "traceTotal": { "manual": "baseline", "max": { "field": "qty" }, "accepts": [ { "app": "{{X}}", "integration": "{{FromY}}" } ] } } } ] } ] }
          ],
          "workflows": [ { "module": "req", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "approved" },{{(autoDispatch ? DispatchState : "")}} { "option": "void", "readOnly": true, "cancelled": true } ],
            "transitions": [ { "from": "draft", "to": "approved", "groups": [] }, { "from": "approved", "to": "draft", "groups": [] },{{(autoDispatch ? DispatchTransition : "")}}
                             { "from": "draft", "to": "void", "groups": [] }, { "from": "approved", "to": "void", "groups": [] } ] } ]
        }
        """;

    public static string ZPackage(string version = "1.0.0") => $$"""
        {
          "format": "formwright-app", "formatVersion": 17,
          "manifest": { "id": "{{Z}}", "version": "{{version}}", "name": { "zh-TW": "流水帳方（測試）" } },
          "groups": [],
          "modules": [
            { "code": "store", "key": "{{Store}}", "name": { "zh-TW": "倉" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } } ] } ] },
            { "code": "mv", "key": "{{Mv}}", "name": { "zh-TW": "異動" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "store", "type": "reference", "label": { "zh-TW": "store" }, "config": { "required": true, "refTarget": { "kind": "module", "key": "store" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "reverses" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "mv" } } } ] } ] }
          ],
          "ledgers": [ { "module": "mv", "reversalField": "mv.reverses", "negate": ["mv.qty"], "swap": [] } ]
        }
        """;

    /// <summary>pe-make 事件（夥伴觸發）；<paramref name="effect"/> 可整段換掉效果宣告。</summary>
    public static string MakeEvent(string? eachWhere = null, string? catchUp = """{ "states": ["approved"] }""", string? effect = null, string source = $"{Y}/req")
    {
        eachWhere ??= $$"""
            [ { "via": "{{Y}}/req-line.kind", "field": "{{Y}}/kind.type", "in": ["a"] },
              { "via": "{{Y}}/req-line.kind", "field": "{{Y}}/kind.mode", "in": ["make"], "onEmpty": "fail" } ]
            """;
        effect ??= $$"""
            { "code": "create", "kind": "create", "target": "job", "each": "{{Y}}/req-line", "eachWhere": {{eachWhere}},
              "set": [ { "to": "job.reqLine", "from": { "side": "line", "field": "$row" } },
                       { "to": "job.qty", "from": { "side": "line", "field": "{{Y}}/req-line.qty" } },
                       { "to": "job.due", "from": { "side": "line", "field": "{{Y}}/req-line.due" } },
                       { "to": "job.status", "const": "opt_draft" } ] }
            """;
        return $$"""
            { "code": "{{Make}}", "name": { "zh-TW": "核准建作業" }, "active": true, "source": "{{source}}",
              "trigger": { "on": "transition", "from": ["draft"], "to": "approved" }, "when": null,
              {{(catchUp is null ? "" : $"\"catchUp\": {catchUp},")}}
              "effects": [ {{effect}} ] }
            """;
    }

    public static string PostEvent(string? setStore = null) => $$"""
        { "code": "{{Post}}", "name": { "zh-TW": "報工入帳" }, "active": true, "source": "rep",
          "trigger": { "on": "create" }, "when": { "all": [ { "field": "rep.good", "op": "gt", "value": 0 } ] }, "catchUp": {},
          "effects": [ { "code": "post", "kind": "create", "target": "{{Z}}/mv",
            "set": [ {{setStore ?? """{ "to": "test-pe-z/mv.store", "from": { "side": "header", "via": "rep.job", "field": "job.wh" } }"""}},
                     { "to": "{{Z}}/mv.qty", "from": { "side": "header", "field": "rep.good" } },
                     { "to": "{{Z}}/mv.no", "from": { "side": "header", "field": "rep.no" } } ] } ] }
        """;

    public const string UndoEvent = $$"""
        { "code": "{{Undo}}", "name": { "zh-TW": "報工沖銷沖帳" }, "active": true, "source": "rep",
          "trigger": { "on": "create" }, "when": { "all": [ { "field": "rep.reverses", "op": "isNotEmpty" } ] },
          "effects": [ { "code": "undo", "kind": "reverse", "target": "{{Z}}/mv", "ofEvent": "{{Post}}", "ofEffect": "post", "ofRecord": "rep.reverses" } ] }
        """;

    /// <summary>擁有者。<paramref name="events"/> 是 fromY 的 events 陣列內容（null＝只有 pe-make）；<paramref name="toZ"/> 為 false 時不宣告 toZ。</summary>
    public static string XPackage(string? events = null, bool toZ = true, string version = "1.0.0", int formatVersion = 17,
        string? toZEvents = null, string? extraChecks = null)
    {
        events ??= MakeEvent();
        toZEvents ??= $"{PostEvent()}, {UndoEvent}";
        var toZPart = !toZ ? "" : $$"""
            , { "code": "{{ToZ}}", "name": { "zh-TW": "報工入帳" },
                "with": [ { "id": "{{Z}}", "modules": ["store", "mv"] } ], "onPartnerClosed": "skip",
                "fields": [ { "module": "job", "block": "main", "code": "wh", "type": "reference", "label": { "zh-TW": "入帳倉" },
                              "config": { "showInList": true, "refTarget": { "kind": "module", "app": "{{Z}}", "key": "store" } } } ],
                "checks": [{{extraChecks}}],
                "events": [ {{toZEvents}} ] }
            """;
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{X}}", "version": "{{version}}", "name": { "zh-TW": "擁有者（測試）" } },
          "groups": [],
          "integrations": [
            { "code": "{{FromY}}", "name": { "zh-TW": "參照申請單" },
              "with": [ { "id": "{{Y}}", "modules": ["req", "req-line", "kind"] } ], "onPartnerClosed": "skip",
              "fields": [
                { "module": "job", "block": "main", "code": "req", "type": "reference", "label": { "zh-TW": "來源申請單" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "app": "{{Y}}", "key": "req" } } },
                { "module": "job", "block": "main", "code": "reqLine", "type": "reference", "label": { "zh-TW": "來源申請明細" },
                  "config": { "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Y}}", "key": "req-line" },
                              "linePick": { "headerGuard": { "field": "{{Y}}/req.status", "in": ["approved"] },
                                            "where": { "via": "{{Y}}/req-line.kind", "field": "{{Y}}/kind.type", "in": ["a"] } },
                              "derive": [ { "from": "{{Y}}/req-line.req", "to": "job.req" } ] } } ],
              "traceTotals": [ { "target": "{{Y}}/req-line.got", "module": "job", "trace": "job.reqLine", "sum": "job.qty",
                                 "where": { "via": "{{Y}}/req-line.kind", "field": "{{Y}}/kind.type", "in": ["a"] } } ],
              "events": [ {{events}} ] }{{toZPart}}
          ],
          "modules": [
            { "code": "job", "key": "{{Job}}", "name": { "zh-TW": "作業" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "autonumber", "label": { "zh-TW": "no" }, "config": { "format": "J-{000}" } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },
                { "code": "due", "type": "date", "label": { "zh-TW": "due" }, "config": {} },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "open", "label": { "zh-TW": "進行" }, "color": null },
                               { "code": "void", "label": { "zh-TW": "作廢" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "rep", "key": "{{Rep}}", "name": { "zh-TW": "報工" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "job", "type": "reference", "label": { "zh-TW": "job" }, "config": { "required": true, "refTarget": { "kind": "module", "key": "job" } } },
                { "code": "good", "type": "decimal", "label": { "zh-TW": "good" }, "config": { "scale": 3 } },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "reverses" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "rep" } } } ] } ] }
          ],
          "workflows": [ { "module": "job", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "open" }, { "option": "void", "readOnly": true, "cancelled": true } ],
            "transitions": [ { "from": "draft", "to": "open", "groups": [] }, { "from": "draft", "to": "void", "groups": [] }, { "from": "open", "to": "void", "groups": [] } ] } ],
          "ledgers": [ { "module": "rep", "reversalField": "rep.reverses", "negate": ["rep.good"], "swap": [] } ]
        }
        """;
    }

    /// <summary>字串替換；找不到原文就丟例外。</summary>
    public static string Swap(string json, string from, string to) => AppTestPackagesTraceTotal.Swap(json, from, to);
}
