using System.Text.Json.Nodes;

namespace DynamicModules.TestSupport;

/// <summary>期間鎖定（s3b1，格式 24）的測試積木包：單據 doc（日期、狀態草稿／過帳）、明細 line、備忘 memo（日期）；群組 closer、鎖定組 tClose。</summary>
public static class PeriodLockTestPackages
{
    public const string Id = "tpl24", DocKey = "tpl24-doc", MemoKey = "tpl24-memo";

    public const string DefaultLocks = """
        [ { "code": "tClose", "name": { "zh-TW": "測試月結" },
            "members": [ { "module": "doc", "dateField": "docDate", "openStates": ["draft"] } ],
            "lockGroups": ["closer"], "unlockGroups": ["closer"] } ]
        """;

    /// <summary>單據 doc（日期、狀態草稿／過帳）、明細 line、備忘 memo（日期）；群組 closer。</summary>
    public static JsonObject Package(int formatVersion = 24, string? locks = DefaultLocks, string version = "1.0.0") => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{Id}}", "version": "{{version}}", "name": { "zh-TW": "期間鎖定套件測試" } },
          "groups": [ { "code": "closer", "name": { "zh-TW": "結帳人員" } } ],
          "modules": [
            { "code": "doc", "key": "{{DocKey}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "docDate", "type": "date", "label": { "zh-TW": "單據日期" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "config": {},
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "posted", "label": { "zh-TW": "過帳" } } ] }
              ] } ],
              "permissions": [] },
            { "code": "line", "key": "tpl24-line", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "doc" }, "config": { "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" } },
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": {} },
                { "code": "due", "type": "date", "label": { "zh-TW": "due" }, "config": {} } ] } ],
              "permissions": [] },
            { "code": "memo", "key": "{{MemoKey}}", "name": { "zh-TW": "備忘" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": {} },
                { "code": "memoDate", "type": "date", "label": { "zh-TW": "日期" }, "config": {} } ] } ],
              "permissions": [] }
          ],
          "workflows": [
            { "module": "doc", "statusField": "status", "initial": "draft",
              "states": [ { "option": "draft" }, { "option": "posted" } ],
              "transitions": [ { "from": "draft", "to": "posted", "groups": [] } ] }
          ]{{(locks is null ? "" : $",\n  \"periodLocks\": {locks}")}}
        }
        """)!.AsObject();
}
