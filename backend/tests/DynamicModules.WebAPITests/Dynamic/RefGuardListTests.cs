using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.TestSupport;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>tx1a §8.9：參照守衛多條件（陣列，全部成立），每項是下拉 in 或布林 eq。虛構情境：工作（狀態＋是否啟用）與掛在工作上的紀錄。</summary>
[Trait("Category", "Postgres")]
public class RefGuardListTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public RefGuardListTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string ReadyAndActive = """[ { "field": "task.status", "in": ["ready"] }, { "field": "task.active", "eq": true } ]""";

    private static string Package(string guard, int formatVersion = 23) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "gate-list", "version": "1.0.0", "name": { "zh-TW": "守衛陣列測試" } },
          "modules": [
            { "code": "task", "key": "gl-task", "name": { "zh-TW": "工作" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "ready", "label": { "zh-TW": "就緒" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } },
                { "code": "active", "type": "boolean", "label": { "zh-TW": "active" }, "config": {} } ] } ] },
            { "code": "note", "key": "gl-note", "name": { "zh-TW": "紀錄" }, "kind": "standalone", "titleField": "text",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "text", "type": "text", "label": { "zh-TW": "text" }, "config": { "required": true } },
                { "code": "task", "type": "reference", "label": { "zh-TW": "task" },
                  "config": { "refTarget": { "kind": "module", "key": "task" }, "refGuard": {{guard}} } } ] } ] }
          ]
        }
        """;

    private async Task<HttpResponseMessage> Import(string json) =>
        await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task Open(string guard = ReadyAndActive)
    {
        (await Import(Package(guard))).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/gate-list/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private async Task<Dictionary<string, string>> Keys(string module)
    {
        var fields = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray());
        return fields.ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
    }

    private async Task<long> Task(string name, bool ready, bool? active)
    {
        var k = await Keys("gl-task");
        var status = (await JsonOf(await _admin.GetAsync($"{Base}/modules/gl-task"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("type").GetString() == "enum")
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == (ready ? "就緒" : "草稿"))
            .GetProperty("value").GetString();
        var values = new Dictionary<string, object?> { [k["name"]] = name, [k["status"]] = status };
        if (active is { } a) values[k["active"]] = a;
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/gl-task/records", new { values });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> Note(long task)
    {
        var k = await Keys("gl-note");
        return await _admin.PostAsJsonAsync($"{Base}/modules/gl-note/records", new { values = new Dictionary<string, object?> { [k["text"]] = "n", [k["task"]] = task } });
    }

    private async Task<List<string>> Light()
    {
        var k = await Keys("gl-note");
        var res = await _admin.GetAsync($"{Base}/modules/gl-task/records/light?sourceModule=gl-note&sourceField={k["task"]}");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        return (await JsonOf(res)).GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToList();
    }

    // ---- 套件驗證 ----

    [Theory]
    [InlineData("""[ { "field": "task.name", "eq": true } ]""", "必須是 task 的布林欄位")]
    [InlineData("""[ { "field": "task.active", "in": ["ready"] } ]""", "必須是 task 的下拉欄位")]
    [InlineData("""[ { "field": "task.active", "eq": "yes" } ]""", "布林條件只收 true 或 false")]
    [InlineData("""[ { "field": "task.active", "eq": true, "in": ["ready"] } ]""", "布林條件只收 true 或 false")]
    [InlineData("[]", "陣列要有 1 到 5 個條件")]
    [InlineData("""[ 1 ]""", "陣列的每一項要是物件")]
    [InlineData("""[ { "field": "task.active", "eq": true, "extra": 1 } ]""", "不認得")]
    [InlineData("\"x\"", "要是物件或物件陣列")]
    public async Task Package_BadGuardList_IsRejected(string guard, string message)
    {
        var res = await Import(Package(guard));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(message);
    }

    [Fact]
    public async Task Package_MoreThanFiveConditions_IsRejected()
    {
        var six = "[" + string.Join(",", Enumerable.Repeat("""{ "field": "task.active", "eq": true }""", 6)) + "]";
        var res = await Import(Package(six));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("陣列要有 1 到 5 個條件");
    }

    [Fact]
    public async Task Package_GuardList_NeedsFormat23()
    {
        var res = await Import(Package(ReadyAndActive, formatVersion: 22));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("formatVersion 23 才支援");
    }

    // ---- 執行：全部成立 ----

    [Fact]
    public async Task Save_AllConditionsMustHold()
    {
        await Open();
        var good = await Task("ok", ready: true, active: true);
        var inactive = await Task("off", ready: true, active: false);
        var draft = await Task("draft", ready: false, active: true);
        var unset = await Task("unset", ready: true, active: null);

        (await Note(good)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Note(inactive)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Note(draft)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Note(unset)).StatusCode.Should().Be(HttpStatusCode.BadRequest, "布林沒有值視同否，eq true 不成立");
    }

    [Fact]
    public async Task BooleanFalse_MatchesUnsetValue()
    {
        await Open("""[ { "field": "task.active", "eq": false } ]""");
        var unset = await Task("unset", ready: false, active: null);
        var off = await Task("off", ready: false, active: false);
        var on = await Task("on", ready: false, active: true);

        (await Note(unset)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Note(off)).StatusCode.Should().Be(HttpStatusCode.Created);
        (await Note(on)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await Light()).Should().BeEquivalentTo("unset", "off");
    }

    [Fact]
    public async Task Light_PickerListsOnlyTargetsPassingEveryCondition()
    {
        await Open();
        await Task("ok", ready: true, active: true);
        await Task("off", ready: true, active: false);
        await Task("draft", ready: false, active: true);
        await Task("unset", ready: true, active: null);

        (await Light()).Should().BeEquivalentTo("ok");
    }

    // ---- 匯出入 ----

    [Fact]
    public async Task Export_KeepsTheList_AndTheRoundTripStillGuards()
    {
        await Open();
        var exported = await _admin.GetAsync($"{Apps}/gate-list/export");
        exported.StatusCode.Should().Be(HttpStatusCode.OK);
        var package = await JsonOf(exported);
        var guard = package.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "note")
            .GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "reference").GetProperty("config").GetProperty("refGuard");
        guard.ValueKind.Should().Be(JsonValueKind.Array);
        guard.GetArrayLength().Should().Be(2);
        guard.EnumerateArray().Select(g => g.TryGetProperty("eq", out _)).Should().Equal(false, true);

        using var fresh = new TestApp();
        var admin = fresh.AsUser();
        (await admin.PostAsync($"{Apps}/packages/import", new StringContent(package.GetRawText(), Encoding.UTF8, "application/json")))
            .StatusCode.Should().Be(HttpStatusCode.Created);
    }
}
