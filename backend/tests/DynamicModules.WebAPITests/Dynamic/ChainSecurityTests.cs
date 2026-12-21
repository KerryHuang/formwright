using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// tx1a 安全審查：查表查不到的訊息不帶操作者看不到的值（隱藏欄位、資料範圍外的記錄）；
/// asSystem 的預設鏈帶出的參照，觸發 fill 前要再以操作者身分（含資料範圍）驗一次。
/// 虛構情境：報價單依幣別、供應商、往來對象查匯率；訂單的稅別快照由客戶的稅別以系統身分帶出。
/// </summary>
[Trait("Category", "Postgres")]
public class ChainSecurityTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly ScopeHookApp _app = new();
    private readonly HttpClient _admin;
    private readonly HttpClient _sales;

    public ChainSecurityTests()
    {
        _admin = _app.AsUser();
        _sales = _app.AsUser("sales01");
    }

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 23,
          "manifest": { "id": "chain-sec", "version": "1.0.0", "name": { "zh-TW": "鏈安全測試" } },
          "modules": [
            { "code": "partner", "key": "cs-partner", "name": { "zh-TW": "對象" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } } ] } ] },
            { "code": "rate", "key": "cs-rate", "name": { "zh-TW": "匯率表" }, "kind": "standalone", "titleField": "ccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "ccy", "type": "text", "label": { "zh-TW": "ccy" }, "config": { "required": true } },
                { "code": "supplier", "type": "text", "label": { "zh-TW": "supplier" }, "config": {} },
                { "code": "partner", "type": "reference", "label": { "zh-TW": "partner" }, "config": { "refTarget": { "kind": "module", "key": "partner" } } },
                { "code": "day", "type": "date", "label": { "zh-TW": "day" }, "config": { "required": true } },
                { "code": "value", "type": "decimal", "label": { "zh-TW": "value" }, "config": { "scale": 4 } } ] } ] },
            { "code": "quote", "key": "cs-quote", "name": { "zh-TW": "報價" }, "kind": "standalone", "titleField": "ccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "ccy", "type": "text", "label": { "zh-TW": "ccy" }, "config": { "required": true } },
                { "code": "supplier", "type": "text", "label": { "zh-TW": "supplier" }, "config": {} },
                { "code": "partner", "type": "reference", "label": { "zh-TW": "partner" }, "config": { "refTarget": { "kind": "module", "key": "partner" } } },
                { "code": "qday", "type": "date", "label": { "zh-TW": "qday" }, "config": {} },
                { "code": "fx", "type": "decimal", "label": { "zh-TW": "fx" },
                  "config": { "scale": 4, "required": true,
                    "defaultChain": [ { "lookup": { "module": "rate",
                      "match": [ { "field": "rate.ccy", "eq": "ccy" }, { "field": "rate.supplier", "eq": "supplier" }, { "field": "rate.partner", "eq": "partner" } ],
                      "date": { "field": "rate.day", "onOrBefore": "qday" }, "value": "rate.value" } } ] } } ] } ] },
            { "code": "qline", "key": "cs-qline", "name": { "zh-TW": "報價明細" }, "kind": "standalone", "titleField": "lccy",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "quote", "type": "reference", "label": { "zh-TW": "quote" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "quote" } } },
                { "code": "lccy", "type": "text", "label": { "zh-TW": "lccy" }, "config": {} },
                { "code": "lday", "type": "date", "label": { "zh-TW": "lday" }, "config": {} },
                { "code": "lfx", "type": "decimal", "label": { "zh-TW": "lfx" },
                  "config": { "scale": 4, "required": true,
                    "defaultChain": [ { "lookup": { "module": "rate",
                      "match": [ { "field": "rate.ccy", "eq": "lccy" } ],
                      "date": { "field": "rate.day", "onOrBefore": "lday" }, "value": "rate.value" } } ] } } ] } ] },
            { "code": "tax", "key": "cs-tax", "name": { "zh-TW": "稅別" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "rate", "type": "decimal", "label": { "zh-TW": "rate" }, "config": { "scale": 2 } } ] } ] },
            { "code": "customer", "key": "cs-customer", "name": { "zh-TW": "客戶" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "taxRef", "type": "reference", "label": { "zh-TW": "taxRef" }, "config": { "refTarget": { "kind": "module", "key": "tax" } } } ] } ] },
            { "code": "order", "key": "cs-order", "name": { "zh-TW": "訂單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "customer", "type": "reference", "label": { "zh-TW": "customer" }, "config": { "refTarget": { "kind": "module", "key": "customer" } } },
                { "code": "taxCode", "type": "reference", "label": { "zh-TW": "taxCode" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "tax" },
                    "defaultChain": [ { "ref": "customer", "field": "customer.taxRef", "asSystem": true } ],
                    "fill": { "mode": "lock", "map": [ { "from": "tax.rate", "to": "taxRate" } ] } } },
                { "code": "taxRate", "type": "decimal", "label": { "zh-TW": "taxRate" }, "config": { "readOnly": true, "scale": 2 } } ] } ] }
          ]
        }
        """;

    private async Task Open(bool taxCodeRequired = false)
    {
        var package = taxCodeRequired
            ? Package.Replace("\"config\": { \"readOnly\": true, \"refTarget\": { \"kind\": \"module\", \"key\": \"tax\" },", "\"config\": { \"readOnly\": true, \"required\": true, \"refTarget\": { \"kind\": \"module\", \"key\": \"tax\" },")
            : Package;
        if (taxCodeRequired) package.Should().NotBe(Package, "取代要生效");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/chain-sec/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private async Task<JsonElement> ModuleOf(string module) => await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));

    private async Task<Dictionary<string, string>> Keys(string module) =>
        (await ModuleOf(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);

    private async Task<long> FieldId(string module, string label) =>
        (await ModuleOf(module)).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("id").GetInt64();

    /// <summary>把模組授權給 sales 群組：scope 是 all 或 own；hidden 是對 sales 隱藏的欄位標籤。</summary>
    private async Task Grant(string module, string scope, bool add, params string[] hidden)
    {
        var salesId = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var fields = new List<object>();
        foreach (var label in hidden) fields.Add(new { fieldId = await FieldId(module, label), groupId = salesId, access = "hidden" });
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add, edit = add, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(), fields, options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<long> Create(HttpClient client, string module, Dictionary<string, object?> values)
    {
        var res = await client.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>業務把幣別改成 GBP 並清掉匯率：鏈重新查表，查不到。</summary>
    private async Task<HttpResponseMessage> EditAsGbp(long quote, Dictionary<string, string> k)
    {
        var current = await JsonOf(await _sales.GetAsync($"{Base}/records/{quote}"));
        return await _sales.PutAsJsonAsync($"{Base}/records/{quote}", new
        {
            rowVersion = current.GetProperty("rowVersion").GetString(),
            values = new Dictionary<string, object?> { [k["ccy"]] = "GBP", [k["fx"]] = null }
        });
    }

    // ---- 必修 1：查不到的訊息不帶看不到的值 ----

    [Fact]
    public async Task NotFoundMessage_HiddenMatchField_DoesNotLeakItsValue()
    {
        await Open();
        await Grant("cs-quote", "all", add: true, "supplier");
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "all", add: false);
        var partner = await Create(_admin, "cs-partner", new() { [(await Keys("cs-partner"))["name"]] = "甲對象" });
        var k = await Keys("cs-quote");
        // 管理員建立：供應商（隱藏欄位）是 SecretCorp，匯率手填
        var quote = await Create(_admin, "cs-quote", new()
        {
            [k["ccy"]] = "USD", [k["supplier"]] = "SecretCorp", [k["partner"]] = partner, [k["qday"]] = "2026-12-05", [k["fx"]] = 31.5m
        });
        // 業務改幣別並清掉匯率：重新查表，查不到
        var res = await EditAsGbp(quote, k);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("SecretCorp");
        body.Should().Contain("找不到符合條件的fx");
    }

    [Fact]
    public async Task NotFoundMessage_ReferenceOutsideTheCallersScope_DoesNotLeakItsTitle()
    {
        await Open();
        await Grant("cs-quote", "all", add: true);
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "own", add: false);            // 業務只看得到自己建立的對象
        var partner = await Create(_admin, "cs-partner", new() { [(await Keys("cs-partner"))["name"]] = "機密對象" });
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new()
        {
            [k["ccy"]] = "USD", [k["supplier"]] = "S", [k["partner"]] = partner, [k["qday"]] = "2026-12-05", [k["fx"]] = 31.5m
        });
        var res = await EditAsGbp(quote, k);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("機密對象");
        body.Should().Contain("找不到符合條件的fx");
    }

    /// <summary>
    /// #538：查不到的訊息裡參照的標題，範圍判斷與取值是同一次查詢。對象是管理員的（業務範圍外）；訊息第一次讀到它之後、
    /// 判範圍之前被改成業務的並改名。訊息只能用帶範圍那次查詢讀到的標題，不能帶出它還在範圍外時的舊名稱。
    /// </summary>
    [Fact]
    public async Task NotFoundMessage_ReferenceTitle_IsReadWithTheScopeCheckInOneQuery()
    {
        await Open();
        await Grant("cs-quote", "all", add: true);
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "own", add: false);
        var pk = await Keys("cs-partner");
        var partner = await Create(_admin, "cs-partner", new() { [pk["name"]] = "機密對象" });
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new()
        {
            [k["ccy"]] = "USD", [k["supplier"]] = "S", [k["partner"]] = partner, [k["qday"]] = "2026-12-05", [k["fx"]] = 31.5m
        });

        var current = await JsonOf(await _sales.GetAsync($"{Base}/records/{quote}"));
        _app.HookMethods = [nameof(IRecordRepository.GetAsync)];
        _app.AfterScopeCheck = (partner, () =>
        {
            // 寫入請求在交易裡：用同一個請求的連線改（模擬讀已提交下另一筆交易在兩次查詢之間提交）
            var db = (_app.RequestServices ?? throw new InvalidOperationException("掛鉤應在請求內觸發")).GetRequiredService<DynamicDbContext>();
            var json = System.Text.Json.Nodes.JsonNode.Parse(db.Set<Record>().AsNoTracking().Where(x => x.Id == partner).Select(x => x.ValuesJson).Single())!.AsObject();
            json[pk["name"]] = "公開對象";
            var text = json.ToJsonString();
            db.Set<Record>().Where(x => x.Id == partner).ExecuteUpdate(u => u
                .SetProperty(x => x.ValuesJson, text).SetProperty(x => x.OwnerUserId, "sales01").SetProperty(x => x.Title, "公開對象"));
        });
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{quote}", new
        {
            rowVersion = current.GetProperty("rowVersion").GetString(),
            values = new Dictionary<string, object?> { [k["ccy"]] = "GBP", [k["fx"]] = null }
        });
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在查表訊息讀對象時觸發");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().NotContain("機密對象", "改主體前那筆還在範圍外，不能帶出它的舊名稱");
        body.Should().Contain("公開對象", "查詢當下已在範圍內、標題看得到：訊息照常帶新標題");
    }

    /// <summary>
    /// #538 修正第一輪必修 2：對象在業務範圍內、報價上的對象欄位也看得到，但對象的標題欄位對業務隱藏；
    /// 查不到的訊息不能帶出對象的標題，改用不帶值的訊息。
    /// </summary>
    [Fact]
    public async Task NotFoundMessage_ReferencedModuleTitleHidden_DoesNotLeakTheTitle()
    {
        await Open();
        await Grant("cs-quote", "all", add: true);
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "all", add: false);
        var pk = await Keys("cs-partner");
        var partner = await Create(_admin, "cs-partner", new() { [pk["name"]] = "隱藏名稱對象" });
        // 權限設定畫面擋下把標題欄位設為隱藏，這裡直接寫入，代表任何「決定標題的欄位看不到」的狀態（TitleVisibleTo 為否）
        var nameId = await FieldId("cs-partner", "name");
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var sales = db.Set<DynamicModules.Domain.Entities.Dynamic.PermissionGroup>().Single(g => g.Key == "sales").Id;
            db.Set<DynamicModules.Domain.Entities.Dynamic.FieldPermission>().Add(new DynamicModules.Domain.Entities.Dynamic.FieldPermission
            {
                GroupId = sales, FieldId = nameId, Access = DynamicModules.Domain.Entities.Dynamic.FieldAccess.Hidden
            });
            db.SaveForTests();
        }
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new()
        {
            [k["ccy"]] = "USD", [k["supplier"]] = "S", [k["partner"]] = partner, [k["qday"]] = "2026-12-05", [k["fx"]] = 31.5m
        });
        var res = await EditAsGbp(quote, k);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("隱藏名稱對象");
        body.Should().Contain("找不到符合條件的fx");
    }

    // ---- s2ha 審查建議：查表提示同樣不從範圍外的參照反推 ----

    [Theory]
    [InlineData("own", false)]
    [InlineData("all", true)]
    public async Task LookupHints_ReferenceOutsideTheReadersScope_NoHints(string partnerScope, bool hinted)
    {
        await Open();
        await Grant("cs-quote", "all", add: true);
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", partnerScope, add: false);
        var partner = await Create(_admin, "cs-partner", new() { [(await Keys("cs-partner"))["name"]] = "機密對象" });
        var r = await Keys("cs-rate");
        await Create(_admin, "cs-rate", new() { [r["ccy"]] = "USD", [r["supplier"]] = "S", [r["partner"]] = partner, [r["day"]] = "2026-12-01", [r["value"]] = 31.2m });
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new() { [k["ccy"]] = "USD", [k["supplier"]] = "S", [k["partner"]] = partner, [k["qday"]] = "2026-12-05" });

        (await JsonOf(await _admin.GetAsync($"{Base}/records/{quote}"))).TryGetProperty("hints", out _).Should().BeTrue("管理者看得到對象，照常提示");
        var read = await JsonOf(await _sales.GetAsync($"{Base}/records/{quote}"));
        read.TryGetProperty("hints", out var hints).Should().Be(hinted, read.ToString());
        if (hinted) hints[0].GetProperty("kind").GetString().Should().Be("asOf");
    }

    [Fact]
    public async Task NotFoundMessage_EverythingVisible_StillNamesTheValues()
    {
        await Open();
        await Grant("cs-quote", "all", add: true);
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "all", add: false);
        var partner = await Create(_admin, "cs-partner", new() { [(await Keys("cs-partner"))["name"]] = "甲對象" });
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new()
        {
            [k["ccy"]] = "USD", [k["supplier"]] = "S1", [k["partner"]] = partner, [k["qday"]] = "2026-12-05", [k["fx"]] = 31.5m
        });
        var res = await EditAsGbp(quote, k);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("找不到GBP／S1／甲對象在 2026-12-05 以前的fx");
    }

    // ---- 複審 B：明細列的權限取自表頭，全部看得到時訊息照常帶值 ----

    [Fact]
    public async Task NotFoundMessage_DetailLine_EverythingVisible_NamesTheValues()
    {
        await Open();
        await Grant("cs-quote", "all", add: true);               // 明細模組沒有自己的授權，權限來自表頭
        await Grant("cs-rate", "all", add: false);
        var k = await Keys("cs-quote");
        var l = await Keys("cs-qline");
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/cs-quote/records", new
        {
            values = new Dictionary<string, object?> { [k["ccy"]] = "USD", [k["fx"]] = 31.5m },
            details = new Dictionary<string, object[]>
            {
                ["cs-qline"] = [new { values = new Dictionary<string, object?> { [l["lccy"]] = "GBP", [l["lday"]] = "2026-12-05" } }]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("找不到GBP在 2026-12-05 以前的lfx");
    }

    // ---- 複審 A：查表用的日期欄位被隱藏 ----

    [Fact]
    public async Task HiddenDateField_Blank_FallsBackToPlainRequired()
    {
        await Open();
        await Grant("cs-quote", "all", add: true, "qday");
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "all", add: false);
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new() { [k["ccy"]] = "USD", [k["supplier"]] = "S1", [k["fx"]] = 31.5m });
        var res = await EditAsGbp(quote, k);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("此欄位必填");
        body.Should().NotContain("才查得到");
        body.Should().NotContain("qday");
    }

    [Fact]
    public async Task HiddenDateField_HasValue_UsesMaskedMessage()
    {
        await Open();
        await Grant("cs-quote", "all", add: true, "qday");
        await Grant("cs-rate", "all", add: false);
        await Grant("cs-partner", "all", add: false);
        var partner = await Create(_admin, "cs-partner", new() { [(await Keys("cs-partner"))["name"]] = "甲對象" });
        var k = await Keys("cs-quote");
        var quote = await Create(_admin, "cs-quote", new()
        {
            [k["ccy"]] = "USD", [k["supplier"]] = "S1", [k["partner"]] = partner, [k["qday"]] = "2026-12-05", [k["fx"]] = 31.5m
        });
        var res = await EditAsGbp(quote, k);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().NotContain("2026-12-05");
        body.Should().Contain("找不到符合條件的fx");
    }

    // ---- 必修 2：asSystem 帶出的參照觸發 fill 前要套操作者的資料範圍 ----

    [Fact]
    public async Task AsSystemChain_TaxOutsideTheCallersScope_IsNotCopiedByFill()
    {
        await Open();
        await Grant("cs-order", "all", add: true);
        await Grant("cs-customer", "all", add: false);
        await Grant("cs-tax", "own", add: false);                // 稅別是管理員建的，業務看不到
        var tax = await Create(_admin, "cs-tax", new() { [(await Keys("cs-tax"))["name"]] = "營業稅", [(await Keys("cs-tax"))["rate"]] = 5m });
        var customer = await Create(_admin, "cs-customer", new() { [(await Keys("cs-customer"))["name"]] = "甲客戶", [(await Keys("cs-customer"))["taxRef"]] = tax });
        var k = await Keys("cs-order");

        // 對照：管理員在範圍內，快照照常帶出
        var adminOrder = await Create(_admin, "cs-order", new() { [k["no"]] = "A-1", [k["customer"]] = customer });
        var adminValues = (await JsonOf(await _admin.GetAsync($"{Base}/records/{adminOrder}"))).GetProperty("values");
        adminValues.GetProperty(k["taxRate"]).GetDecimal().Should().Be(5m);

        // 業務：稅別在資料範圍外，稅率不能經由 fill 複製到訂單上
        var salesOrder = await Create(_sales, "cs-order", new() { [k["no"]] = "S-1", [k["customer"]] = customer });
        var salesValues = (await JsonOf(await _admin.GetAsync($"{Base}/records/{salesOrder}"))).GetProperty("values");
        (salesValues.TryGetProperty(k["taxRate"], out var rate) ? rate.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }

    // ---- txh（主控裁決，tx1a 複審 C）：範圍外的預設參照不留舊快照，必填的參照由訊息請使用者手選 ----

    private async Task<(long scoped, long outside)> TwoCustomers()
    {
        await Grant("cs-order", "all", add: true);
        await Grant("cs-customer", "all", add: false);
        await Grant("cs-tax", "own", add: true);                 // 業務只看得到自己建的稅別
        var taxKeys = await Keys("cs-tax");
        var mine = await Create(_sales, "cs-tax", new() { [taxKeys["name"]] = "我的稅別", [taxKeys["rate"]] = 5m });
        var outside = await Create(_admin, "cs-tax", new() { [taxKeys["name"]] = "管理員的稅別", [taxKeys["rate"]] = 9m });
        var ck = await Keys("cs-customer");
        var scoped = await Create(_admin, "cs-customer", new() { [ck["name"]] = "甲", [ck["taxRef"]] = mine });
        var other = await Create(_admin, "cs-customer", new() { [ck["name"]] = "乙", [ck["taxRef"]] = outside });
        return (scoped, other);
    }

    [Fact]
    public async Task AsSystemChain_UpdateToOutOfScopeTax_ClearsTheOldSnapshot()
    {
        await Open();
        var (scoped, outside) = await TwoCustomers();
        var k = await Keys("cs-order");
        var order = await Create(_sales, "cs-order", new() { [k["no"]] = "S-1", [k["customer"]] = scoped });
        var before = (await JsonOf(await _admin.GetAsync($"{Base}/records/{order}"))).GetProperty("values");
        before.GetProperty(k["taxRate"]).GetDecimal().Should().Be(5m);

        var current = await JsonOf(await _sales.GetAsync($"{Base}/records/{order}"));
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            rowVersion = current.GetProperty("rowVersion").GetString(),
            values = new Dictionary<string, object?> { [k["customer"]] = outside }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var values = (await JsonOf(await _admin.GetAsync($"{Base}/records/{order}"))).GetProperty("values");
        (values.TryGetProperty(k["taxRate"], out var rate) ? rate.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null, "不留舊稅率");
        (values.TryGetProperty(k["taxCode"], out var code) ? code.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task AsSystemChain_OutOfScopeTax_RequiredReference_ExplainsToPickManually()
    {
        await Open(taxCodeRequired: true);
        var (_, outside) = await TwoCustomers();
        var k = await Keys("cs-order");
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/cs-order/records", new { values = new Dictionary<string, object?> { [k["no"]] = "S-2", [k["customer"]] = outside } });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("預設的taxCode你沒有權限使用，請手動選擇");
    }
}
