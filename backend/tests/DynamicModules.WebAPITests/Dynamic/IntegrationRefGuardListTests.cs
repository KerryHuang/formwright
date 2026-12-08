using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// tx1a §8.9、§8.3 的整合欄位版本：跨套件的參照欄位帶 refGuard 陣列（下拉 in＋布林 eq）與 defaultChain 的 flagged、onCreateOnly。
/// 虛構情境：夥伴套件 hub 的工作（狀態、是否啟用、是否預設），擁有者 shop 的紀錄經整合參照工作。
/// </summary>
[Trait("Category", "Postgres")]
public class IntegrationRefGuardListTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public IntegrationRefGuardListTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Hub = """
        {
          "format": "formwright-app", "formatVersion": 23,
          "manifest": { "id": "hub", "version": "1.0.0", "name": { "zh-TW": "夥伴" } },
          "modules": [
            { "code": "task", "key": "hub-task", "name": { "zh-TW": "工作" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "open", "label": { "zh-TW": "開放" }, "color": null }, { "code": "closed", "label": { "zh-TW": "結束" }, "color": null } ],
                  "config": { "defaultValue": "opt_open", "required": true } },
                { "code": "active", "type": "boolean", "label": { "zh-TW": "active" }, "config": {} },
                { "code": "isDefault", "type": "boolean", "label": { "zh-TW": "isDefault" }, "config": {} } ] } ] }
          ]
        }
        """;

    private static string Shop(string guard, int formatVersion = 23, string chain = """[ { "flagged": "hub/task.isDefault", "onCreateOnly": true } ]""") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "shop", "version": "1.0.0", "name": { "zh-TW": "店" }, "requires": { "apps": [ { "id": "hub", "modules": ["task"] } ] } },
          "integrations": [ { "code": "withHub", "name": { "zh-TW": "串接" }, "with": [ { "id": "hub", "modules": ["task"] } ],
            "fields": [ { "module": "note", "block": "main", "code": "task", "type": "reference", "label": { "zh-TW": "工作" },
              "config": { "refTarget": { "kind": "module", "app": "hub", "key": "task" }, "refGuard": {{guard}}, "defaultChain": {{chain}} } } ] } ],
          "modules": [
            { "code": "note", "key": "shop-note", "name": { "zh-TW": "紀錄" }, "kind": "standalone", "titleField": "text",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "text", "type": "text", "label": { "zh-TW": "text" }, "config": { "required": true } } ] } ] }
          ]
        }
        """;

    private const string Guard = """[ { "field": "hub/task.status", "in": ["open"] }, { "field": "hub/task.active", "eq": true } ]""";

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task Open(string shop)
    {
        (await Import(Hub)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await _admin.PostAsJsonAsync($"{Apps}/packages/hub/open", new { })).StatusCode.Should().Be(HttpStatusCode.Created);
        var imported = await Import(shop);
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/shop/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        (await _admin.PutAsJsonAsync($"{Apps}/shop/integrations/withHub", new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        var detail = await JsonOf(await _admin.GetAsync($"{Apps}/shop"));
        detail.GetProperty("integrations")[0].GetProperty("installed").GetBoolean().Should().BeTrue(detail.GetRawText());
    }

    private async Task<Dictionary<string, string>> Keys(string module)
    {
        var fields = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray());
        return fields.ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
    }

    private async Task<long> Task(string name, string status, bool? active, bool isDefault)
    {
        var k = await Keys("hub-task");
        var statusValue = (await JsonOf(await _admin.GetAsync($"{Base}/modules/hub-task"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("type").GetString() == "enum")
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == status)
            .GetProperty("value").GetString();
        var values = new Dictionary<string, object?> { [k["name"]] = name, [k["status"]] = statusValue, [k["isDefault"]] = isDefault };
        if (active is { } a) values[k["active"]] = a;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/hub-task/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> Note(long? task)
    {
        var k = await Keys("shop-note");
        var values = new Dictionary<string, object?> { [k["text"]] = "n" };
        if (task is { } t) values[k["工作"]] = t;
        return await _admin.PostAsJsonAsync($"{Base}/modules/shop-note/records", new { values });
    }

    // ---- 套件驗證 ----

    [Theory]
    [InlineData("""[ { "field": "hub/task.active", "eq": "yes" } ]""", "布林條件只收 true 或 false")]
    [InlineData("""[ { "field": "other/task.active", "eq": true } ]""", "要是參照目標模組的欄位")]
    [InlineData("""[ { "field": "hub/task.status", "in": [] } ]""", "至少要列一個允許的狀態")]
    [InlineData("[]", "陣列要有 1 到 5 個條件")]
    [InlineData("""[ { "field": "hub/task.active", "eq": true, "x": 1 } ]""", "不認得")]
    public async Task Package_BadIntegrationGuard_IsRejected(string guard, string message)
    {
        (await Import(Hub)).StatusCode.Should().Be(HttpStatusCode.Created);
        var res = await Import(Shop(guard));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(message);
    }

    [Fact]
    public async Task Package_GuardArrayOrFlagged_NeedsFormat23()
    {
        var res = await Import(Shop(Guard, formatVersion: 22, chain: "[]"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 23");
        var flagged = await Import(Shop("""{ "field": "hub/task.status", "in": ["open"] }""", formatVersion: 22));
        flagged.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Package_MoreThanFiveConditions_IsRejected()
    {
        var six = "[" + string.Join(",", Enumerable.Repeat("""{ "field": "hub/task.active", "eq": true }""", 6)) + "]";
        var res = await Import(Shop(six));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("陣列要有 1 到 5 個條件");
    }

    // ---- 執行 ----

    [Fact]
    public async Task Integration_AllConditionsHold_AndFlaggedDefault()
    {
        await Open(Shop(Guard));
        var good = await Task("ok", "開放", true, isDefault: true);
        var inactive = await Task("off", "開放", false, isDefault: false);
        var closed = await Task("closed", "結束", true, isDefault: false);

        (await Note(good)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Note(inactive)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Note(closed)).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // 沒選：flagged 帶出唯一通過守衛的預設工作
        var created = await Note(null);
        created.StatusCode.Should().Be(HttpStatusCode.Created, await created.Content.ReadAsStringAsync());
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        var values = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        values.GetProperty((await Keys("shop-note"))["工作"]).GetInt64().Should().Be(good);
    }

    [Fact]
    public async Task Integration_FlaggedDefaultFailingTheGuard_IsNotUsed()
    {
        await Open(Shop(Guard));
        await Task("closed-default", "結束", true, isDefault: true);
        var created = await Note(null);
        created.StatusCode.Should().Be(HttpStatusCode.Created);
        var id = (await JsonOf(created)).GetProperty("id").GetInt64();
        var values = (await JsonOf(await _admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values");
        (values.TryGetProperty((await Keys("shop-note"))["工作"], out var v) ? v.ValueKind : JsonValueKind.Null).Should().Be(JsonValueKind.Null);
    }
}
