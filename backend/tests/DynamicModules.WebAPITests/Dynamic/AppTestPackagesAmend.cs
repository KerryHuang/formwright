namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2f 的測試積木包 test-amend（設計 §4、§5、§6；驗收 T-F2～T-F11、T-F18、T-F28）。只用通用字，不帶業務詞。
/// <list type="bullet">
/// <item>am-doc 單據（no、note、status、total＝明細 amount 加總）：draft（起始）→ confirmed ⇄ changing（可編輯、變更狀態）→ cancelled（唯讀、取消類）。</item>
/// <item>am-line 明細（name、ref → am-ref、kind a／b、qty、due、price、amount＝qty*price）。</item>
/// <item>am-job 目標（name、qty、due、docLine lineTrace → am-line、status draft／released／cancelled）；事件 am-confirm-job 在
/// draft／changing → confirmed 時對 kind = a 的列建草稿 am-job，宣告 amend（draft 自動跟、歸零取消、通知 aPlanner）。</item>
/// <item>am-ship／am-ship-line 下游（sourceLine lineTrace → am-line、複製 name 與 ref、數量 qty）；轉換 am-doc-to-ship 只收 confirmed。</item>
/// </list>
/// </summary>
internal static class AppTestPackagesAmend
{
    public const string Id = "test-amend";
    public const string Doc = "am-doc", Line = "am-line", Ref = "am-ref", Job = "am-job", Ship = "am-ship", ShipLine = "am-ship-line";
    public const string Event = "am-confirm-job", Conversion = "am-doc-to-ship", Planner = "aPlanner";

    private const string Amend = """
        , "amend": { "updateWhen": { "states": ["draft"] }, "set": ["am-job.qty", "am-job.due"],
                     "cancelWhenZero": { "field": "am-line.qty", "to": "cancelled" }, "notify": { "groups": ["aPlanner"] } }
        """;

    private static string StatusEvent(string state) => $$"""
        , { "code": "am-ref-to-{{state}}", "name": { "zh-TW": "參照改單據狀態 {{state}}" }, "active": true, "source": "am-ref",
            "trigger": { "on": "update" }, "when": { "all": [ { "field": "am-ref.action", "op": "eq", "value": "{{state}}" } ] },
            "effects": [ { "code": "touch", "kind": "update", "target": "am-doc", "via": "am-ref.doc",
              "set": [ { "to": "am-doc.status", "const": "opt_{{state}}" } ] } ] }
        """;

