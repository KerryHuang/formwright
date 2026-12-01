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

    /// <summary>
    /// 夥伴：來源單 p-doc（單號、狀態）與明細 p-doc-line（品名、數量）。<paramref name="withItem"/> 時明細多一個品項參照 product
    /// （內建品項主檔 item，manifest 列 requires.masters），給主檔符號的明細條件用。
    /// </summary>
    public static string PartnerPackage(string version = "1.0.0", bool withItem = false) => $$"""
        {
          "format": "formwright-app", "formatVersion": 13,
          "manifest": { "id": "{{Partner}}", "version": "{{version}}", "name": { "zh-TW": "整合轉換夥伴（測試）" }{{(withItem ? RequiresItem : "")}} },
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
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } }{{(withItem ? ProductField : "")}} ] } ] }
          ],
          "workflows": [ { "module": "p-doc", "statusField": "status", "initial": "open",
            "states": [ { "option": "open" }, { "option": "closed", "readOnly": true } ],
            "transitions": [ { "from": "open", "to": "closed", "groups": [] } ] } ]
        }
        """;

    private const string RequiresItem = """, "requires": { "masters": [ { "id": "item", "modules": ["item"] } ] }""";

    private const string ProductField = """
        ,
                { "code": "product", "type": "reference", "label": { "zh-TW": "product" },
                  "config": { "refTarget": { "kind": "module", "app": "item", "key": "item" } } }
        """;

    /// <summary>整合欄位：表頭追溯 t-doc.fromP（指向夥伴 p-doc）、明細追溯 t-doc-line.fromLine（lineTrace，指向夥伴 p-doc-line）。</summary>
    public const string Fields = $$"""
        [ { "module": "t-doc", "block": "main", "code": "fromP", "type": "reference", "label": { "zh-TW": "fromP" },
            "config": { "readOnly": true, "showInList": true, "refTarget": { "kind": "module", "app": "{{Partner}}", "key": "p-doc" } } },
          { "module": "t-doc-line", "block": "main", "code": "fromLine", "type": "reference", "label": { "zh-TW": "fromLine" },
            "config": { "readOnly": true, "showInList": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Partner}}", "key": "p-doc-line" } } } ]
        """;

    /// <summary>整合欄位再加一個明細追溯欄位 t-doc-line.fromLine2（換追溯欄位的升級用）。</summary>
    public static readonly string FieldsWithSecondTrace = Fields.TrimEnd()[..^1] + $$"""
          , { "module": "t-doc-line", "block": "main", "code": "fromLine2", "type": "reference", "label": { "zh-TW": "fromLine2" },
            "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "app": "{{Partner}}", "key": "p-doc-line" } } } ]
        """;

    /// <summary>
    /// 整合轉換 t-p-to-doc；各參數原樣放進 JSON，供反例替換。<paramref name="headerSet"/> 是 header.set 的 JSON 陣列、
    /// <paramref name="linesWhere"/> 是 lines.where 物件（null＝不寫）。
    /// </summary>
    public static string ConversionJson(
        string code = Conversion, string source = $"{Partner}/p-doc", string target = "t-doc", string sourceStates = "[\"open\"]",
        string sourceField = "t-doc.fromP", string headerCopyFrom = $"{Partner}/p-doc.memo", string sourceLineField = "t-doc-line.fromLine",
        bool active = true, string? headerSet = null, string? linesWhere = null) => $$"""
        { "code": "{{code}}", "name": { "zh-TW": "來源單轉目標單" }, "active": {{(active ? "true" : "false")}},
          "source": "{{source}}", "target": "{{target}}", "sourceStates": {{sourceStates}},
          "header": { "sourceField": "{{sourceField}}", "copy": [ { "from": "{{headerCopyFrom}}", "to": "t-doc.memo" } ]{{(headerSet is null ? "" : $", \"set\": {headerSet}")}} },
          "lines": { "sourceModule": "{{Partner}}/p-doc-line", "targetModule": "t-doc-line", "sourceLineField": "{{sourceLineField}}",
                     "quantity": { "from": "{{Partner}}/p-doc-line.qty", "to": "t-doc-line.qty" },
                     "copy": [ { "from": "{{Partner}}/p-doc-line.item", "to": "t-doc-line.item" } ]{{(linesWhere is null ? "" : $", \"where\": {linesWhere}")}} } }
        """;

    public const string TNote = "tow-note";

    /// <summary>擁有者多一張單據 t-note（唯讀參照 fromDoc → t-doc）：給兩端都是擁有者模組的一般轉換用（#198）。</summary>
    private const string NoteModule = $$"""
        ,
                { "code": "t-note", "key": "{{TNote}}", "name": { "zh-TW": "附註單" }, "kind": "standalone", "titleField": "no",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": {} },
                    { "code": "fromDoc", "type": "reference", "label": { "zh-TW": "fromDoc" },
                      "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "t-doc" } } } ] } ] }
        """;

    /// <summary>
    /// 擁有者：目標單 t-doc（單號、備註、類別 kind：a／b）與明細 t-doc-line（品名、數量）；整合 fromPartner。
    /// <paramref name="conversions"/> 是 integrations[0].conversions 的 JSON 陣列（null＝只有 t-p-to-doc），
    /// <paramref name="ownConversions"/> 是一般 conversions 段（null＝省略）；<paramref name="onPartnerClosed"/> 是整合的 onPartnerClosed（null＝省略，預設 skip），<paramref name="withNote"/> 時多一張 t-note，<paramref name="requiresItem"/> 時 manifest 列 requires.masters 的品項主檔。
    /// </summary>
    public static string OwnerPackage(
        int formatVersion = 13, string? conversions = null, string fields = Fields, string? ownConversions = null, string version = "1.0.0",
        string? onPartnerClosed = null, bool withNote = false, bool requiresItem = false)
    {
        var note = withNote ? NoteModule : "";
        conversions ??= $"[ {ConversionJson()} ]";
        var own = ownConversions is null ? "" : $$""", "conversions": {{ownConversions}}""";
        return $$"""
            {
              "format": "formwright-app", "formatVersion": {{formatVersion}},
              "manifest": { "id": "{{Owner}}", "version": "{{version}}", "name": { "zh-TW": "整合轉換擁有者（測試）" }{{(requiresItem ? RequiresItem : "")}} },
              "groups": [],
              "integrations": [ { "code": "{{Integration}}", "name": { "zh-TW": "夥伴單據轉入" },{{(onPartnerClosed is null ? "" : $" \"onPartnerClosed\": \"{onPartnerClosed}\",")}}
                "with": [ { "id": "{{Partner}}", "modules": ["p-doc", "p-doc-line"] } ],
                "fields": {{fields}},
                "conversions": {{conversions}} } ],
              "modules": [
                { "code": "t-doc", "key": "{{TDoc}}", "name": { "zh-TW": "目標單" }, "kind": "standalone", "titleField": "no",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "no", "type": "autonumber", "label": { "zh-TW": "no" }, "config": { "format": "T-{000}" } },
                    { "code": "memo", "type": "text", "label": { "zh-TW": "memo" }, "config": {} },
                    { "code": "kind", "type": "enum", "label": { "zh-TW": "kind" },
                      "options": [ { "code": "a", "label": { "zh-TW": "甲類" }, "color": null }, { "code": "b", "label": { "zh-TW": "乙類" }, "color": null } ],
                      "config": {} } ] } ] },
                { "code": "t-doc-line", "key": "{{TDocLine}}", "name": { "zh-TW": "目標明細" }, "kind": "standalone", "titleField": "item",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" },
                      "config": { "refTarget": { "kind": "module", "key": "t-doc" }, "relation": "detail" } },
                    { "code": "item", "type": "text", "label": { "zh-TW": "item" }, "config": {} },
                    { "code": "qty", "type": "decimal", "label": { "zh-TW": "qty" }, "config": { "scale": 2 } } ] } ] }{{note}}
              ]{{own}}
            }
            """;
    }
}
