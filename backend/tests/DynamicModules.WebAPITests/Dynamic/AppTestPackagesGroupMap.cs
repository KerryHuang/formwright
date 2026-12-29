namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 群組對應測試用的虛構套件 gm（需要測試主檔 bp）：staff 有模組權限、欄位例外（成本隱藏、備註唯讀）、選項範圍、對主檔的貢獻與基本欄位收緊；
/// boss 是簽核人，開啟時略過就由備援頂替。gm-extra 給「已刪的模組」用。
/// </summary>
internal static class AppTestPackagesGroupMap
{
    private const string Work = """{ "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false }""";
    private const string ReadEdit = """{ "read": true, "add": false, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false }""";
    private const string All = """{ "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": true }""";

    public static readonly string Gm = $$"""
        {
          "format": "formwright-app", "formatVersion": 8,
          "manifest": { "id": "gm", "version": "1.0.0", "name": { "zh-TW": "對應測試" },
            "requires": { "masters": [ { "id": "bp", "modules": ["partner"] } ] } },
          "groups": [ { "code": "staff", "name": { "zh-TW": "承辦" } }, { "code": "boss", "name": { "zh-TW": "主管" } } ],
          "modules": [
            { "code": "doc", "key": "gm-doc", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "cost", "type": "decimal", "label": { "zh-TW": "成本" }, "config": { "scale": 0 } },
                { "code": "memo", "type": "text", "label": { "zh-TW": "備註" }, "config": {} },
                { "code": "level", "type": "enum", "label": { "zh-TW": "等級" }, "config": {},
                  "options": [ { "code": "vip", "label": { "zh-TW": "重要" } }, { "code": "normal", "label": { "zh-TW": "一般" } } ] },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "done", "label": { "zh-TW": "完成" } } ] }
              ] } ],
              "permissions": [ { "group": "staff", "scope": "all", "privileges": {{Work}} }, { "group": "boss", "scope": "all", "privileges": {{All}} } ] },
            { "code": "extra", "key": "gm-extra", "name": { "zh-TW": "附件單" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } } ] } ],
              "permissions": [ { "group": "staff", "scope": "own", "privileges": {{Work}} } ] }
          ],
          "fieldAccess": [ { "field": "doc.cost", "group": "staff", "access": "hidden" }, { "field": "doc.memo", "group": "staff", "access": "readOnly" } ],
          "optionScopes": [ { "option": "doc.vip", "groups": ["staff"] }, { "option": "doc.normal", "groups": ["staff"] } ],
          "workflows": [
            { "module": "doc", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "done", "readOnly": true } ],
              "transitions": [ { "from": "draft", "to": "done", "groups": [], "approval": { "required": true, "noMatch": "direct" } },
                               { "from": "done", "to": "draft", "groups": [] } ] } ],
          "approvalFlows": [
            { "code": "gm-doc-ok", "name": { "zh-TW": "單據核准" }, "active": true, "module": "doc", "to": "done", "priority": 1, "shape": "sequence",
              "stages": [ { "code": "lead", "name": { "zh-TW": "主管" }, "approvers": { "source": "group", "groups": ["boss"] }, "mode": "any" } ] } ],
          "contributions": [ {
            "master": "bp", "module": "partner",
            "block": { "code": "gm", "name": { "zh-TW": "對應測試" } },
            "fields": [ { "code": "grade", "type": "text", "label": { "zh-TW": "評等" }, "config": {} } ],
            "permissions": [ { "group": "staff", "scope": "all", "privileges": {{ReadEdit}} } ],
            "fieldAccess": [ { "field": "bp/partner.phone", "group": "staff", "access": "hidden" } ]
          } ]
        }
        """;
}
