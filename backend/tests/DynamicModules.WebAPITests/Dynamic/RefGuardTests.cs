using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Data;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>缺口 F：參照目標狀態守衛（config.refGuard）。虛構情境：工作（草稿／就緒／完成）與只能掛在「就緒」工作上的紀錄。</summary>
[Trait("Category", "Postgres")]
public class RefGuardTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public RefGuardTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(int formatVersion = 5, string guard = """{ "field": "task.status", "in": ["ready"] }""", string guardedType = "reference", bool detail = false) => Build(formatVersion, guard, guardedType, guardedType == "reference" ? "\"refTarget\": { \"kind\": \"module\", \"key\": \"task\" }," : "", detail ? DetailModule(guard) : "");

    /// <summary>紀錄的明細：每列掛一個同樣受守衛的工作。</summary>
    private static string DetailModule(string guard) => $$"""
        ,
            { "code": "line", "key": "gate-line", "name": { "zh-TW": "紀錄明細" }, "kind": "standalone", "titleField": "text",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "note", "type": "reference", "label": { "zh-TW": "note" }, "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "note" } } },
                { "code": "text", "type": "text", "label": { "zh-TW": "text" }, "config": {} },
                { "code": "task", "type": "reference", "label": { "zh-TW": "lineTask" },
                  "config": { "refTarget": { "kind": "module", "key": "task" }, "refGuard": {{guard}} } } ] } ] }
        """;

    private static string Build(int formatVersion, string guard, string guardedType, string refTarget, string extraModules) => $$"""
        {
          "format": "formwright-app", "formatVersion": {{formatVersion}},
          "manifest": { "id": "gate-lite", "version": "1.0.0", "name": { "zh-TW": "守衛測試" } },
          "modules": [
            { "code": "task", "key": "gate-task", "name": { "zh-TW": "工作" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "name" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "status" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "ready", "label": { "zh-TW": "就緒" }, "color": null },
                               { "code": "done", "label": { "zh-TW": "完成" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true, "isFilterable": true } } ] } ] },
            { "code": "note", "key": "gate-note", "name": { "zh-TW": "紀錄" }, "kind": "standalone", "titleField": "text",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "collapsed": false, "columns": 2, "fields": [
                { "code": "text", "type": "text", "label": { "zh-TW": "text" }, "config": { "required": true } },
                { "code": "task", "type": "{{guardedType}}", "label": { "zh-TW": "task" },
                  "config": { {{refTarget}} "refGuard": {{guard}} } } ] } ] }{{extraModules}}
          ]
        }
        """;

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private async Task<HttpResponseMessage> Import(string json) => await _admin.PostAsync($"{Apps}/packages/import", Body(json));

    private async Task OpenPackage(string? json = null)
    {
        (await Import(json ?? Package())).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/gate-lite/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    private async Task<(string Name, string Status, Dictionary<string, string> StatusOptions)> TaskKeys()
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-task"));
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        string Key(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("key").GetString()!;
        var options = fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "status").GetProperty("options").EnumerateArray()
            .ToDictionary(o => o.GetProperty("label").GetProperty("zh-TW").GetString()!, o => o.GetProperty("value").GetString()!);
        return (Key("name"), Key("status"), options);
    }

    private async Task<(string Text, string Task)> NoteKeys()
    {
        var module = await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note"));
        var fields = module.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray()).ToList();
        string Key(string label) => fields.Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("key").GetString()!;
        return (Key("text"), Key("task"));
    }

    private async Task<long> CreateTask(string name, string statusLabel)
    {
        var (n, s, o) = await TaskKeys();
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/gate-task/records",
            new { values = new Dictionary<string, object?> { [n] = name, [s] = o[statusLabel] } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> CreateNote(string text, long task)
    {
        var (t, k) = await NoteKeys();
        return await _admin.PostAsJsonAsync($"{Base}/modules/gate-note/records", new { values = new Dictionary<string, object?> { [t] = text, [k] = task } });
    }

    private async Task<HttpResponseMessage> SetTaskStatus(long task, string statusLabel)
    {
        var (_, s, o) = await TaskKeys();
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{task}"));
        return await _admin.PutAsJsonAsync($"{Base}/records/{task}",
            new { values = new Dictionary<string, object?> { [s] = o[statusLabel] }, rowVersion = current.GetProperty("rowVersion").GetString() });
    }

    // ---- 套件驗證 ----

    [Fact]
    public async Task Package_RefGuard_NeedsFormatVersion5()
    {
        var res = await Import(Package(formatVersion: 4));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("refGuard");
    }

    [Theory]
    [InlineData("""{ "field": "task.status", "in": ["nope"] }""", "不是 task 的選項代號")]
    [InlineData("""{ "field": "task.name", "in": ["ready"] }""", "必須是 task 的下拉欄位")]
    [InlineData("""{ "field": "note.text", "in": ["ready"] }""", "必須是 task 的下拉欄位")]
    [InlineData("""{ "field": "task.status", "in": [] }""", "至少要列一個")]
    [InlineData("""{ "field": "task.status", "in": ["ready"], "extra": 1 }""", "不認得")]
    public async Task Package_BadRefGuard_IsRejected(string guard, string message)
    {
        var res = await Import(Package(guard: guard));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain(message);
    }

    [Fact]
    public async Task Package_RefGuardOnANonReferenceField_IsRejected()
    {
        var res = await Import(Package(guardedType: "text"));
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("參照欄位");
    }

    // ---- 執行 ----

    [Fact]
    public async Task Create_OnlyWhenTheTargetIsInAnAllowedState()
    {
        await OpenPackage();
        var draft = await CreateTask("草稿工作", "草稿");
        var ready = await CreateTask("就緒工作", "就緒");

        (await CreateNote("掛草稿", draft)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await CreateNote("掛就緒", ready)).StatusCode.Should().Be(HttpStatusCode.Created);
    }

    [Fact]
    public async Task Create_TargetInADisallowedState_SaysTheStateDoesNotMatch()
    {
        await OpenPackage();
        var draft = await CreateTask("草稿工作", "草稿");
        var res = await CreateNote("掛草稿", draft);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        var body = await res.Content.ReadAsStringAsync();
        body.Should().Contain("目標記錄的狀態不符，不能選").And.NotContain("不存在或無權選取");
    }

    /// <summary>
    /// VG-26（#554-4）：守衛整組條件的欄位都看得到才說「狀態不符」；任一欄位看不到（含布林條件，和哪一條先不成立無關）或記錄在範圍外時，
    /// 回應和目標已刪除相同。直接送、事件以系統身分帶入都一樣。
    /// </summary>
    [Theory]
    [InlineData("status")]
    [InlineData("flag")]
    [InlineData("scope")]
    public async Task VG26_GuardExplainedOnlyWhenEveryGuardFieldIsVisible(string hidden)
    {
        await OpenPackage();
        var flag = await AddField(_admin, "gate-task", "boolean");
        var status = long.Parse((await TaskKeys()).Status[2..]);
        VisibilityTestKit.Db(_app, db =>
        {
            var note = db.Set<Module>().Single(m => m.Key == "gate-note").Id;
            var field = db.Set<Field>().AsEnumerable().Single(f => f.ModuleId == note && f.Config.RefGuard is { Count: > 0 });
            field.Config = field.Config with { RefGuard = [.. field.Config.RefGuard!, new RefGuardConfig(flag.Id, []) { Eq = true }] };
        });
        var draft = await CreateTask("草稿工作", "草稿");          // 兩條都不成立
        var ready = await CreateTask("就緒工作", "就緒");          // 只有布林那條不成立
        var gone = await CreateTask("已刪工作", "就緒");
        var rv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{gone}"))).GetProperty("rowVersion").GetString()!;
        (await _admin.DeleteAsync($"{Base}/records/{gone}?rowVersion={Uri.EscapeDataString(rv)}")).StatusCode.Should().Be(HttpStatusCode.OK);
        var (text, task) = await NoteKeys();
        var push = await PushEventAsync();
        await GrantSalesRead("gate-note", add: true);
        await GrantSalesRead("gate-task");
        var sales = _app.AsUser("sales01");
        Task<HttpResponseMessage> Direct(long id) =>
            sales.PostAsJsonAsync($"{Base}/modules/gate-note/records", new { values = new Dictionary<string, object?> { [text] = "x", [task] = id } });

        foreach (var send in new[] { Direct, id => push(sales, id) })
        {
            (await VisibilityTestKit.OutcomeAsync(await send(draft))).Should().Contain("目標記錄的狀態不符，不能選");
            (await VisibilityTestKit.OutcomeAsync(await send(ready))).Should().Contain("目標記錄的狀態不符，不能選");
        }

        await GrantSalesRead("gate-task", hidden switch { "status" => status, "flag" => flag.Id, _ => null }, hidden == "scope" ? "own" : "all");
        var deleted = await VisibilityTestKit.OutcomeAsync(await Direct(gone));
        deleted.Should().StartWith("400").And.Contain("參照的資料不存在或無權選取");
        foreach (var id in new[] { draft, ready }) (await VisibilityTestKit.OutcomeAsync(await Direct(id))).Should().Be(deleted);
        var byEvent = await VisibilityTestKit.OutcomeAsync(await push(sales, draft));
        byEvent.Should().StartWith("400").And.Contain("參照的資料不存在或無權選取").And.NotContain("狀態不符");
        (await VisibilityTestKit.OutcomeAsync(await push(sales, ready))).Should().Be(byEvent);
    }

    /// <summary>另一個模組：修改時事件以系統身分建一筆紀錄，把來源的參照值帶進受守衛的欄位。</summary>
    private async Task<Func<HttpClient, long, Task<HttpResponseMessage>>> PushEventAsync()
    {
        var (text, task) = await NoteKeys();
        var module = await CreateModule(_admin);
        var reference = await AddField(_admin, module, "reference", new { refTarget = new { kind = "module", key = "gate-task" } });
        await Activate(_admin, module);
        _app.GrantBusinessGroups(module);
        var title = await TitleKey(_admin, module);
        var ev = await _admin.PostAsJsonAsync($"{Base}/events", new
        {
            key = "gate-push", name = new Dictionary<string, string> { ["zh-TW"] = "帶入" }, sourceModuleKey = module, active = true,
            definition = new
            {
                trigger = new { on = "update" },
                effects = new[]
                {
                    new
                    {
                        code = "mk", kind = "create", targetModuleKey = "gate-note",
                        set = new object[]
                        {
                            new { to = long.Parse(text[2..]), @const = "由事件" },
                            new { to = long.Parse(task[2..]), from = new { side = "header", fieldId = reference.Id } }
                        }
                    }
                }
            }
        });
        ev.StatusCode.Should().Be(HttpStatusCode.Created, await ev.Content.ReadAsStringAsync());
        return (client, id) => VisibilityTestKit.TouchAsync(_admin, client, module, title, reference.Key, id);
    }

    [Fact]
    public async Task Repointing_IsAlsoGuarded_ButUnchangedValuesAreNot()
    {
        await OpenPackage();
        var ready = await CreateTask("就緒工作", "就緒");
        var other = await CreateTask("另一個草稿", "草稿");
        var note = await JsonOf(await CreateNote("原本掛就緒", ready));
        var (text, taskKey) = await NoteKeys();
        var noteId = note.GetProperty("id").GetInt64();

        // 目標之後離開允許狀態：已存在的參照不受影響，其他欄位照常可改
        (await SetTaskStatus(ready, "完成")).StatusCode.Should().Be(HttpStatusCode.OK);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{noteId}"));
        var edit = await _admin.PutAsJsonAsync($"{Base}/records/{noteId}",
            new { values = new Dictionary<string, object?> { [text] = "改文字", [taskKey] = ready }, rowVersion = current.GetProperty("rowVersion").GetString() });
        edit.StatusCode.Should().Be(HttpStatusCode.OK, await edit.Content.ReadAsStringAsync());

        // 改選到不在允許狀態的目標被擋
        current = await JsonOf(await _admin.GetAsync($"{Base}/records/{noteId}"));
        var repoint = await _admin.PutAsJsonAsync($"{Base}/records/{noteId}",
            new { values = new Dictionary<string, object?> { [taskKey] = other }, rowVersion = current.GetProperty("rowVersion").GetString() });
        repoint.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Designer_RejectsAGuardWithABadFieldOrOption()
    {
        await OpenPackage();
        var note = await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note"));
        var block = note.GetProperty("blocks")[0].GetProperty("id").GetInt64();
        var task = await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-task"));
        var nameFieldId = task.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "name").GetProperty("id").GetInt64();

        var res = await _admin.PostAsJsonAsync($"{Base}/modules/gate-note/fields", new
        {
            blockId = block, type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "另一個任務" },
            config = new { refTarget = new { kind = "module", key = "gate-task" }, refGuard = new { fieldId = nameFieldId, optionIds = new[] { 1L } } }
        });
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadAsStringAsync()).Should().Contain("下拉欄位");
    }

    [Fact]
    public async Task Designer_SavingWithoutRefGuard_KeepsTheGuard()
    {
        await OpenPackage();
        var note = await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note"));
        var field = note.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "reference");
        var fieldId = field.GetProperty("id").GetInt64();
        var blockId = note.GetProperty("blocks")[0].GetProperty("id").GetInt64();

        // 設計器存檔：只改標籤，config 不帶 refGuard（設計器編不了守衛）
        var save = await _admin.PutAsJsonAsync($"{Base}/fields/{fieldId}", new
        {
            type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "所屬工作" }, blockId,
            config = new { refTarget = new { kind = "module", key = "gate-task" } }
        });
        save.StatusCode.Should().Be(HttpStatusCode.OK, await save.Content.ReadAsStringAsync());

        var after = (await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("id").GetInt64() == fieldId);
        after.GetProperty("config").TryGetProperty("refGuard", out var guard).Should().BeTrue();
        guard.ValueKind.Should().Be(JsonValueKind.Object);

        var draft = await CreateTask("草稿工作", "草稿");
        var text = note.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "text").GetProperty("key").GetString()!;
        var blocked = await _admin.PostAsJsonAsync($"{Base}/modules/gate-note/records", new
        {
            values = new Dictionary<string, object?> { [text] = "掛草稿", [field.GetProperty("key").GetString()!] = draft }
        });
        blocked.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Export_GuardOnADeactivatedOption_IsDropped_WithAWarning_AndTheFileReimports()
    {
        await OpenPackage();
        var (_, _, options) = await TaskKeys();
        var ready = options["就緒"]["opt_".Length..];
        (await _admin.PutAsJsonAsync($"{Base}/options/{ready}", new { label = new Dictionary<string, string> { ["zh-TW"] = "就緒" }, active = false }))
            .StatusCode.Should().Be(HttpStatusCode.OK);

        var res = await _admin.GetAsync($"{Apps}/gate-lite/export");
        res.StatusCode.Should().Be(HttpStatusCode.OK);
        var warnings = string.Join('|', await ExportWarningsAsync(_admin, "gate-lite"));
        warnings.Should().Contain("目標狀態守衛").And.Contain("匯入後不再限制目標狀態");
        var package = await JsonOf(res);
        package.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "note")
            .GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "reference").GetProperty("config")
            .TryGetProperty("refGuard", out _).Should().BeFalse();

        using var fresh = new TestApp();
        var admin = fresh.AsUser();
        (await admin.PostAsync($"{Apps}/packages/import", Body(package.GetRawText()))).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await admin.PostAsJsonAsync($"{Apps}/packages/gate-lite/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Export_KeepsTheGuard_AndTheRoundTripStillGuards()
    {
        await OpenPackage();
        var exported = await _admin.GetAsync($"{Apps}/gate-lite/export");
        exported.StatusCode.Should().Be(HttpStatusCode.OK);
        var package = await JsonOf(exported);
        package.GetProperty("formatVersion").GetInt32().Should().Be(AppPackageData.CurrentFormatVersion);
        var guarded = package.GetProperty("modules").EnumerateArray().Single(m => m.GetProperty("code").GetString() == "note")
            .GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("type").GetString() == "reference").GetProperty("config").GetProperty("refGuard");
        guarded.GetProperty("in").EnumerateArray().Should().HaveCount(1);
        guarded.GetProperty("field").GetString().Should().Contain(".");
    }

    // ---- 挑選清單（light）依來源欄位的守衛篩選 ----

    private async Task<(HttpStatusCode Status, List<string> Titles, int Total)> Light(HttpClient c, string query = "", string module = "gate-task")
    {
        var res = await c.GetAsync($"{Base}/modules/{module}/records/light{query}");
        if (res.StatusCode != HttpStatusCode.OK) return (res.StatusCode, [], 0);
        var page = await JsonOf(res);
        return (res.StatusCode, page.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToList(),
            page.GetProperty("total").GetInt32());
    }

    private static string Source(string module, string field) => $"?sourceModule={module}&sourceField={field}";

    private async Task<long> OpenWithThreeTasks()
    {
        await OpenPackage();
        await CreateTask("甲草稿", "草稿");
        await CreateTask("乙就緒", "就緒");
        await CreateTask("丙完成", "完成");
        return await CreateTask("丁就緒", "就緒");
    }

    private async Task<JsonElement> ModuleFields(string key) => await JsonOf(await _admin.GetAsync($"{Base}/modules/{key}"));

    private async Task<long> SalesGroupId() => (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray()
        .Single(g => g.GetProperty("key").GetString() == "sales").GetProperty("id").GetInt64();

    /// <summary>給業務群組模組的讀取權（可另隱藏一個欄位、限定資料範圍、加給新增權）。</summary>
    private async Task GrantSalesRead(string moduleKey, long? hiddenFieldId = null, string scope = "all", bool add = false)
    {
        var salesId = await SalesGroupId();
        var priv = new { read = true, add, edit = false, delete = false, printExport = false, pricing = false, approve = false };
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{moduleKey}/permissions", new
        {
            groups = new[] { new { groupId = salesId, privileges = priv, scope } },
            users = Array.Empty<object>(),
            fields = hiddenFieldId is { } id ? new object[] { new { fieldId = id, groupId = salesId, access = "hidden" } } : [],
            options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Light_WithTheSourceField_ListsOnlyAllowedTargets_WithKeywordAndPaging()
    {
        await OpenWithThreeTasks();
        var (_, task) = await NoteKeys();
        var source = Source("gate-note", task);

        var all = await Light(_admin);
        all.Titles.Should().BeEquivalentTo("甲草稿", "乙就緒", "丙完成", "丁就緒");

        var guarded = await Light(_admin, source);
        guarded.Status.Should().Be(HttpStatusCode.OK);
        guarded.Titles.Should().BeEquivalentTo("乙就緒", "丁就緒");
        guarded.Total.Should().Be(2);

        (await Light(_admin, source + "&keyword=草稿")).Total.Should().Be(0);
        (await Light(_admin, source + "&keyword=乙")).Titles.Should().Equal("乙就緒");

        var second = await Light(_admin, source + "&page=2&size=1");
        second.Total.Should().Be(2);
        second.Titles.Should().HaveCount(1);
    }

    private const string ReadyOrDone = """{ "field": "task.status", "in": ["ready", "done"] }""";

    [Fact]
    public async Task Light_GuardWithTwoOptions_ListsBoth_AndPagesThroughExactlyTheAllowedSet()
    {
        await OpenPackage(Package(guard: ReadyOrDone));
        await CreateTask("甲草稿", "草稿");
        await CreateTask("乙就緒", "就緒");
        await CreateTask("丙完成", "完成");
        await CreateTask("丁就緒", "就緒");
        var (_, task) = await NoteKeys();
        var source = Source("gate-note", task);

        var first = await Light(_admin, source + "&page=1&size=2");
        var second = await Light(_admin, source + "&page=2&size=2");

        first.Total.Should().Be(3);
        second.Total.Should().Be(3);
        first.Titles.Should().HaveCount(2);
        second.Titles.Should().HaveCount(1);
        first.Titles.Concat(second.Titles).Should().BeEquivalentTo("乙就緒", "丙完成", "丁就緒");
    }

    [Fact]
    public async Task Light_GuardValueMissingOrNotAnAllowedString_IsNotListed()
    {
        await OpenPackage(Package(guard: ReadyOrDone));
        var (_, status, options) = await TaskKeys();
        var ready = options["就緒"];
        await CreateTask("正常就緒", "就緒");
        await CreateTask("正常完成", "完成");
        // 寫入驗證擋得住這些值，直接改資料庫模擬舊資料；null 值代表整個鍵拿掉
        var broken = new Dictionary<string, string?>
        {
            ["缺鍵"] = null, ["空值"] = "null", ["空字串"] = "\"\"", ["數字"] = ready["opt_".Length..], ["布林"] = "true",
            ["陣列"] = $"[\"{ready}\"]", ["物件"] = $"{{\"value\":\"{ready}\"}}"
        };
        var ids = new Dictionary<long, string?>();
        foreach (var (title, raw) in broken) ids[await CreateTask(title, "就緒")] = raw;
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            foreach (var record in db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => ids.Keys.Contains(r.Id)).ToList())
            {
                var values = JsonNode.Parse(record.ValuesJson)!.AsObject();
                values.Remove(status);
                if (ids[record.Id] is { } raw) values[status] = raw == "null" ? null : JsonNode.Parse(raw);
                record.ValuesJson = values.ToJsonString();
            }
            db.SaveForTests();
        }
        var (_, task) = await NoteKeys();

        (await Light(_admin)).Total.Should().Be(2 + broken.Count, "對照：不帶來源時全部列出");
        var guarded = await Light(_admin, Source("gate-note", task));

        guarded.Status.Should().Be(HttpStatusCode.OK);
        guarded.Titles.Should().BeEquivalentTo("正常就緒", "正常完成");
        guarded.Total.Should().Be(2);
    }

    [Fact]
    public async Task Light_GuardedCandidates_AreStillLimitedToTheTargetsOwnerScope()
    {
        await OpenPackage();
        await GrantSalesRead("gate-task", scope: "own", add: true);
        await GrantSalesRead("gate-note");
        var sales = _app.AsUser("sales01");
        await CreateTask("管理員就緒", "就緒");
        var (name, status, options) = await TaskKeys();
        foreach (var (title, state) in new[] { ("業務就緒", "就緒"), ("業務草稿", "草稿") })
            (await sales.PostAsJsonAsync($"{Base}/modules/gate-task/records",
                new { values = new Dictionary<string, object?> { [name] = title, [status] = options[state] } }))
                .StatusCode.Should().Be(HttpStatusCode.Created);
        var (_, task) = await NoteKeys();

        var guarded = await Light(sales, Source("gate-note", task));

        guarded.Titles.Should().Equal("業務就緒");
        guarded.Total.Should().Be(1);
        (await Light(_admin, Source("gate-note", task))).Titles.Should().BeEquivalentTo(["管理員就緒", "業務就緒"], "對照：全部範圍看得到兩人的");
    }

    [Fact]
    public async Task Light_SourceFieldWithoutAGuard_ListsEverything()
    {
        await OpenWithThreeTasks();
        var (_, free, _) = await AddField(_admin, "gate-note", "reference", new { refTarget = new { kind = "module", key = "gate-task" } });

        (await Light(_admin, Source("gate-note", free))).Total.Should().Be(4);
    }

    [Fact]
    public async Task Light_BadSource_NeverWidensTheList()
    {
        await OpenWithThreeTasks();
        var (text, task) = await NoteKeys();
        foreach (var query in new[]
                 {
                     Source("gate-note", "f_999999"), Source("no-such-module", task), Source("gate-note", text), Source("gate-task", task),
                     "?sourceModule=gate-note", $"?sourceField={task}", "?sourceModule=&sourceField=", Source("gate-note", "")
                 })
            (await Light(_admin, query)).Status.Should().Be(HttpStatusCode.NotFound, query);

        // 欄位的參照目標不是這次查的模組
        (await Light(_admin, Source("gate-note", task), module: "gate-note")).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Light_SourceModuleTheCallerCannotRead_IsForbidden()
    {
        await OpenWithThreeTasks();
        await GrantSalesRead("gate-task");
        var (_, task) = await NoteKeys();
        var sales = _app.AsUser("sales01");

        (await Light(sales)).Status.Should().Be(HttpStatusCode.OK, "對照：目標模組讀得到");
        (await Light(sales, Source("gate-note", task))).Status.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Light_SourceFieldHiddenFromTheCaller_IsNotFound()
    {
        await OpenWithThreeTasks();
        var (_, task) = await NoteKeys();
        var fieldId = long.Parse(task["f_".Length..]);
        await GrantSalesRead("gate-task");
        await GrantSalesRead("gate-note");
        var sales = _app.AsUser("sales01");
        (await Light(sales, Source("gate-note", task))).Titles.Should().BeEquivalentTo(["乙就緒", "丁就緒"], "對照：看得到欄位時照守衛篩");

        await GrantSalesRead("gate-note", fieldId);

        (await Light(sales, Source("gate-note", task))).Status.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Light_GuardFieldNoLongerActive_ListsNothing()
    {
        await OpenWithThreeTasks();
        var (_, status, _) = await TaskKeys();
        var (_, task) = await NoteKeys();
        // 設計器擋守衛欄位停用，直接改資料庫模擬：和存檔驗證一樣 fail closed
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<Field>().Single(f => f.Id == long.Parse(status.Substring(2))).Status = FieldStatus.Inactive;
            db.SaveForTests();
        }

        var res = await Light(_admin, Source("gate-note", task));

        res.Status.Should().Be(HttpStatusCode.OK);
        res.Total.Should().Be(0);
    }

    [Fact]
    public async Task Light_SourceFieldInADetailModule_UsesTheParentsReadPermission()
    {
        (await Import(Package(detail: true))).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/gate-lite/open", new { });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        await CreateTask("甲草稿", "草稿");
        await CreateTask("乙就緒", "就緒");
        var line = await ModuleFields("gate-line");
        var task = line.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "lineTask").GetProperty("key").GetString()!;
        var sales = _app.AsUser("sales01");
        await GrantSalesRead("gate-task");

        (await Light(sales, Source("gate-line", task))).Status.Should().Be(HttpStatusCode.Forbidden, "表頭讀不到");

        await GrantSalesRead("gate-note");
        (await Light(sales, Source("gate-line", task))).Titles.Should().Equal("乙就緒");

        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note/schema"));
        schema.GetProperty("details")[0].GetProperty("fields").EnumerateArray()
            .Single(f => f.GetProperty("key").GetString() == task).GetProperty("reference").GetProperty("pickUrl").GetString()
            .Should().Be($"/modules/gate-task/records/light?sourceModule=gate-line&sourceField={task}");
    }

    [Fact]
    public async Task Schema_Guarded_Returns304_UntilTheGuardChanges()
    {
        await OpenPackage();
        var (_, task) = await NoteKeys();
        var (_, _, options) = await TaskKeys();
        async Task<HttpResponseMessage> Schema(string? ifNoneMatch = null)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, $"{Base}/modules/gate-note/schema");
            if (ifNoneMatch is not null) req.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
            return await _admin.SendAsync(req);
        }
        var first = await Schema();
        (await first.Content.ReadAsStringAsync()).Should().Contain("pickUrl");
        var etag = first.Headers.ETag!.ToString();
        (await Schema(etag)).StatusCode.Should().Be(HttpStatusCode.NotModified);

        var note = await ModuleFields("gate-note");
        var block = note.GetProperty("blocks")[0];
        var field = block.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == task);
        var guardFieldId = field.GetProperty("config").GetProperty("refGuard").GetProperty("fieldId").GetInt64();
        var save = await _admin.PutAsJsonAsync($"{Base}/fields/{field.GetProperty("id").GetInt64()}", new
        {
            type = "reference", label = new Dictionary<string, string> { ["zh-TW"] = "task" }, blockId = block.GetProperty("id").GetInt64(),
            config = new
            {
                refTarget = new { kind = "module", key = "gate-task" },
                refGuard = new { fieldId = guardFieldId, optionIds = new[] { long.Parse(options["完成"]["opt_".Length..]) } }
            }
        });
        save.StatusCode.Should().Be(HttpStatusCode.OK, await save.Content.ReadAsStringAsync());

        var changed = await Schema(etag);

        changed.StatusCode.Should().Be(HttpStatusCode.OK);
        changed.Headers.ETag!.ToString().Should().NotBe(etag);
    }

    [Fact]
    public async Task Schema_OnlyGuardedFieldsCarryAPickUrl_AndThePreviewCarriesNone()
    {
        await OpenPackage();
        var (_, task) = await NoteKeys();
        var (_, free, _) = await AddField(_admin, "gate-note", "reference", new { refTarget = new { kind = "module", key = "gate-task" } });

        static Dictionary<string, JsonElement> References(JsonElement schema) => schema.GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Where(f => f.TryGetProperty("reference", out var r) && r.ValueKind == JsonValueKind.Object)
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("reference"));

        var live = References(await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note/schema")));
        live[task].GetProperty("lightUrl").GetString().Should().Be("/modules/gate-task/records/light", "篩選用的挑選器不受守衛限制");
        live[task].GetProperty("pickUrl").GetString().Should().Be($"/modules/gate-task/records/light?sourceModule=gate-note&sourceField={task}");
        (live[free].TryGetProperty("pickUrl", out var none) && none.ValueKind != JsonValueKind.Null).Should().BeFalse();

        var preview = References(await JsonOf(await _admin.GetAsync($"{Base}/modules/gate-note/schema/preview")));
        (preview[task].TryGetProperty("pickUrl", out var p) && p.ValueKind != JsonValueKind.Null).Should().BeFalse("預覽不存資料，維持原行為");
    }
}
