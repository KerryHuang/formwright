using System.Text.Json.Nodes;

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
            var p = JsonNode.Parse(SharedMasterPackages.Bp)!;
            p["modules"]!.AsArray().Add(JsonNode.Parse("""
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
        var p = JsonNode.Parse(Gm)!;
        p["manifest"]!["requires"]!["masters"]![0]!["modules"] = new JsonArray("partner", "site");
        var c = p["contributions"]![0]!;
        c["module"] = "site";
        c["permissions"]![0]!["scope"] = scope;
        c["fieldAccess"] = new JsonArray();
        return p.ToJsonString();
    }

    /// <summary>
    /// gm-extra 對 staff 宣告多列，每列一個動作與自己的範圍（<c>read:own,edit:all</c>；範圍寫 <c>-</c> 是不指定）。
    /// 同一群組多列在匯入時不擋，開啟時略過 staff 就不會走到權限存檔的重複檢查。
    /// </summary>
    public static string GmRows(string rows)
    {
        var p = JsonNode.Parse(GmGraph)!;
        p["formatVersion"] = 31;
        p["modules"]![1]!["permissions"] = PermissionRows(rows);
        return p.ToJsonString();
    }

    /// <summary>gm 對主檔往來對象的貢獻改成這幾列權限（格式同 <see cref="GmRows"/>，同一列可以有多個動作：<c>read+add:all</c>）。</summary>
    public static string GmContributing(string rows)
    {
        var p = JsonNode.Parse(Gm)!;
        p["contributions"]![0]!["permissions"] = PermissionRows(rows);
        return p.ToJsonString();
    }

    private static JsonArray PermissionRows(string rows) => new([.. rows.Split(',').Select(r => r.Split(':')).Select(r =>
    {
        var on = r[0].Split('+');
        var privileges = new JsonObject();
        foreach (var a in new[] { "read", "add", "edit", "delete", "printExport", "pricing", "approve" }) privileges[a] = on.Contains(a);
        var row = new JsonObject { ["group"] = "staff", ["privileges"] = privileges };
        if (r[1] != "-") row["scope"] = r[1];
        return (JsonNode)row;
    })]);

    /// <summary>
    /// 設定成唯讀、一般表單不能填，但別的路徑寫得進去的欄位：單據轉換的目標（表頭複製 stamp、分組 batch、取自明細 due、明細複製 line.remark、子表 line-sub 的複製、追溯與數量）、
    /// 履約欄位手記（line.got）、簽核關卡的可編輯欄位（sign；另有一般欄位 memo 與金額 price）。套件只對 staff 限制 <paramref name="field"/>（唯讀）。
    /// </summary>
    public static string GmPaths(string field)
    {
        var p = JsonNode.Parse(GmGraph)!;
        p["formatVersion"] = 40;
        p["fieldAccess"] = new JsonArray(new JsonObject { ["field"] = field, ["group"] = "staff", ["access"] = "readOnly" });
        var flow = p["approvalFlows"]![0]!;
        flow["nodes"] = JsonNode.Parse("""
            [ { "id": "start", "kind": "start" },
              { "id": "lead", "kind": "approval", "name": { "zh-TW": "主管" }, "approvers": { "source": "group", "groups": ["boss"] }, "mode": "any", "editableFields": ["doc.sign", "doc.memo", "doc.price"] },
              { "id": "end", "kind": "end" } ]
            """);
        flow["edges"] = JsonNode.Parse("""[ { "id": "e1", "from": "start", "to": "lead" }, { "id": "e2", "from": "lead", "to": "end" } ]""");
        var modules = p["modules"]!.AsArray();
        var doc = modules[0]!["blocks"]![0]!["fields"]!.AsArray();
        foreach (var f in JsonNode.Parse("""
            [ { "code": "stamp", "type": "text", "label": { "zh-TW": "來源註記" }, "config": { "readOnly": true } },
              { "code": "batch", "type": "text", "label": { "zh-TW": "批次" }, "config": { "readOnly": true } },
              { "code": "due", "type": "date", "label": { "zh-TW": "最早日期" }, "config": { "readOnly": true } },
              { "code": "sign", "type": "text", "label": { "zh-TW": "簽核補充" }, "config": { "readOnly": true } },
              { "code": "price", "type": "currency", "label": { "zh-TW": "核定金額" }, "config": { "scale": 0 } },
              { "code": "fromSrc", "type": "reference", "label": { "zh-TW": "來源單" }, "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "src" } } } ]
            """)!.AsArray()) doc.Add(f!.DeepClone());
        foreach (var m in JsonNode.Parse($$"""
            [ { "code": "src", "key": "gm-src", "name": { "zh-TW": "來源" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "表頭" }, "fields": [
                  { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } } ] } ],
                "permissions": [ { "group": "staff", "scope": "all", "privileges": {{ReadEdit}} } ] },
              { "code": "src-line", "key": "gm-src-line", "name": { "zh-TW": "來源明細" }, "kind": "standalone", "titleField": "name",
                "blocks": [ { "code": "main", "label": { "zh-TW": "明細" }, "fields": [
                  { "code": "src", "type": "reference", "label": { "zh-TW": "來源" }, "config": { "refTarget": { "kind": "module", "key": "src" }, "relation": "detail" } },
                  { "code": "name", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": true } },
                  { "code": "batch", "type": "text", "label": { "zh-TW": "批次" }, "config": {} },
                  { "code": "day", "type": "date", "label": { "zh-TW": "日期" }, "config": {} },
                  { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } } ] } ] },
              { "code": "src-sub", "key": "gm-src-sub", "name": { "zh-TW": "來源批號" }, "kind": "standalone", "titleField": "name",
                "blocks": [ { "code": "main", "label": { "zh-TW": "子表" }, "fields": [
                  { "code": "line", "type": "reference", "label": { "zh-TW": "來源明細" }, "config": { "refTarget": { "kind": "module", "key": "src-line" }, "relation": "detail" } },
                  { "code": "name", "type": "text", "label": { "zh-TW": "批號" }, "config": { "required": true } },
                  { "code": "qty", "type": "decimal", "label": { "zh-TW": "批量" }, "config": { "scale": 0 } } ] } ] },
              { "code": "line", "key": "gm-line", "name": { "zh-TW": "單據明細" }, "kind": "standalone", "titleField": "name",
                "blocks": [ { "code": "main", "label": { "zh-TW": "明細" }, "fields": [
                  { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" } },
                  { "code": "name", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": true } },
                  { "code": "remark", "type": "text", "label": { "zh-TW": "來源品名" }, "config": { "readOnly": true } },
                  { "code": "srcLine", "type": "integer", "label": { "zh-TW": "來源列" }, "config": { "readOnly": true } },
                  { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } },
                  { "code": "got", "type": "decimal", "label": { "zh-TW": "已交" }, "config": { "scale": 0, "readOnly": true,
                    "traceTotal": { "manual": "baseline", "max": { "field": "qty" }, "accepts": [ { "app": "test-tt-partner", "integration": "fromPlan" } ] } } } ] } ] },
              { "code": "line-sub", "key": "gm-line-sub", "name": { "zh-TW": "單據批號" }, "kind": "standalone", "titleField": "name",
                "blocks": [ { "code": "main", "label": { "zh-TW": "子表" }, "fields": [
                  { "code": "line", "type": "reference", "label": { "zh-TW": "單據明細" }, "config": { "refTarget": { "kind": "module", "key": "line" }, "relation": "detail" } },
                  { "code": "name", "type": "text", "label": { "zh-TW": "批號" }, "config": {} },
                  { "code": "remark", "type": "text", "label": { "zh-TW": "來源批號" }, "config": { "readOnly": true } },
                  { "code": "from", "type": "reference", "label": { "zh-TW": "來源子列" }, "config": { "readOnly": true, "relation": "lineTrace", "refTarget": { "kind": "module", "key": "src-sub" } } },
                  { "code": "qty", "type": "decimal", "label": { "zh-TW": "批量" }, "config": { "scale": 0, "readOnly": true } } ] } ] } ]
            """)!.AsArray()) modules.Add(m!.DeepClone());
        p["conversions"] = JsonNode.Parse("""
            [ { "code": "gm-src-doc", "name": { "zh-TW": "來源轉單據" }, "active": true, "source": "src", "target": "doc", "sourceStates": [],
                "header": { "sourceField": "doc.fromSrc", "copy": [ { "from": "src.title", "to": "doc.title" }, { "from": "src.title", "to": "doc.stamp" } ] },
                "lines": { "sourceModule": "src-line", "targetModule": "line", "sourceLineField": "line.srcLine", "quantity": { "from": "src-line.qty", "to": "line.qty" },
                  "copy": [ { "from": "src-line.name", "to": "line.name" }, { "from": "src-line.name", "to": "line.remark" } ],
                  "subLines": { "sourceModule": "src-sub", "targetModule": "line-sub", "sourceField": "line-sub.from", "quantity": { "from": "src-sub.qty", "to": "line-sub.qty" },
                    "copy": [ { "from": "src-sub.name", "to": "line-sub.name" }, { "from": "src-sub.name", "to": "line-sub.remark" } ] },
                  "groupBy": [ { "field": "src-line.batch", "to": "doc.batch" } ], "headerFromLines": [ { "fn": "min", "from": "src-line.day", "to": "doc.due" } ] } } ]
            """);
        return p.ToJsonString();
    }

    /// <summary>gm 的簽核改成流程圖：boss 是主管關卡的簽核人，也是指定關卡的候選、備援與知會對象，四種頂替都有。</summary>
    public static string GmGraph
    {
        get
        {
            var p = JsonNode.Parse(Gm)!;
            p["formatVersion"] = 9;
            p["approvalFlows"] = JsonNode.Parse("""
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
