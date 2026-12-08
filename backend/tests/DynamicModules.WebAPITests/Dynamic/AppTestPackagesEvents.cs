using System.Text.Json.Nodes;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 帶事件、檢查、分錄的整合（pb3 設計 TD-02）測試套件：虛構的夥伴 test-stock（倉別 s-bin、異動 s-move，異動是分錄、
/// 依品名＋倉別加總不得為負）與擁有者 test-shipper（單據 t-ship：草稿 → 已過帳 → 已取消）；擁有者的整合 toStock
/// 加一個整合欄位 t-ship.stockBin，過帳時在夥伴建一筆異動、取消時沖銷，另有整合內檢查「已過帳必須有品名」。
/// id 都不是內建的，不放進 backend/apps/。各段可以替換，供升級案例造舊版。
/// </summary>
internal static class AppTestPackagesEvents
{
    public const string Stock = "test-stock", Shipper = "test-shipper", Integration = "toStock";
    public const string Post = "tsh-post", Undo = "tsh-post-undo", ItemCheck = "tsh-item-required", Legacy = "tsh-post-legacy";
    public const string Mixed = "tsh-void-mixed", IntegrationNameEn = "Post documents to moves";
    public const string Ship = "tsh-ship", Bin = "tst-bin", Move = "tst-move";

    /// <summary>整合名稱（入口守衛的 409 訊息帶這個名稱）。</summary>
    public const string IntegrationName = "單據過帳到異動";

    /// <summary>夥伴檢查的訊息。</summary>
    public const string NotEnough = "餘額不足，不能扣減";

    public const string ItemCheckMessage = "整合啟用中，已過帳的單據必須有品名";

    /// <summary>
    /// 夥伴：倉別 s-bin（名稱）與異動 s-move（品名、倉別、數量 3 位小數、類別、日期、單號、沖銷）。
    /// <paramref name="itemRequired"/> 為 false 時異動的品名不必填（驗整合自己的檢查是第二道防線）。
    /// </summary>
    public static string StockPackage(string version = "1.0.0", bool itemRequired = true) => $$"""
        {
          "format": "formwright-app", "formatVersion": 13,
          "manifest": { "id": "{{Stock}}", "version": "{{version}}", "name": { "zh-TW": "整合事件夥伴（測試）" } },
          "groups": [],
          "modules": [
            { "code": "s-bin", "key": "{{Bin}}", "name": { "zh-TW": "倉別" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "s-move", "key": "{{Move}}", "name": { "zh-TW": "異動" }, "kind": "standalone", "titleField": "docNo",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "item", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": {{(itemRequired ? "true" : "false")}}, "isFilterable": true } },
                { "code": "bin", "type": "reference", "label": { "zh-TW": "倉別" },
                  "config": { "refTarget": { "kind": "module", "key": "s-bin" }, "required": true, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true } },
                { "code": "kind", "type": "enum", "label": { "zh-TW": "類別" },
                  "options": [ { "code": "in", "label": { "zh-TW": "增加" }, "color": null }, { "code": "out", "label": { "zh-TW": "減少" }, "color": null } ],
                  "config": { "required": true } },
                { "code": "moveDate", "type": "date", "label": { "zh-TW": "日期" }, "config": {} },
                { "code": "docNo", "type": "text", "label": { "zh-TW": "單號" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "s-move" } } } ] } ] }
          ],
          "checks": [ { "code": "tst-nonneg", "name": { "zh-TW": "加總不得為負" }, "active": true, "module": "s-move",
            "groupBy": ["s-move.item", "s-move.bin"], "function": "sum", "field": "s-move.qty", "where": null,
            "assert": { "op": "gte", "limit": { "const": 0 } }, "message": { "zh-TW": "{{NotEnough}}" } } ],
          "ledgers": [ { "module": "s-move", "reversalField": "s-move.reverses", "negate": ["s-move.qty"], "swap": [] } ]
        }
        """;

    private const string PostEvent = $$"""
        { "code": "{{Post}}", "name": { "zh-TW": "過帳建異動" }, "active": true, "source": "t-ship",
          "trigger": { "on": "transition", "from": ["draft"], "to": "shipped" }, "when": null,
          "effects": [ { "code": "post", "kind": "create", "target": "{{Stock}}/s-move",
            "set": [ { "to": "{{Stock}}/s-move.item", "from": { "side": "header", "field": "t-ship.item" } },
                     { "to": "{{Stock}}/s-move.bin", "from": { "side": "header", "field": "t-ship.stockBin" } },
                     { "to": "{{Stock}}/s-move.qty", "formula": { "side": "header", "expr": "-{t-ship.qty}" } },
                     { "to": "{{Stock}}/s-move.kind", "const": "opt_out" },
                     { "to": "{{Stock}}/s-move.moveDate", "const": "today" },
                     { "to": "{{Stock}}/s-move.docNo", "from": { "side": "header", "field": "t-ship.no" } } ] } ] }
        """;

