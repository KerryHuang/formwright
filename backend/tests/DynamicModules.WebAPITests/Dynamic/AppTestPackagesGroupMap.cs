namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 群組對應測試用的虛構套件 gm（需要測試主檔 bp）：staff 有模組權限、欄位例外（成本隱藏、備註唯讀）、選項範圍、對主檔的貢獻與基本欄位收緊；
/// boss 是簽核人，開啟時略過就由備援頂替。gm-extra 給「已刪的模組」與「範圍無法比較」（套件給同群組）用。
/// </summary>
internal static class AppTestPackagesGroupMap
{
    private const string Work = """{ "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false }""";
    private const string ReadEdit = """{ "read": true, "add": false, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false }""";
    private const string All = """{ "read": true, "add": true, "edit": true, "delete": true, "printExport": true, "pricing": true, "approve": true }""";

    /// <summary>gm 多一個金額欄位；套件沒給 staff 價格權限，看不到。</summary>
    public static readonly string GmPriced = Gm.Replace("""{ "code": "memo", "type": "text",""",
        """{ "code": "amount", "type": "currency", "label": { "zh-TW": "金額" }, "config": { "scale": 0 } }, { "code": "memo", "type": "text",""", StringComparison.Ordinal);

    /// <summary>gm 多三個沒有人能手填的欄位（自動編號、公式、設定成唯讀），套件都對 staff 宣告唯讀。</summary>
    public static readonly string GmComputed = Gm.Replace("""{ "code": "memo", "type": "text",""",
            """
            { "code": "no", "type": "autonumber", "label": { "zh-TW": "流水號" }, "config": { "format": "GM-{0000}" } },
            { "code": "qty", "type": "integer", "label": { "zh-TW": "數量" }, "config": {} },
            { "code": "twice", "type": "formula", "label": { "zh-TW": "兩倍" }, "config": { "formula": "{qty} * 2", "resultType": "number" } },
            { "code": "stamp", "type": "text", "label": { "zh-TW": "系統註記" }, "config": { "readOnly": true } },
            { "code": "memo", "type": "text",
            """, StringComparison.Ordinal)
        .Replace("""{ "field": "doc.memo", "group": "staff", "access": "readOnly" }""",
            """
            { "field": "doc.memo", "group": "staff", "access": "readOnly" }, { "field": "doc.no", "group": "staff", "access": "readOnly" },
            { "field": "doc.twice", "group": "staff", "access": "readOnly" }, { "field": "doc.stamp", "group": "staff", "access": "readOnly" }
            """, StringComparison.Ordinal);

    /// <summary>主檔 bp 多一個金額欄位（信用額度）。</summary>
    public static readonly string BpPriced = SharedMasterPackages.Bp.Replace("""{ "code": "headcount",""",
        """{ "code": "credit", "type": "currency", "label": { "zh-TW": "信用額度" }, "config": { "scale": 0 } }, { "code": "headcount",""", StringComparison.Ordinal);

    /// <summary>主檔 bp 多一個可擴充的明細（據點），權限沿用往來對象。</summary>
    public static string BpWithDetail
    {
        get
        {
            var p = System.Text.Json.Nodes.JsonNode.Parse(SharedMasterPackages.Bp)!;
            p["modules"]!.AsArray().Add(System.Text.Json.Nodes.JsonNode.Parse("""
                { "code": "site", "key": "master-bp-site", "name": { "zh-TW": "據點" }, "kind": "standalone", "titleField": "name", "extensible": true,
                  "blocks": [ { "code": "main", "label": { "zh-TW": "據點" }, "fields": [
                    { "code": "partner", "type": "reference", "label": { "zh-TW": "往來對象" },
                      "config": { "required": true, "onDelete": "cascade", "relation": "detail", "refTarget": { "kind": "module", "key": "partner" } } },
                    { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] }
                """));
            return p.ToJsonString();
        }
    }

    /// <summary>gm 改成把欄位貢獻到主檔的明細（據點），權限（讀、改）也宣告在那個明細上；沒有貢獻表頭。</summary>
    public static string GmOnDetail(string scope)
    {
        var p = System.Text.Json.Nodes.JsonNode.Parse(Gm)!;
        p["manifest"]!["requires"]!["masters"]![0]!["modules"] = new System.Text.Json.Nodes.JsonArray("partner", "site");
        var c = p["contributions"]![0]!;
        c["module"] = "site";
        c["permissions"]![0]!["scope"] = scope;
        c["fieldAccess"] = new System.Text.Json.Nodes.JsonArray();
        return p.ToJsonString();
    }

    /// <summary>gm-extra 對 staff 宣告兩列、範圍不同：讀取只到本人，修改是全部。同一群組兩列在匯入時不擋，開啟時略過 staff 就不會走到權限存檔的重複檢查。</summary>
    public static string GmTwoRows
    {
        get
        {
            var p = System.Text.Json.Nodes.JsonNode.Parse(Gm)!;
            p["modules"]![1]!["permissions"] = System.Text.Json.Nodes.JsonNode.Parse($$"""
                [ { "group": "staff", "scope": "own", "privileges": {{Row("read")}} }, { "group": "staff", "scope": "all", "privileges": {{Row("edit")}} } ]
                """);
            return p.ToJsonString();
            static string Row(string on) => "{ " + string.Join(", ", new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }
                .Select(a => $"\"{a}\": {(a == on ? "true" : "false")}")) + " }";
        }
    }

    /// <summary>gm 的簽核改成流程圖：boss 是主管關卡的簽核人，也是指定關卡的候選、備援與知會對象，四種頂替都有。</summary>
    public static string GmGraph
    {
        get
        {
            var p = System.Text.Json.Nodes.JsonNode.Parse(Gm)!;
            p["formatVersion"] = 9;
            p["approvalFlows"] = System.Text.Json.Nodes.JsonNode.Parse("""
                [ { "code": "gm-doc-ok", "name": { "zh-TW": "單據核准" }, "active": true, "module": "doc", "to": "done", "priority": 1, "shape": "graph",
                    "fallbackApprovers": { "source": "group", "groups": ["boss"] },
                    "nodes": [
                      { "id": "start", "kind": "start" },
                      { "id": "lead", "kind": "approval", "name": { "zh-TW": "主管" }, "approvers": { "source": "group", "groups": ["boss"] }, "mode": "any" },
                      { "id": "pick", "kind": "approval", "name": { "zh-TW": "指定" },
                        "approvers": { "source": "initiatorPick", "candidateGroups": ["boss"], "min": 1, "max": 1 }, "mode": "any" },
                      { "id": "tell", "kind": "notify", "name": { "zh-TW": "知會" }, "recipients": [ { "kind": "group", "groups": ["boss"] }, { "kind": "initiator" } ],
                        "template": { "title": { "zh-TW": "{title}" } } },
                      { "id": "only", "kind": "notify", "name": { "zh-TW": "只知會主管" }, "recipients": [ { "kind": "group", "groups": ["boss"] } ],
                        "template": { "title": { "zh-TW": "{title}" } } },
                      { "id": "end", "kind": "end" } ],
                    "edges": [ { "id": "e1", "from": "start", "to": "lead" }, { "id": "e2", "from": "lead", "to": "pick" }, { "id": "e3", "from": "pick", "to": "tell" },
                               { "id": "e4", "from": "tell", "to": "only" }, { "id": "e5", "from": "only", "to": "end" } ] } ]
                """);
            return p.ToJsonString();
        }
    }

    public static string Gm => $$"""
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
              "permissions": [ { "group": "staff", "scope": "group", "privileges": {{Work}} } ] }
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
