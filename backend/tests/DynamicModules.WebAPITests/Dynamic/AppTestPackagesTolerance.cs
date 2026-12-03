namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 逐列容許比例的測試積木包（s2f 設計 §8；鐵則 3：和銷售、採購無關的模組跑同一組機制）。
/// 擁有者 test-tl-owner：主檔 tl-party（pct）、tl-thing（name、pct）；單據 tl-doc（no、party、status open／done）＋明細 tl-line
/// （thing、qty 帶 toleranceField: pct、pct 帶 defaultChain：$parent.party → thing、note、done 履約欄位 baseline、max = qty、accepts 夥伴的 fromDoc）。
/// 夥伴 test-tl-partner：出單 tl-out（no、doc、status draft／posted／void）＋明細 tl-out-line（docLine lineTrace、thing、qty、note、pct）；
/// 整合 fromDoc：轉換 tl-doc-to-out（lines.tolerancePercent 可參數化、fulfills done），traceTotals：tl-out-line.qty 經 docLine 計入 done（只算 posted）。
/// id 都不是內建的，不放進 backend/apps/。
/// </summary>
internal static class AppTestPackagesTolerance
{
    public const string Owner = "test-tl-owner", Partner = "test-tl-partner", Integration = "fromDoc", Conversion = "tl-doc-to-out";
    public const string Party = "tl-party", Thing = "tl-thing", Doc = "tl-doc", Line = "tl-line", Out = "tl-out", OutLine = "tl-out-line";