    private static string UndoEvent(string code) => $$"""
        { "code": "{{code}}", "name": { "zh-TW": "取消沖銷" }, "active": true, "source": "t-ship",
          "trigger": { "on": "transition", "from": ["shipped"], "to": "cancelled" }, "when": null,
          "effects": [ { "code": "undo", "kind": "reverse", "target": "{{Stock}}/s-move", "ofEvent": "{{Post}}", "ofEffect": "post" } ] }
        """;

    /// <summary>
    /// 格式 20、宣告 blockWhenSet（倉別）的版本，多一個混合事件：草稿作廢時沖銷過帳異動（沒過帳過就沒得沖）並另建一筆異動。
    /// </summary>
    public static string ShipperPackageWithMixedEvent(string? onPartnerClosed = null)
    {
        var package = JsonNode.Parse(ShipperPackage(onPartnerClosed: onPartnerClosed))!;
        package["formatVersion"] = 20;
        var integration = package["integrations"]![0]!;
        integration["name"]!["en-US"] = IntegrationNameEn;
        integration["blockWhenSet"] = new JsonArray("t-ship.stockBin");
        var events = integration["events"]!.AsArray();
        var mixed = JsonNode.Parse(PostEvent)!;
        mixed["code"] = Mixed;
        mixed["trigger"]!["to"] = "cancelled";
        var create = mixed["effects"]![0]!.DeepClone();
        create["code"] = "fee";
        mixed["effects"] = new JsonArray(JsonNode.Parse(UndoEvent(Mixed))!["effects"]![0]!.DeepClone(), create);
        events.Add(mixed);
        return package.ToJsonString();
    }

    private static string ItemCheckJson(string message) => $$"""
        { "code": "{{ItemCheck}}", "name": { "zh-TW": "已過帳必須有品名" }, "active": true, "module": "t-ship",
          "groupBy": ["t-ship.no"], "function": "count", "field": null,
          "where": { "all": [ { "field": "t-ship.status", "op": "eq", "value": "opt_shipped" }, { "field": "t-ship.item", "op": "isEmpty" } ] },
          "assert": { "op": "lte", "limit": { "const": 0 } }, "message": { "zh-TW": "{{message}}" } }
        """;

    /// <summary>
    /// 擁有者：單據 t-ship（單號、品名、數量 3 位小數、狀態）與整合 toStock。升級案例造舊版用的參數：
    /// <paramref name="checkMessage"/> 換整合內檢查的訊息、<paramref name="dropCheck"/> 不宣告檢查、<paramref name="dropUndo"/> 不宣告沖銷事件、
    /// <paramref name="legacyEvent"/> 多宣告一個沖銷事件 tsh-post-legacy。
    /// </summary>
    public static string ShipperPackage(
        string version = "1.0.0", string? onPartnerClosed = null, string checkMessage = ItemCheckMessage, bool dropCheck = false,
        bool dropUndo = false, bool legacyEvent = false)
    {
        var events = new List<string> { PostEvent };
        if (!dropUndo) events.Add(UndoEvent(Undo));
        if (legacyEvent) events.Add(UndoEvent(Legacy));
        var checks = dropCheck ? "" : ItemCheckJson(checkMessage);
        return $$"""
            {
              "format": "formwright-app", "formatVersion": 13,
              "manifest": { "id": "{{Shipper}}", "version": "{{version}}", "name": { "zh-TW": "整合事件擁有者（測試）" } },
              "groups": [],
              "integrations": [ { "code": "{{Integration}}", "name": { "zh-TW": "{{IntegrationName}}" }, "onPartnerClosed": "{{onPartnerClosed ?? "skip"}}",
                "with": [ { "id": "{{Stock}}", "modules": ["s-bin", "s-move"] } ],
                "fields": [ { "module": "t-ship", "block": "main", "code": "stockBin", "type": "reference", "label": { "zh-TW": "倉別" },
                  "config": { "refTarget": { "kind": "module", "app": "{{Stock}}", "key": "s-bin" } } } ],
                "events": [ {{string.Join(", ", events)}} ],
                "checks": [ {{checks}} ] } ],
              "modules": [
                { "code": "t-ship", "key": "{{Ship}}", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "no", "type": "autonumber", "label": { "zh-TW": "單號" }, "config": { "format": "TS-{0000}" } },
                    { "code": "item", "type": "text", "label": { "zh-TW": "品名" }, "config": {} },
                    { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true } },
                    { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                      "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                                   { "code": "shipped", "label": { "zh-TW": "已過帳" }, "color": null },
                                   { "code": "cancelled", "label": { "zh-TW": "已取消" }, "color": null } ],
                      "config": { "defaultValue": "opt_draft", "required": true } } ] } ] }
              ],
              "workflows": [ { "module": "t-ship", "statusField": "status", "initial": "draft",
                "states": [ { "option": "draft" }, { "option": "shipped", "readOnly": true }, { "option": "cancelled", "readOnly": true, "cancelled": true } ],
                "transitions": [ { "from": "draft", "to": "shipped", "groups": [] }, { "from": "shipped", "to": "cancelled", "groups": [] },
                                 { "from": "draft", "to": "cancelled", "groups": [] } ] } ]
            }
            """;
    }
}
