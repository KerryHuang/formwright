using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #538：讀者路徑的範圍判斷與取值要是同一次查詢。以 <see cref="ScopeHookApp"/> 在第一次碰到被參照記錄的查詢完成後，
/// 模擬另一筆交易同時改了記錄主體與值；讀者只能拿到帶範圍那次查詢的結果，不能拿到範圍外時的值。
/// 虛構情境：訂單參照往來對象，選了對象帶出電話（fill）、選了買方由預設鏈帶出買方電話。
/// </summary>
[Trait("Category", "Postgres")]
public partial class ScopedReadRaceTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Sales = "sales01";
    private readonly ScopeHookApp _app = new();
    private readonly HttpClient _admin;
    private readonly HttpClient _sales;

    public ScopedReadRaceTests()
    {
        _admin = _app.AsUser();
        _sales = _app.AsUser(Sales);
    }

    public void Dispose() => _app.Dispose();

    private const string Package = """
        {
          "format": "formwright-app", "formatVersion": 23,
          "manifest": { "id": "scope-race", "version": "1.0.0", "name": { "zh-TW": "範圍競態測試" } },
          "modules": [
            { "code": "partner", "key": "sr-partner", "name": { "zh-TW": "對象" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "phone", "type": "text", "label": { "zh-TW": "phone" }, "config": {} } ] } ] },
            { "code": "order", "key": "sr-order", "name": { "zh-TW": "訂單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "no" }, "config": { "required": true } },
                { "code": "partner", "type": "reference", "label": { "zh-TW": "partner" },
                  "config": { "refTarget": { "kind": "module", "key": "partner" },
                    "fill": { "mode": "lock", "map": [ { "from": "partner.phone", "to": "phone" } ] } } },
                { "code": "phone", "type": "text", "label": { "zh-TW": "phone" }, "config": { "readOnly": true } },
                { "code": "buyer", "type": "reference", "label": { "zh-TW": "buyer" }, "config": { "refTarget": { "kind": "module", "key": "partner" } } },
                { "code": "buyerPhone", "type": "text", "label": { "zh-TW": "buyerPhone" },
                  "config": { "defaultChain": [ { "ref": "buyer", "field": "partner.phone" } ] } } ] } ] }
          ]
        }
        """;

    private async Task OpenAsync()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/scope-race/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        await GrantAsync("sr-order", "all");
        await GrantAsync("sr-partner", "own");                   // 業務只看得到自己擁有的對象
    }

    private async Task<Dictionary<string, string>> KeysAsync(string module) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);

    private async Task GrantAsync(string module, string scope, bool delete = false, bool printExport = false)
    {
        var salesId = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
            .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = new { read = true, add = true, edit = true, delete, printExport, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private static async Task<long> CreateAsync(HttpClient client, string module, Dictionary<string, object?> values)
    {
        var res = await client.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<JsonElement> ValuesAsync(long id) => (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");

    private static string? Text(JsonElement values, string key) =>
        values.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>
    /// 改記錄主體與值（模擬並行交易）。掛鉤在寫入請求裡觸發時用那個請求的連線與交易改（SQLite 交易一開就持有寫入鎖），
    /// 否則用另一個 scope 直接提交。
    /// </summary>
    private void Change(long id, string owner, Dictionary<string, string> values, string? title = null)
    {
        using var scope = _app.RequestServices is null ? _app.Services.CreateScope() : null;
        var db = (_app.RequestServices ?? scope!.ServiceProvider).GetRequiredService<DynamicDbContext>();
        var node = JsonNode.Parse(db.Set<Record>().AsNoTracking().Where(x => x.Id == id).Select(x => x.ValuesJson).Single())!.AsObject();
        foreach (var (k, v) in values) node[k] = v;
        var json = node.ToJsonString();
        var newTitle = title ?? db.Set<Record>().AsNoTracking().Where(x => x.Id == id).Select(x => x.Title).Single();
        db.Set<Record>().Where(x => x.Id == id).ExecuteUpdate(u => u
            .SetProperty(x => x.ValuesJson, json).SetProperty(x => x.OwnerUserId, owner).SetProperty(x => x.Title, newTitle));
    }

    /// <summary>
    /// 參照顯示文字（ReferenceResolver）：對象是管理員的（業務範圍外），讀者讀訂單時第一次碰到它的查詢一完成就改成業務的、改名。
    /// 讀者只能看到查詢當下的結果（範圍外 → restricted），不能拿到改主體前、還在範圍外時的舊名稱。
    /// </summary>
    [Fact]
    public async Task Reference_title_is_read_with_the_scope_check_in_one_query()
    {
        await OpenAsync();
        var p = await KeysAsync("sr-partner");
        var o = await KeysAsync("sr-order");
        var partner = await CreateAsync(_admin, "sr-partner", new() { [p["name"]] = "機密對象", [p["phone"]] = "02-0000" });
        var order = await CreateAsync(_admin, "sr-order", new() { [o["no"]] = "O-1", [o["partner"]] = partner });

        _app.HookMethods = [nameof(IRecordRepository.ListExistingAsync), nameof(IRecordRepository.ListVisibleIdsAsync), nameof(IRecordRepository.ListInScopeAsync)];
        _app.AfterScopeCheck = (partner, () => Change(partner, Sales, new() { [p["name"]] = "公開對象" }, "公開對象"));
        var res = await _sales.GetAsync($"{Base}/records/{order}");
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        _app.AfterScopeCheck.Should().BeNull("掛鉤要真的在讀者路徑讀那筆對象時觸發");
        body.Should().NotContain("機密對象", "改主體前那筆還在範圍外，不能搬出它的舊名稱");
        JsonDocument.Parse(body).RootElement.GetProperty("references").GetProperty(o["partner"]).GetProperty("state").GetString()
            .Should().Be("restricted", "查詢當下不在範圍內");

        // 改完之後那筆已在業務範圍內：照新名稱顯示
        var after = await JsonOf(await _sales.GetAsync($"{Base}/records/{order}"));
        after.GetProperty("references").GetProperty(o["partner"]).GetProperty("title").GetString().Should().Be("公開對象");
    }

    /// <summary>
    /// 選參照後帶值（ReferenceFill）：驗證參照時對象在業務範圍內；驗證完立刻被改成管理員的、電話改成機密值。
    /// 帶值只能採帶範圍那次查詢的結果（範圍外 → 不帶），不能把範圍外的新電話複製到業務的訂單上。
    /// </summary>
    [Fact]
    public async Task Fill_copies_only_values_read_within_the_scope()
    {
        await OpenAsync();
        var p = await KeysAsync("sr-partner");
        var o = await KeysAsync("sr-order");
        var partner = await CreateAsync(_sales, "sr-partner", new() { [p["name"]] = "甲對象", [p["phone"]] = "公開電話" });

        _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync)];
        _app.AfterScopeCheck = (partner, () => Change(partner, "admin", new() { [p["phone"]] = "機密電話" }));
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/sr-order/records",
            new { values = new Dictionary<string, object?> { [o["no"]] = "S-1", [o["partner"]] = partner } });
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在驗證參照的那次查詢觸發");
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        body.Should().NotContain("機密電話");
        Text(await ValuesAsync((await JsonOf(res)).GetProperty("id").GetInt64()), o["phone"]).Should().BeNull("帶範圍重讀不到就不帶值，鎖定欄位存成空值");
    }

    /// <summary>
    /// #538 修正第一輪必修 1：更新既有訂單，把對象從甲改成乙；乙在驗證後、帶值前被移出業務範圍。
    /// 鎖定的電話不能留著甲的快照（變成「參照乙＋甲的電話」），要和參照一起換掉：重讀不到就存成空值（電話非必填）。
    /// </summary>
    [Fact]
    public async Task Fill_on_update_does_not_keep_the_old_snapshot_when_the_new_reference_leaves_the_scope()
    {
        await OpenAsync();
        var p = await KeysAsync("sr-partner");
        var o = await KeysAsync("sr-order");
        var first = await CreateAsync(_sales, "sr-partner", new() { [p["name"]] = "甲對象", [p["phone"]] = "甲電話" });
        var second = await CreateAsync(_sales, "sr-partner", new() { [p["name"]] = "乙對象", [p["phone"]] = "乙電話" });
        var order = await CreateAsync(_sales, "sr-order", new() { [o["no"]] = "S-3", [o["partner"]] = first });
        Text(await ValuesAsync(order), o["phone"]).Should().Be("甲電話", "對照：建立時帶出甲的電話");

        var current = await JsonOf(await _sales.GetAsync($"{Base}/records/{order}"));
        _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync)];
        _app.AfterScopeCheck = (second, () => Change(second, "admin", new() { [p["phone"]] = "機密電話" }));
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            rowVersion = current.GetProperty("rowVersion").GetString(),
            values = new Dictionary<string, object?> { [o["partner"]] = second }
        });
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在驗證新參照的那次查詢觸發");
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var values = await ValuesAsync(order);
        values.GetProperty(o["partner"]).GetInt64().Should().Be(second);
        Text(values, o["phone"]).Should().BeNull("參照已換成乙，不能留著甲的快照，也不能複製範圍外的值");
    }

    /// <summary>
    /// #538 修正第二輪必修：更新時同一筆參照以前導零字串送出（"000" + id，驗證視為有變、存檔正規化成同一個 id），
    /// 驗證後、帶值前對象被移出範圍。參照實際沒換，鎖定的電話要保留原快照，不能被清空，也不能換成範圍外的值。
    /// </summary>
    [Fact]
    public async Task Fill_keeps_the_snapshot_when_the_same_reference_is_sent_with_leading_zeros()
    {
        await OpenAsync();
        var p = await KeysAsync("sr-partner");
        var o = await KeysAsync("sr-order");
        var partner = await CreateAsync(_sales, "sr-partner", new() { [p["name"]] = "甲對象", [p["phone"]] = "甲電話" });
        var order = await CreateAsync(_sales, "sr-order", new() { [o["no"]] = "S-4", [o["partner"]] = partner });
        Text(await ValuesAsync(order), o["phone"]).Should().Be("甲電話", "對照：建立時帶出甲的電話");

        var current = await JsonOf(await _sales.GetAsync($"{Base}/records/{order}"));
        _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync)];
        _app.AfterScopeCheck = (partner, () => Change(partner, "admin", new() { [p["phone"]] = "機密電話" }));
        var res = await _sales.PutAsJsonAsync($"{Base}/records/{order}", new
        {
            rowVersion = current.GetProperty("rowVersion").GetString(),
            values = new Dictionary<string, object?> { [o["partner"]] = "000" + partner }
        });
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck.Should().BeNull("掛鉤要在驗證參照的那次查詢觸發");
        res.StatusCode.Should().Be(HttpStatusCode.OK, body);
        var values = await ValuesAsync(order);
        values.GetProperty(o["partner"]).GetInt64().Should().Be(partner, "前導零正規化成同一筆");
        Text(values, o["phone"]).Should().Be("甲電話", "參照沒換，鎖定快照維持原值");
    }

    /// <summary>
    /// 預設鏈經參照讀一層（DefaultChainFill）：驗證買方時在業務範圍內；驗證後被改成管理員的、電話改成機密值；
    /// 預設鏈第一次讀到它之後又被改回業務的。預設鏈只能採帶範圍那次查詢的結果，不能把範圍外時讀到的機密電話帶進訂單。
    /// </summary>
    [Fact]
    public async Task Default_chain_takes_only_values_read_within_the_scope()
    {
        await OpenAsync();
        var p = await KeysAsync("sr-partner");
        var o = await KeysAsync("sr-order");
        var buyer = await CreateAsync(_sales, "sr-partner", new() { [p["name"]] = "乙對象", [p["phone"]] = "公開電話" });

        var secondFired = false;
        _app.HookMethods = [nameof(IRecordRepository.ListVisibleIdsAsync)];
        _app.AfterScopeCheck = (buyer, () =>
        {
            Change(buyer, "admin", new() { [p["phone"]] = "機密電話" });
            _app.HookMethods = [nameof(IRecordRepository.GetAsync), nameof(IRecordRepository.ListInScopeAsync)];
            _app.AfterScopeCheck = (buyer, () =>
            {
                secondFired = true;
                Change(buyer, Sales, new() { [p["phone"]] = "公開電話二" });
            });
        });
        var res = await _sales.PostAsJsonAsync($"{Base}/modules/sr-order/records",
            new { values = new Dictionary<string, object?> { [o["no"]] = "S-2", [o["buyer"]] = buyer } });
        var body = await res.Content.ReadAsStringAsync();
        _app.AfterScopeCheck = null;
        secondFired.Should().BeTrue("第二個掛鉤要在預設鏈讀買方時觸發");
        res.StatusCode.Should().Be(HttpStatusCode.Created, body);
        body.Should().NotContain("機密電話");
        Text(await ValuesAsync((await JsonOf(res)).GetProperty("id").GetInt64()), o["buyerPhone"]).Should().NotBe("機密電話");
    }
}
