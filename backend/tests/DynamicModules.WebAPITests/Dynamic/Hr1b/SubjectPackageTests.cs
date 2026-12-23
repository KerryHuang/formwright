using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.Hr1b;

/// <summary>
/// 積木包格式 31（HRM 設計 §8）：模組 subject、權限 scope department／departmentTree、檢視 mineOnly、運算子 isMe／userActive。
/// 舊格式帶新鍵整份拒絕；開啟時設定資料範圍依據與檢視；匯出換回代號；升級時 subject 是模組項目的屬性。
/// </summary>
public sealed class SubjectPackageTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "hr1b-subject", CustKey = "hr1b-cust", OrderKey = "hr1b-order";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SubjectPackageTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static JsonObject Package(int formatVersion = 31, string version = "1.0.0", bool subject = true,
        string cust = "cust", string order = "order", bool withOrder = true)
    {
        var p = Raw(formatVersion, version, subject, cust, order);
        if (!withOrder) p["modules"]!.AsArray().RemoveAt(1);
        return p;
    }

    private static JsonObject Raw(int formatVersion, string version, bool subject, string cust, string order) => JsonNode.Parse($$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "{{AppId}}", "version": "{{version}}", "name": { "zh-TW": "範圍依據測試" },
            "requires": { "entities": ["department"] } },
          "groups": [ { "code": "rep", "name": { "zh-TW": "範圍測試業務" } } ],
          "modules": [
            { "code": "{{cust}}", "key": "{{CustKey}}", "name": { "zh-TW": "客戶" }, "kind": "standalone", "titleField": "title",
              {{(subject ? "\"subject\": { \"person\": \"owner\", \"department\": \"dept\" }," : "")}}
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
                { "code": "owner", "type": "user", "label": { "zh-TW": "負責人" }, "config": { "isFilterable": true } },
                { "code": "dept", "type": "reference", "label": { "zh-TW": "部門" }, "config": { "refTarget": { "kind": "entity", "key": "department" } } }
              ] } ],
              "views": [ { "name": { "zh-TW": "我的客戶" }, "columns": ["title", "owner"], "sort": [], "isDefault": false,
                "filter": { "field": "owner", "op": "isMe" } } ],
              "permissions": [ { "group": "rep", "scope": "all",
                "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] },
            { "code": "{{order}}", "key": "{{OrderKey}}", "name": { "zh-TW": "訂單" }, "kind": "standalone", "titleField": "title",
              {{(subject ? "\"subject\": { \"person\": \"customer\" }," : "")}}
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "customer", "type": "reference", "label": { "zh-TW": "客戶" }, "config": { "refTarget": { "kind": "module", "key": "{{cust}}" } } }
              ] } ],
              "views": [ { "name": { "zh-TW": "我的訂單" }, "columns": ["title", "customer"], "sort": [], "isDefault": false{{(subject ? ", \"mineOnly\": true" : "")}} } ],
              "permissions": [ { "group": "rep", "scope": "{{(subject ? "departmentTree" : "own")}}",
                "privileges": { "read": true, "add": true, "edit": true, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] }
          ]
        }
        """)!.AsObject();

    private Task<HttpResponseMessage> ImportAsync(JsonObject p) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(p.ToJsonString(), Encoding.UTF8, "application/json"));

    private static async Task Expect(HttpResponseMessage res, HttpStatusCode status) =>
        res.StatusCode.Should().Be(status, await res.Content.ReadAsStringAsync());

    private async Task OpenAsync(JsonObject p)
    {
        await Expect(await ImportAsync(p), HttpStatusCode.Created);
        await Expect(await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open",
            new { groupMap = new Dictionary<string, object> { ["rep"] = new { mode = "create" } } }), HttpStatusCode.Created);
    }

    private async Task<(JsonElement Module, Dictionary<string, long> Ids)> ModuleAsync(string key)
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"));
        var ids = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("id").GetInt64());
        return (module, ids);
    }

    private static long? Long(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number ? v.GetInt64() : null;

    [Theory]
    [InlineData("subject")]
    [InlineData("subjectNull")]
    [InlineData("scope")]
    [InlineData("mineOnly")]
    [InlineData("isMe")]
    public async Task Format30WithFormat31Keys_RejectedAsAWhole(string what)
    {
        var p = Package(formatVersion: 30, subject: false);
        var cust = p["modules"]![0]!.AsObject();
        var order = p["modules"]![1]!.AsObject();
        cust["views"] = new JsonArray();
        switch (what)
        {
            case "subject": cust["subject"] = JsonNode.Parse("""{ "person": "owner" }"""); break;
            case "subjectNull": cust["subject"] = null; break;
            case "scope": order["permissions"]![0]!["scope"] = "departmentTree"; break;
            case "mineOnly": order["views"]![0]!["mineOnly"] = false; break;
            case "isMe": cust["views"] = JsonNode.Parse("""[ { "name": { "zh-TW": "我的" }, "columns": ["title"], "sort": [], "isDefault": false, "filter": { "field": "owner", "op": "isMe" } } ]"""); break;
        }
        var res = await ImportAsync(p);
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 31 才支援");
    }

    /// <summary>
    /// hr1b 審查 r1 必修 5：列舉只收契約寫法（camelCase 字串）。大小寫不同、整數、數字字串都拒絕，
    /// 舊格式不能靠它們把本部門範圍帶進來；格式 31 用非契約寫法也一樣拒絕。
    /// </summary>
    [Theory]
    [InlineData(30, "\"Department\"")]
    [InlineData(30, "3")]
    [InlineData(30, "\"3\"")]
    [InlineData(30, "\"DEPARTMENTTREE\"")]
    [InlineData(31, "\"Department\"")]
    [InlineData(31, "4")]
    public async Task ScopeInANonContractSpelling_Rejected(int formatVersion, string scope)
    {
        var p = Package(formatVersion: formatVersion, subject: false);
        p["modules"]![0]!.AsObject()["views"] = new JsonArray();
        p["modules"]![1]!["views"]![0]!.AsObject().Remove("mineOnly");
        p["modules"]![1]!["permissions"]![0]!["scope"] = JsonNode.Parse(scope);
        var res = await ImportAsync(p);
        await Expect(res, HttpStatusCode.BadRequest);
    }

    /// <summary>
    /// hr1b 審查 r2 必修 4：舊格式的範圍檢查遇到 null 項目時明確拒絕（400 格式錯誤），不能拋例外變 500，也不能略過當成有效。
    /// </summary>
    [Theory]
    [InlineData("module")]
    [InlineData("modulePermission")]
    [InlineData("contribution")]
    [InlineData("contributionPermission")]
    public async Task OlderFormat_NullItem_RejectedAsFormatError(string where)
    {
        var p = Package(formatVersion: 30, subject: false);
        p["modules"]![0]!.AsObject()["views"] = new JsonArray();
        p["modules"]![1]!["views"]![0]!.AsObject().Remove("mineOnly");
        switch (where)
        {
            case "module": p["modules"]!.AsArray().Add(null); break;
            case "modulePermission": p["modules"]![1]!["permissions"]!.AsArray().Add(null); break;
            case "contribution": p["contributions"] = new JsonArray((JsonNode?)null); break;
            case "contributionPermission":
                p["contributions"] = JsonNode.Parse("""[{ "master": "bp", "module": "partner", "permissions": [null] }]"""); break;
        }
        var res = await ImportAsync(p);
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("null", where);
    }

    /// <summary>格式 30 以上不走舊格式的範圍檢查，null 項目同樣要回 400（#512）。</summary>
    [Theory]
    [InlineData(30)]
    [InlineData(31)]
    public async Task CurrentFormat_NullPermission_RejectedAsFormatError(int formatVersion)
    {
        var p = Package(formatVersion: formatVersion, subject: false);
        if (formatVersion < 31)
        {
            p["modules"]![0]!.AsObject()["views"] = new JsonArray();
            p["modules"]![1]!["views"]![0]!.AsObject().Remove("mineOnly");
        }
        p["modules"]![0]!["permissions"]!.AsArray().Add(null);
        var res = await ImportAsync(p);
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("null");
    }

    /// <summary>範本檔從積木包匯入時先轉換再驗證；null 項目要在轉換前擋下（#512）。</summary>
    [Theory]
    [InlineData(1, "module")]
    [InlineData(1, "permission")]
    [InlineData(2, "module")]
    [InlineData(2, "permission")]
    public async Task TemplateFile_NullItem_RejectedAsFormatError(int formatVersion, string where)
    {
        var t = JsonNode.Parse($$"""
            { "formatVersion": {{formatVersion}}, "key": "tpl-null", "name": { "zh-TW": "範本" }, "modules": [
              { "code": "emp", "key": "tpl-null-emp", "name": { "zh-TW": "員工" }, "kind": "standalone", "titleField": "title",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "fields": [
                  { "code": "title", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ],
                "rules": [], "views": [], "permissions": [] } ] }
            """)!.AsObject();
        if (where == "module") t["modules"]!.AsArray().Add(null);
        else t["modules"]![0]!["permissions"]!.AsArray().Add(null);
        var res = await ImportAsync(t);
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("null", where);
    }

    [Theory]
    [InlineData("cust", """{ "person": "nope" }""", "subject.person 欄位 nope 不存在")]
    [InlineData("cust", """{ "person": "title" }""", "subject.person 欄位 title 必須是")]
    [InlineData("cust", """{ "department": "owner" }""", "subject.department 欄位 owner 必須是部門參照欄位")]
    public async Task Format31_InvalidSubject_Rejected(string module, string subject, string expected)
    {
        var p = Package();
        p["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["subject"] = JsonNode.Parse(subject);
        var res = await ImportAsync(p);
        await Expect(res, HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(expected);
    }

    [Fact]
    public async Task Format31_OpenSetsSubjectViewsAndScope_ExportWritesCodesBack()
    {
        await OpenAsync(Package());
        var (cust, custIds) = await ModuleAsync(CustKey);
        Long(cust, "subjectPersonFieldId").Should().Be(custIds["負責人"]);
        Long(cust, "subjectDepartmentFieldId").Should().Be(custIds["部門"]);
        var (order, orderIds) = await ModuleAsync(OrderKey);
        Long(order, "subjectPersonFieldId").Should().Be(orderIds["客戶"]);
        Long(order, "subjectDepartmentFieldId").Should().BeNull();

        var orderView = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{OrderKey}/views"))).EnumerateArray().Single();
        orderView.GetProperty("mineOnly").GetBoolean().Should().BeTrue();
        var custView = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{CustKey}/views"))).EnumerateArray().Single();
        custView.GetProperty("filter").GetProperty("op").GetString().Should().Be("isMe");
        custView.GetProperty("mineOnly").GetBoolean().Should().BeFalse();

        var exported = await JsonOf(await _admin.GetAsync($"{Apps}/{AppId}/export"));
        exported.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var modules = exported.GetProperty("modules").EnumerateArray().ToDictionary(m => m.GetProperty("code").GetString()!);
        modules["cust"].GetProperty("subject").GetProperty("person").GetString().Should().Be("owner");
        modules["cust"].GetProperty("subject").GetProperty("department").GetString().Should().Be("dept");
        modules["order"].GetProperty("subject").GetProperty("person").GetString().Should().Be("customer");
        modules["order"].GetProperty("views")[0].GetProperty("mineOnly").GetBoolean().Should().BeTrue();
        modules["cust"].GetProperty("views")[0].GetProperty("filter").GetProperty("op").GetString().Should().Be("isMe");
        modules["order"].GetProperty("permissions")[0].GetProperty("scope").GetString().Should().Be("departmentTree");
    }

    [Fact]
    public async Task Upgrade_SubjectIsAModuleProperty()
    {
        await OpenAsync(Package(subject: false));
        Long((await ModuleAsync(CustKey)).Module, "subjectPersonFieldId").Should().BeNull();

        await Expect(await ImportAsync(Package(version: "1.1.0")), HttpStatusCode.OK);
        var previewRes = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        await Expect(previewRes, HttpStatusCode.OK);
        var preview = await JsonOf(previewRes);
        var ids = preview.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()!).ToList();
        ids.Should().Contain(["module:cust", "module:order"]);

        var apply = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { "module:cust", "module:order" } });
        await Expect(apply, HttpStatusCode.OK);
        var (cust, custIds) = await ModuleAsync(CustKey);
        Long(cust, "subjectPersonFieldId").Should().Be(custIds["負責人"]);
        var (order, orderIds) = await ModuleAsync(OrderKey);
        Long(order, "subjectPersonFieldId").Should().Be(orderIds["客戶"]);
    }

    private async Task<JsonElement> UpgradeAllAsync(JsonObject next) => (await TryUpgradeAllAsync(next, HttpStatusCode.OK)).Preview;

    private async Task<(JsonElement Preview, string Body)> TryUpgradeAllAsync(JsonObject next, HttpStatusCode expected)
    {
        await Expect(await ImportAsync(next), HttpStatusCode.OK);
        var previewRes = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        await Expect(previewRes, HttpStatusCode.OK);
        var preview = await JsonOf(previewRes);
        var items = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean())
            .Select(i => i.GetProperty("id").GetString()!).ToArray();
        var apply = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade", new { token = preview.GetProperty("token").GetString(), items });
        await Expect(apply, expected);
        return (preview, await apply.Content.ReadAsStringAsync());
    }

    /// <summary>新版客戶改成只有部門主體、訂單同時清掉經客戶的主體（客戶不再有人員）。</summary>
    private static JsonObject CustDepartmentOnly(bool clearOrder)
    {
        var p = Package(version: "1.1.0");
        p["modules"]![0]!["subject"] = JsonNode.Parse("""{ "department": "dept" }""");
        if (clearOrder) p["modules"]![1]!.AsObject().Remove("subject");
        return p;
    }

    /// <summary>
    /// hr1b 審查 r2 必修 1：升級要依新、舊主體依賴排順序——訂單先不再經客戶取得主體，客戶才能拿掉人員主體；
    /// 不能只看新定義（客戶只剩部門會被排在最前面，那時訂單還依賴它而被擋）。
    /// </summary>
    [Fact]
    public async Task Upgrade_TargetDropsPersonWhileDependentClears_ReleasesTheDependencyFirst()
    {
        await OpenAsync(Package());
        await UpgradeAllAsync(CustDepartmentOnly(clearOrder: true));
        var (cust, custIds) = await ModuleAsync(CustKey);
        Long(cust, "subjectPersonFieldId").Should().BeNull();
        Long(cust, "subjectDepartmentFieldId").Should().Be(custIds["部門"]);
        var (order, _) = await ModuleAsync(OrderKey);
        Long(order, "subjectPersonFieldId").Should().BeNull();
    }

    /// <summary>最終定義不合法（訂單仍經客戶取得主體、客戶卻拿掉人員）：守衛擋下，整次升級回滾，連前面已套的改名也不留。</summary>
    [Fact]
    public async Task Upgrade_SubjectGuardFailsMidway_RollsBackTheWholeUpgrade()
    {
        await OpenAsync(Package());
        var next = CustDepartmentOnly(clearOrder: false);
        next["modules"]![0]!["name"] = JsonNode.Parse("""{ "zh-TW": "客戶二" }""");
        var (_, body) = await TryUpgradeAllAsync(next, HttpStatusCode.BadRequest);
        body.Should().Contain("範圍依據");
        var (cust, custIds) = await ModuleAsync(CustKey);
        cust.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("客戶");
        Long(cust, "subjectPersonFieldId").Should().Be(custIds["負責人"]);
        var (order, orderIds) = await ModuleAsync(OrderKey);
        Long(order, "subjectPersonFieldId").Should().Be(orderIds["客戶"]);
        var app = await JsonOf(await _admin.GetAsync($"{Apps}/{AppId}"));
        app.GetProperty("packageVersion").GetString().Should().Be("1.0.0");
    }

    /// <summary>
    /// hr1b 審查 r1 必修 3：經參照的主體要等目標模組先有主體；不能依模組代號的字母順序套用
    /// （a 開頭的訂單參照 z 開頭的客戶，兩邊的主體同一次升級才加）。
    /// </summary>
    [Fact]
    public async Task Upgrade_ViaReferenceSubject_WaitsForTheTargetSubject_RegardlessOfCodeOrder()
    {
        await OpenAsync(Package(subject: false, cust: "zcust", order: "aorder"));
        await UpgradeAllAsync(Package(version: "1.1.0", cust: "zcust", order: "aorder"));
        var (cust, custIds) = await ModuleAsync(CustKey);
        Long(cust, "subjectPersonFieldId").Should().Be(custIds["負責人"]);
        var (order, orderIds) = await ModuleAsync(OrderKey);
        Long(order, "subjectPersonFieldId").Should().Be(orderIds["客戶"]);
    }

    /// <summary>新模組的主體經參照到既有模組，而既有模組的主體是這次升級才加的。</summary>
    [Fact]
    public async Task Upgrade_NewModuleSubject_DependsOnASubjectAddedInTheSameUpgrade()
    {
        await OpenAsync(Package(subject: false, withOrder: false));
        await UpgradeAllAsync(Package(version: "1.1.0"));
        var (order, orderIds) = await ModuleAsync(OrderKey);
        Long(order, "subjectPersonFieldId").Should().Be(orderIds["客戶"]);
    }
}