    /// <param name="withAmend">am-confirm-job 宣告 amend；false 時有事實的單不能進變更（T-F5）。</param>
    /// <param name="reasonRequired">changing 的 amending.reasonRequired；false 時寫成 <c>true</c>。</param>
    /// <param name="withSecondAmending">am-doc 多一個變更狀態 changing2（confirmed ⇄ changing2、changing → changing2）。</param>
    /// <param name="withStatusEvent">am-ref 多 doc（參照 am-doc）、action 兩欄與三個改 am-doc 狀態的事件（事件效果進出變更狀態）。</param>
    public static string Package(bool withAmend = true, string version = "1.0.0", int formatVersion = 18, bool reasonRequired = true,
        bool withSecondAmending = false, bool withStatusEvent = false)
    {
        var amending = reasonRequired ? """{ "reasonRequired": true }""" : "true";
        var refExtra = withStatusEvent ? """
            ,
                { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" }, "config": { "refTarget": { "kind": "module", "key": "am-doc" } } },
                { "code": "action", "type": "text", "label": { "zh-TW": "action" }, "config": {} }
            """ : "";
        var option2 = withSecondAmending ? """ { "code": "changing2", "label": { "zh-TW": "變更中二" }, "color": null },""" : "";
        var state2 = withSecondAmending ? $$""" { "option": "changing2", "editable": true, "amending": {{amending}} },""" : "";
        var transition2 = withSecondAmending ? """
             { "from": "confirmed", "to": "changing2", "groups": [] }, { "from": "changing2", "to": "confirmed", "groups": [] },
             { "from": "changing", "to": "changing2", "groups": [] },
            """ : "";
        var statusEvents = withStatusEvent ? StatusEvent("changing") + StatusEvent("confirmed") + StatusEvent("cancelled") : "";
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Id}}", "version": "{{version}}", "name": { "zh-TW": "變更測試" } },
          "groups": [ { "code": "aPlanner", "name": { "zh-TW": "甲群組" } } ],
          "modules": [
            { "code": "am-ref", "key": "{{Ref}}", "name": { "zh-TW": "參照目標" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } }{{refExtra}} ] } ],
              "permissions": [] },
            { "code": "am-doc", "key": "{{Doc}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "files", "type": "attachment", "label": { "zh-TW": "files" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "confirmed", "label": { "zh-TW": "已確認" }, "color": null },
                               { "code": "changing", "label": { "zh-TW": "變更中" }, "color": null },{{option2}}
                               { "code": "cancelled", "label": { "zh-TW": "已取消" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } },
                { "code": "total", "type": "rollup", "label": { "zh-TW": "total" },
                  "config": { "rollup": { "sourceField": "am-line.doc", "function": "sum", "aggregateField": "am-line.amount" } } } ] } ],
              "permissions": [] },
            { "code": "am-line", "key": "{{Line}}", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" },
                  "config": { "refTarget": { "kind": "module", "key": "am-doc" }, "relation": "detail" } },
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": {} },
                { "code": "ref", "type": "reference", "label": { "zh-TW": "ref" }, "config": { "refTarget": { "kind": "module", "key": "am-ref" } } },
                { "code": "kind", "type": "enum", "label": { "zh-TW": "kind" },
                  "options": [ { "code": "a", "label": { "zh-TW": "甲" }, "color": null }, { "code": "b", "label": { "zh-TW": "乙" }, "color": null } ], "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } },
                { "code": "due", "type": "date", "label": { "zh-TW": "due" }, "config": {} },
                { "code": "price", "type": "currency", "label": { "zh-TW": "price" }, "config": { "scale": 0 } },
                { "code": "amount", "type": "formula", "label": { "zh-TW": "amount" },
                  "config": { "formula": "{qty} * {price}", "resultType": "currency", "scale": 0 } } ] } ],
              "permissions": [] },
            { "code": "am-job", "key": "{{Job}}", "name": { "zh-TW": "作業" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } },
                { "code": "due", "type": "date", "label": { "zh-TW": "due" }, "config": {} },
                { "code": "docLine", "type": "reference", "label": { "zh-TW": "docLine" },
                  "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "am-line" } } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "released", "label": { "zh-TW": "已發放" }, "color": null },
                               { "code": "cancelled", "label": { "zh-TW": "已取消" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ],
              "permissions": [] },
            { "code": "am-ship", "key": "{{Ship}}", "name": { "zh-TW": "下游單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": {} },
                { "code": "fromDoc", "type": "reference", "label": { "zh-TW": "fromDoc" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "am-doc" } } } ] } ],
              "permissions": [] },
            { "code": "am-ship-line", "key": "{{ShipLine}}", "name": { "zh-TW": "下游明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "ship", "type": "reference", "label": { "zh-TW": "ship" },
                  "config": { "refTarget": { "kind": "module", "key": "am-ship" }, "relation": "detail" } },
                { "code": "sourceLine", "type": "reference", "label": { "zh-TW": "sourceLine" },
                  "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "am-line" } } },
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": {} },
                { "code": "ref", "type": "reference", "label": { "zh-TW": "ref" }, "config": { "refTarget": { "kind": "module", "key": "am-ref" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } } ] } ],
              "permissions": [] }
          ],
          "workflows": [
            { "module": "am-doc", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "confirmed" }, { "option": "changing", "editable": true, "amending": {{amending}} },{{state2}}
                          { "option": "cancelled", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "draft", "to": "confirmed", "groups": [] }, { "from": "confirmed", "to": "changing", "groups": [] },
                               { "from": "changing", "to": "confirmed", "groups": [] }, { "from": "changing", "to": "cancelled", "groups": [] },{{transition2}}
                               { "from": "confirmed", "to": "cancelled", "groups": [] }, { "from": "draft", "to": "cancelled", "groups": [] } ] },
            { "module": "am-job", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "released" }, { "option": "cancelled", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "draft", "to": "released", "groups": [] }, { "from": "draft", "to": "cancelled", "groups": [] },
                               { "from": "released", "to": "cancelled", "groups": [] } ] }
          ],
          "conversions": [
            { "code": "{{Conversion}}", "name": { "zh-TW": "單據轉下游" }, "active": true,
              "source": "am-doc", "target": "am-ship", "sourceStates": ["confirmed"],
              "header": { "sourceField": "am-ship.fromDoc", "copy": [] },
              "lines": { "sourceModule": "am-line", "targetModule": "am-ship-line", "sourceLineField": "am-ship-line.sourceLine",
                         "quantity": { "from": "am-line.qty", "to": "am-ship-line.qty" },
                         "copy": [ { "from": "am-line.name", "to": "am-ship-line.name" }, { "from": "am-line.ref", "to": "am-ship-line.ref" } ] } }
          ],
          "events": [
            { "code": "{{Event}}", "name": { "zh-TW": "確認建作業" }, "active": true, "source": "am-doc",
              "trigger": { "on": "transition", "from": ["draft", "changing"], "to": "confirmed" }, "when": null,
              "effects": [ { "code": "create", "kind": "create", "target": "am-job", "each": "am-line",
                "eachWhere": [ { "field": "am-line.kind", "in": ["a"] } ],
                "set": [ { "to": "am-job.docLine", "from": { "side": "line", "field": "$row" } },
                         { "to": "am-job.name", "from": { "side": "line", "field": "am-line.name" } },
                         { "to": "am-job.qty", "from": { "side": "line", "field": "am-line.qty" } },
                         { "to": "am-job.due", "from": { "side": "line", "field": "am-line.due" } },
                         { "to": "am-job.status", "const": "opt_draft" } ] } ]{{(withAmend ? Amend : "")}} }{{statusEvents}}
          ]
        }
        """;
    }
}
