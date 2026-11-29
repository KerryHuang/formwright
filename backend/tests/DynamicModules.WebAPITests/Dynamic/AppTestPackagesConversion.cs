namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整合轉換（pb1 設計 D-03、D-14～D-16、TD-02）的測試套件：虛構的夥伴 test-partner（來源單 p-doc、明細 p-doc-line，狀態 open／closed）
/// 與擁有者 test-owner（目標單 t-doc、明細 t-doc-line）；擁有者的整合 fromPartner 新增兩個追溯欄位並宣告轉換 t-p-to-doc。
/// id 都不是內建的，不放進 backend/apps/。各段 JSON 可以替換，供反例使用。
/// </summary>
internal static class AppTestPackagesConversion
{
    public const string Partner = "test-partner", Owner = "test-owner", Integration = "fromPartner", Conversion = "t-p-to-doc";
    public const string PDoc = "tpa-doc", PDocLine = "tpa-doc-line", TDoc = "tow-doc", TDocLine = "tow-doc-line";

    /// <summary>夥伴：來源單 p-doc（單號、狀態）與明細 p-doc-line（品名、數量）。</summary>
    public static string PartnerPackage(string version = "1.0.0") => $$"""
        {
          "format": "formwright-app", "formatVersion": 13,
          "manifest": { "id": "{{Partner}}", "version": "{{version}}", "name": { "zh-TW": "整合轉換夥伴（測試）" } },
          "groups": [],
          "modules": [
            { "code": "p-doc", "key": "{{PDoc}}", "name": { "zh-TW": "來源單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "memo", "type": "text", "label": { "zh-TW": "memo" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "open", "label": { "zh-TW": "開立" }, "color": null },
                               { "code": "closed", "label": { "zh-TW": "結案" }, "color": null } ],
                  "config": { "defaultValue": "opt_open", "required": true } } ] } ] },
            { "code": "p-doc-line", "key": "{{PDocLine}}", "name": { "zh-TW": "來源明細" }, "kind": "standalone", "titleField": "item",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" },
                  "config": { "refTarget": { "kind": "module", "key": "p-doc" }, "relation": "detail" } },
                { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": { "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } } ] } ] }
          ],
          "workflows": [ { "module": "p-doc", "statusField": "status", "initial": "open",
            "states": [ { "option": "open" }, { "option": "closed", "readOnly": true } ],
            "transitions": [ { "from": "open", "to": "closed", "groups": [] } ] } ]
        }
        """;

    /// <summary>整合欄位：表頭追溯 t-doc.fromP（指向夥伴 p-doc）、明細追溯 t-doc-line.fromLine（lineTrace，指向夥伴 p-doc-line）。</summary>
    public const string Fields = $$"""
        [ { "module": "t-doc", "block": "main", "code": "fromP", "type": "reference", "label": { "zh-TW": "fromP" },
            "config": { "readOnly": true, "showInList": true, "refTarget": { "kind": "module", "app": "{{Partner}}", "key": "p-doc" } } },
          { "module": "t-doc-line", "block": "main", "code": "fromLine", "type": "reference", "label": { "zh-TW": "fromLine" },
            "config": { "readOnly": true, "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Partner}}", "key": "p-doc-line" } } } ]
        """;

    /// <summary>整合轉換 t-p-to-doc；各參數原樣放進 JSON，供反例替換。</summary>
    public static string ConversionJson(
        string code = Conversion, string source = $"{Partner}/p-doc", string target = "t-doc", string sourceStates = "[\"open\"]",
        string sourceField = "t-doc.fromP", string headerCopyFrom = $"{Partner}/p-doc.memo", string sourceLineField = "t-doc-line.fromLine",
        bool active = true) => $$"""
        { "code": "{{code}}", "name": { "zh-TW": "來源單轉目標單" }, "active": {{(active ? "true" : "false")}},
          "source": "{{source}}", "target": "{{target}}", "sourceStates": {{sourceStates}},
          "header": { "sourceField": "{{sourceField}}", "copy": [ { "from": "{{headerCopyFrom}}", "to": "t-doc.memo" } ] },
          "lines": { "sourceModule": "{{Partner}}/p-doc-line", "targetModule": "t-doc-line", "sourceLineField": "{{sourceLineField}}",
                     "quantity": { "from": "{{Partner}}/p-doc-line.qty", "to": "t-doc-line.qty" },
                     "copy": [ { "from": "{{Partner}}/p-doc-line.item", "to": "t-doc-line.item" } ] } }
        """;

    /// <summary>
    /// 擁有者：目標單 t-doc（單號、備註）與明細 t-doc-line（品名、數量）；整合 fromPartner。
    /// <paramref name="conversions"/> 是 integrations[0].conversions 的 JSON 陣列（null＝只有 t-p-to-doc），
    /// <paramref name="ownConversions"/> 是一般 conversions 段（null＝省略）。
    /// </summary>
    public static string OwnerPackage(
        int formatVersion = 13, string? conversions = null, string fields = Fields, string? ownConversions = null, string version = "1.0.0")
    {
        conversions ??= $"[ {ConversionJson()} ]";
        var own = ownConversions is null ? "" : $$""", "conversions": {{ownConversions}}""";
        return $$"""
            {
              "format": "formwright-app", "formatVersion": {{formatVersion}},
              "manifest": { "id": "{{Owner}}", "version": "{{version}}", "name": { "zh-TW": "整合轉換擁有者（測試）" } },
              "groups": [],
              "integrations": [ { "code": "{{Integration}}", "name": { "zh-TW": "夥伴單據轉入" },
                "with": [ { "id": "{{Partner}}", "modules": ["p-doc", "p-doc-line"] } ],
                "fields": {{fields}},
                "conversions": {{conversions}} } ],
              "modules": [
                { "code": "t-doc", "key": "{{TDoc}}", "name": { "zh-TW": "目標單" }, "kind": "standalone", "titleField": "no",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "no", "type": "autonumber", "label": { "zh-TW": "no" }, "config": { "format": "T-{000}" } },
                    { "code": "memo", "type": "text", "label": { "zh-TW": "memo" }, "config": {} } ] } ] },
                { "code": "t-doc-line", "key": "{{TDocLine}}", "name": { "zh-TW": "目標明細" }, "kind": "standalone", "titleField": "item",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" },
                      "config": { "refTarget": { "kind": "module", "key": "t-doc" }, "relation": "detail" } },
                    { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": {} },
                    { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } } ] } ] }
              ]{{own}}
            }
            """;
    }
}