    /// <param name="withTolerance">false 時拿掉 toleranceField 與 defaultChain（格式 17 的對照）。</param>
    /// <param name="withCopy">加副本單 tl-copy／tl-copy-line（明細 pct 帶 defaultChain：thing → thing.pct）與一般轉換 tl-doc-to-copy，驗轉換建出的列也求值（設計 §8.1）。</param>
    public static string OwnerPackage(bool withTolerance = true, int formatVersion = 18, string version = "1.0.0", bool withCopy = false)
    {
        var copyModules = withCopy ? """
            ,
            { "code": "copy", "key": "tl-copy", "name": { "zh-TW": "副本單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": {} },
                { "code": "fromDoc", "type": "reference", "label": { "zh-TW": "fromDoc" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "doc" } } } ] } ] },
            { "code": "copy-line", "key": "tl-copy-line", "name": { "zh-TW": "副本明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "copy", "type": "reference", "label": { "zh-TW": "copy" },
                  "config": { "refTarget": { "kind": "module", "key": "copy" }, "relation": "detail" } },
                { "code": "fromLine", "type": "reference", "label": { "zh-TW": "fromLine" },
                  "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "line" } } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "thing" }, "config": { "refTarget": { "kind": "module", "key": "thing" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "pct", "type": "percent", "label": { "zh-TW": "pct" },
                  "config": { "scale": 2, "defaultChain": [ { "ref": "thing", "field": "thing.pct" } ] } } ] } ] }
        """ : "";
        var copyConversion = withCopy ? """
          "conversions": [
            { "code": "tl-doc-to-copy", "name": { "zh-TW": "單據轉副本" }, "active": true,
              "source": "doc", "target": "copy", "sourceStates": ["open"],
              "header": { "sourceField": "copy.fromDoc", "copy": [] },
              "lines": { "sourceModule": "line", "targetModule": "copy-line", "sourceLineField": "copy-line.fromLine",
                         "quantity": { "from": "line.qty", "to": "copy-line.qty" },
                         "copy": [ { "from": "line.thing", "to": "copy-line.thing" } ] } } ],
        """ : "";
        var tolerance = withTolerance ? ", \"toleranceField\": \"pct\"" : "";
        var chain = withTolerance ? $$""", "defaultChain": [ { "ref": "$parent.party", "field": "party.pct" }, { "ref": "thing", "field": "thing.pct" } ]""" : "";
        return $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Owner}}", "version": "{{version}}", "name": { "zh-TW": "容許比例（測試）" } },
          "groups": [],
          "modules": [
            { "code": "party", "key": "{{Party}}", "name": { "zh-TW": "對象" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "pct", "type": "percent", "label": { "zh-TW": "pct" }, "config": { "scale": 2 } } ] } ] },
            { "code": "thing", "key": "{{Thing}}", "name": { "zh-TW": "物品" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "pct", "type": "percent", "label": { "zh-TW": "pct" }, "config": { "scale": 2 } } ] } ] },
            { "code": "doc", "key": "{{Doc}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "party", "type": "reference", "label": { "zh-TW": "party" }, "config": { "refTarget": { "kind": "module", "key": "party" } } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "open", "label": { "zh-TW": "進行中" }, "color": null },
                               { "code": "done", "label": { "zh-TW": "已結案" }, "color": null } ],
                  "config": { "defaultValue": "opt_open", "required": true } } ] } ] },
            { "code": "line", "key": "{{Line}}", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" },
                  "config": { "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "thing" }, "config": { "refTarget": { "kind": "module", "key": "thing" } } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3{{tolerance}} } },
                { "code": "pct", "type": "percent", "label": { "zh-TW": "pct" }, "config": { "scale": 2{{chain}} } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "done", "type": "decimal", "label": { "zh-TW": "done" },
                  "config": { "scale": 3, "readOnly": true, "showInList": true,
                    "traceTotal": { "manual": "baseline", "max": { "field": "qty" }, "accepts": [ { "app": "{{Partner}}", "integration": "{{Integration}}" } ] } } } ] } ] }{{copyModules}}
          ],
          {{copyConversion}}
          "workflows": [ { "module": "doc", "statusField": "status", "initial": "open",
            "states": [ { "option": "open" }, { "option": "done", "readOnly": true, "locksDownstream": true } ],
            "transitions": [ { "from": "open", "to": "done", "groups": [] }, { "from": "done", "to": "open", "groups": [] } ] } ]
        }
        """;
    }

    /// <param name="percent">轉換的 lines.tolerancePercent；null 不宣告。</param>
    public static string PartnerPackage(decimal? percent = 0)
    {
        var tolerance = percent is null ? "" : $", \"tolerancePercent\": {percent}";
        return $$"""
        {
          "format": "formwright-app", "formatVersion": 18,
          "manifest": { "id": "{{Partner}}", "version": "1.0.0", "name": { "zh-TW": "容許比例出單（測試）" } },
          "groups": [],
          "integrations": [ { "code": "{{Integration}}", "name": { "zh-TW": "單據出單" },
            "with": [ { "id": "{{Owner}}", "modules": ["party", "thing", "doc", "line"] } ],
            "fields": [
              { "module": "out", "block": "main", "code": "doc", "type": "reference", "label": { "zh-TW": "doc" },
                "config": { "readOnly": true, "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "doc" } } },
              { "module": "out-line", "block": "main", "code": "docLine", "type": "reference", "label": { "zh-TW": "docLine" },
                "config": { "readOnly": true, "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "line" } } },
              { "module": "out-line", "block": "main", "code": "thing", "type": "reference", "label": { "zh-TW": "thing" },
                "config": { "refTarget": { "kind": "module", "app": "{{Owner}}", "key": "thing" } } } ],
            "traceTotals": [ { "target": "{{Owner}}/line.done", "module": "out-line", "trace": "out-line.docLine", "sum": "out-line.qty", "states": ["posted"] } ],
            "conversions": [
              { "code": "{{Conversion}}", "name": { "zh-TW": "單據轉出單" }, "active": true,
                "source": "{{Owner}}/doc", "target": "out", "sourceStates": ["open"],
                "header": { "sourceField": "out.doc", "copy": [ { "from": "{{Owner}}/doc.no", "to": "out.no" } ] },
                "lines": { "sourceModule": "{{Owner}}/line", "targetModule": "out-line", "sourceLineField": "out-line.docLine",
                           "quantity": { "from": "{{Owner}}/line.qty", "to": "out-line.qty" },
                           "copy": [ { "from": "{{Owner}}/line.thing", "to": "out-line.thing" } ]{{tolerance}}, "fulfills": "{{Owner}}/line.done" } } ] } ],
          "modules": [
            { "code": "out", "key": "{{Out}}", "name": { "zh-TW": "出單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null },
                               { "code": "void", "label": { "zh-TW": "作廢" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "out-line", "key": "{{OutLine}}", "name": { "zh-TW": "出單明細" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "out", "type": "reference", "label": { "zh-TW": "out" },
                  "config": { "refTarget": { "kind": "module", "key": "out" }, "relation": "detail" } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 3 } },
                { "code": "note", "type": "text", "label": { "zh-TW": "note" }, "config": {} },
                { "code": "pct", "type": "percent", "label": { "zh-TW": "pct" }, "config": { "scale": 2 } } ] } ] }
          ],
          "workflows": [ { "module": "out", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "posted" }, { "option": "void", "readOnly": true, "cancelled": true } ],
            "transitions": [ { "from": "draft", "to": "posted", "groups": [] }, { "from": "posted", "to": "draft", "groups": [] },
                             { "from": "draft", "to": "void", "groups": [] }, { "from": "posted", "to": "void", "groups": [] } ] } ]
        }
        """;
    }
}
