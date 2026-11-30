namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 測試專用範本 tpl-asset「資產測試」（pb4 TD-03、PB4-25）：kind template、格式 13、requires.masters 設備主檔，
/// 替設備主檔貢獻區塊「資產」（取得日期、取得成本）；群組只有 asset。積木包至少要有一個模組，另帶一個最小模組「資產異動」。id 不是內建的，不放進 backend/apps/。
/// 驗證範本也能當共用主檔的使用者：開啟時主檔自動開啟、關閉後貢獻欄位凍結、刪除後貢獻的授權移除。
/// </summary>
internal static class AppTestPackagesAsset
{
    public const string Id = "tpl-asset";

    public static string Template(string version = "1.0.0") => $$"""
        {
          "format": "formwright-app", "formatVersion": 13,
          "manifest": {
            "id": "{{Id}}", "kind": "template", "version": "{{version}}", "name": { "zh-TW": "資產測試" },
            "requires": { "apps": [], "entities": [], "masters": [ { "id": "equipment", "modules": ["equipment"] } ] }
          },
          "groups": [ { "code": "asset", "name": { "zh-TW": "資產測試人員" } } ],
          "modules": [
            { "code": "log", "key": "tpl-asset-log", "name": { "zh-TW": "資產異動" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": { "required": true } }
              ] } ],
              "permissions": [ { "group": "asset", "scope": "all",
                "privileges": { "read": true, "add": true, "edit": true, "delete": true, "printExport": false, "pricing": false, "approve": false } } ] }
          ],
          "contributions": [
            {
              "master": "equipment", "module": "equipment",
              "block": { "code": "asset", "name": { "zh-TW": "資產" } },
              "fields": [
                { "code": "acquiredDate", "type": "date", "label": { "zh-TW": "取得日期" }, "config": {} },
                { "code": "acquiredCost", "type": "currency", "label": { "zh-TW": "取得成本" }, "config": { "scale": 0 } }
              ],
              "permissions": [
                { "group": "asset", "scope": "all",
                  "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": true, "approve": false } }
              ],
              "fieldAccess": []
            }
          ]
        }
        """;
}
