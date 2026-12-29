using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g4b 審查 B2～B5（臨時套件，不靠內建積木包）：手動動作與排程要評估 when；action／schedule 的觸發結構鍵後端保護；
/// releaseSet 的 null 與形狀驗證；orderBy 與 releaseSet 的欄位納入依賴盤點。
/// </summary>
public sealed partial class AllocationCoreTests
{
    private const string OkWhen = """{ "all": [ { "field": "a-doc.ok", "op": "eq", "value": true } ] }""";

    /// <summary>申請單加「允許處理」「優先序」、保留二加「標記」；加一個有 when 的手動動作與一個排程（orderBy 優先序、resync 釋放寫標記）。</summary>
    private static string ManualPackage(string releaseSet = """[ { "to": "a-hold2.tag", "const": "釋放" } ]""")
    {
        var status = "{ \"code\": \"status\", \"type\": \"enum\"";
        var holdSelf = "\"config\": { \"readOnly\": true, \"refTarget\": { \"kind\": \"module\", \"key\": \"a-hold2\" } } }";
        var json = Package
            .Replace(status, """
                { "code": "ok", "type": "boolean", "label": { "zh-TW": "允許處理" }, "config": {} },
                { "code": "rank", "type": "decimal", "label": { "zh-TW": "優先序" }, "config": { "scale": 0 } },
                """ + status)
            .Replace(holdSelf, holdSelf + ", { \"code\": \"tag\", \"type\": \"text\", \"label\": { \"zh-TW\": \"標記\" }, \"config\": {} }")
            .Replace("\"events\": [ ", $$"""
                "events": [
                  { "code": "tal-hold-ok", "name": { "zh-TW": "允許才保留" }, "active": true, "source": "a-doc",
                    "trigger": { "on": "action", "from": ["draft"] }, "when": {{OkWhen}},
                    "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold", "key": "a-hold.doc",
                      "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "partial",
                      "set": [ { "to": "a-hold.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] },
                  { "code": "tal-hold-daily", "name": { "zh-TW": "每天保留" }, "active": true, "source": "a-doc",
                    "trigger": { "on": "schedule", "from": ["draft"], "at": "00:00", "orderBy": ["a-doc.rank"] }, "when": {{OkWhen}},
                    "amend": { "mode": "resync", "releaseSet": {{releaseSet}} },
                    "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold2", "key": "a-hold2.doc",
                      "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "partial",
                      "set": [ { "to": "a-hold2.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] },
                """);
        json.Should().Contain("a-doc.rank").And.Contain("\"tag\"").And.Contain("\"ok\"");
        return json;
    }

    private async Task SetDocAsync(long doc, string label, object value)
    {
        var keys = await FieldsByLabel(_admin, Doc);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        var res = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object?> { [keys[label]] = value }, rowVersion = current.GetProperty("rowVersion").GetString()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    private async Task<List<string>> ActionKeysAsync(long doc) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"))).TryGetProperty("actions", out var a) && a.ValueKind == JsonValueKind.Array
            ? a.EnumerateArray().Select(x => x.GetProperty("event").GetString()!).ToList()
            : [];

    private Task<decimal> Available2Async(long thing) => AvailableOfAsync(Hold2, thing);

    private async Task<decimal> AvailableOfAsync(string ledger, long thing) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{ledger}/available?dims={thing}"))).GetProperty("available").GetDecimal();

    private async Task RunScheduleAsync()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var runner = SchedulerTestKit.Runner(_app, clock, [_app.Services.GetServices<IScheduledJob>().Single(j => j.Key == "event.schedule")]);
        await runner.EnsureJobsAsync(CancellationToken.None);
        await runner.TickAsync(CancellationToken.None);
    }

    private void UpdateEventDb(string key, Func<EventDefinition, EventDefinition> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var e = db.Set<ModuleEvent>().Single(x => x.Key == key);
        e.Definition = change(e.Definition);
        db.SaveChanges();
    }

    // ---- B2 ----

    [Fact]
    public async Task B2_Action_WhenFalse_NotListed_Post409_WhenTrue_Claims()
    {
        var thing = await SetupAsync(ManualPackage());
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4), ("允許處理", false));

        (await ActionKeysAsync(doc)).Should().NotContain("tal-hold-ok", "when 不成立不列按鈕");
        var denied = await _admin.PostAsync($"{Base}/records/{doc}/actions/tal-hold-ok", null);
        denied.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(denied));
        (await Body(denied)).Should().Contain("EventActionNotAllowed");
        (await AvailableAsync(thing)).Should().Be(10m);

        await SetDocAsync(doc, "允許處理", true);
        (await ActionKeysAsync(doc)).Should().Contain("tal-hold-ok");
        var ok = await _admin.PostAsync($"{Base}/records/{doc}/actions/tal-hold-ok", null);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await Body(ok));
        (await AvailableAsync(thing)).Should().Be(6m);
    }

    [Fact]
    public async Task B2_Schedule_OnlyRecordsWhereWhenHolds()
    {
        var thing = await SetupAsync(ManualPackage());
        await CreateAsync(Doc, ("物件", thing), ("數量", 3), ("允許處理", false));
        await CreateAsync(Doc, ("物件", thing), ("數量", 2), ("允許處理", true));

        await RunScheduleAsync();

        (await Available2Async(thing)).Should().Be(8m, "只佔允許處理的 2，不佔 3");
        using var scope = _app.Services.CreateScope();
        var run = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<EventScheduleRun>().AsNoTracking().Single(r => r.EventKey == "tal-hold-daily");
        (run.Processed, run.Failed).Should().Be((1, 0));
    }

    /// <summary>VG-48（vg1 T-03）：排程的訊息只進執行紀錄，帶完整原因，欄位錯誤（400，Message 是 null）也要寫進去。</summary>
    [Fact]
    public async Task VG48_ScheduleFailure_RecordsTheFieldError()
    {
        var thing = await SetupAsync(ManualPackage());
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 2), ("允許處理", true));
        VisibilityTestKit.Db(_app, db =>
        {
            var effect = db.Set<ModuleEvent>().Single(x => x.Key == "tal-hold-daily").Definition.Effects[0];
            var hold = db.Set<Module>().Single(m => m.Key == effect.TargetModuleKey).Id;
            var note = db.Set<Field>().Where(f => f.ModuleId == hold && f.Type == FieldType.Text).OrderBy(f => f.Id).First();
            note.Config = note.Config with { Required = true };
        });

        await RunScheduleAsync();

        using var scope = _app.Services.CreateScope();
        var run = scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<EventScheduleRun>().AsNoTracking().Single(r => r.EventKey == "tal-hold-daily");
        run.Failed.Should().Be(1);
        run.LastError.Should().StartWith($"記錄 {doc}：").And.Contain("此欄位必填");
    }

    [Fact]
    public async Task B2_WhenUnparsable_FailsClosed_ActionAndSchedule()
    {
        var thing = await SetupAsync(ManualPackage());
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4), ("允許處理", true));
        var broken = JsonSerializer.SerializeToElement(JsonNode.Parse("""{ "all": [ { "field": 999999999, "op": "eq", "value": true } ] }"""));
        UpdateEventDb("tal-hold-ok", d => d with { When = broken });
        UpdateEventDb("tal-hold-daily", d => d with { When = broken });

        (await ActionKeysAsync(doc)).Should().NotContain("tal-hold-ok");
        (await _admin.PostAsync($"{Base}/records/{doc}/actions/tal-hold-ok", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await RunScheduleAsync();
        (await AvailableAsync(thing)).Should().Be(10m);
        (await Available2Async(thing)).Should().Be(10m, "條件解析不了不執行");
    }

    /// <summary>複審 C1：只有缺省或 null 是無條件；存量 when 是其他非物件（false、[]、字串、數字）一律當不成立。</summary>
    [Theory]
    [InlineData("false")]
    [InlineData("[]")]
    [InlineData("\"x\"")]
    [InlineData("3")]
    public async Task C1_WhenNotObject_FailsClosed_ActionAndSchedule(string raw)
    {
        var thing = await SetupAsync(ManualPackage());
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4), ("允許處理", true));
        var broken = JsonDocument.Parse(raw).RootElement.Clone();
        UpdateEventDb("tal-hold-ok", d => d with { When = broken });
        UpdateEventDb("tal-hold-daily", d => d with { When = broken });

        (await ActionKeysAsync(doc)).Should().NotContain("tal-hold-ok");
        (await _admin.PostAsync($"{Base}/records/{doc}/actions/tal-hold-ok", null)).StatusCode.Should().Be(HttpStatusCode.Conflict);
        await RunScheduleAsync();
        (await AvailableAsync(thing)).Should().Be(10m);
        (await Available2Async(thing)).Should().Be(10m, $"when: {raw} 不是條件物件，不執行");
    }

    // ---- B3 ----

    private async Task<HttpResponseMessage> PutEventAsync(string key, Action<JsonObject> change)
    {
        var stored = await EventAsync(key);
        var body = new JsonObject
        {
            ["key"] = key, ["name"] = stored["name"]!.DeepClone(), ["sourceModuleKey"] = stored["sourceModuleKey"]!.DeepClone(),
            ["active"] = stored["active"]!.DeepClone(), ["definition"] = stored["definition"]!.DeepClone()
        };
        change(body);
        return await _admin.PutAsJsonAsync($"{Base}/events/{key}", body);
    }

    private static JsonObject Trigger(JsonObject body) => body["definition"]!["trigger"]!.AsObject();

    [Fact]
    public async Task B3_ManualTriggerKeys_OmittedKept_ChangedRejected_ScheduleAtEditable()
    {
        await SetupAsync(ManualPackage());
        var schedule = (await EventAsync("tal-hold-daily"))["definition"]!["trigger"]!.AsObject();
        var action = (await EventAsync("tal-hold-ok"))["definition"]!["trigger"]!.AsObject();

        // 沒帶 from、orderBy：保留；at 可改
        var omitted = await PutEventAsync("tal-hold-daily", b => { var t = Trigger(b); t.Remove("fromStates"); t.Remove("orderBy"); t["at"] = "07:30"; });
        omitted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(omitted));
        var after = (await EventAsync("tal-hold-daily"))["definition"]!["trigger"]!.AsObject();
        after["fromStates"]!.ToJsonString().Should().Be(schedule["fromStates"]!.ToJsonString());
        after["orderBy"]!.ToJsonString().Should().Be(schedule["orderBy"]!.ToJsonString());
        after["at"]!.GetValue<string>().Should().Be("07:30");

        var actionOmitted = await PutEventAsync("tal-hold-ok", b => Trigger(b).Remove("fromStates"));
        actionOmitted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(actionOmitted));
        (await EventAsync("tal-hold-ok"))["definition"]!["trigger"]!["fromStates"]!.ToJsonString().Should().Be(action["fromStates"]!.ToJsonString(),
            "沒帶 from 不能擴大成任一狀態");

        // 明確改變：拒絕
        var sent = (await FieldAsync(Doc, "狀態")).GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已送出").GetProperty("id").GetInt64();
        var rank = (await FieldAsync(Doc, "數量")).GetProperty("id").GetInt64();
        foreach (var (key, change) in new (string, Action<JsonObject>)[]
                 {
                     ("tal-hold-daily", t => t["fromStates"] = new JsonArray(sent)),
                     ("tal-hold-daily", t => t["orderBy"] = new JsonArray(rank)),
                     ("tal-hold-daily", t => t["orderBy"] = new JsonArray()),
                     ("tal-hold-daily", t => t["on"] = "action"),
                     ("tal-hold-ok", t => t["fromStates"] = new JsonArray(sent)),
                     ("tal-hold-ok", t => t["on"] = "create"),
                     ("tal-claim", t => { t["on"] = "action"; t.Remove("toState"); }),
                 })
        {
            var res = await PutEventAsync(key, b => change(Trigger(b)));
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, $"{key}: {await Body(res)}");
        }
        (await EventAsync("tal-hold-daily"))["definition"]!["trigger"]!.ToJsonString().Should().Be(after.ToJsonString());
        (await EventAsync("tal-claim"))["definition"]!["trigger"]!["on"]!.GetValue<string>().Should().Be("transition");
    }

    // ---- B4 ----

    [Theory]
    [InlineData("[ null ]", "amend.releaseSet[0]")]
    [InlineData("""[ { "to": "a-hold2.tag" } ]""", "amend.releaseSet[0]")]
    [InlineData("""[ { "to": "a-hold2.tag", "from": { "side": "header", "field": "a-doc.no" } } ]""", "amend.releaseSet[0]")]
    public async Task B4_Package_ReleaseSetNullOrNotConst_Rejected400WithPath(string releaseSet, string path)
    {
        var res = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(ManualPackage(releaseSet), Encoding.UTF8, "application/json"));
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain(path);
    }

    [Fact]
    public async Task B4_DesignerCreate_ReleaseSetNull_Rejected400WithPath()
    {
        await SetupAsync(ManualPackage());
        var copy = await EventAsync("tal-hold-daily");
        copy["key"] = "tal-hold-copy";
        copy["definition"]!["amend"]!["releaseSet"] = new JsonArray((JsonNode?)null);
        var res = await _admin.PostAsJsonAsync($"{Base}/events", copy);
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("definition.amend.releaseSet[0]");
    }

    // ---- B5 ----

    [Theory]
    [InlineData(Doc, "優先序")]
    [InlineData(Hold2, "標記")]
    public async Task B5_OrderByAndReleaseSetFields_CannotDeactivateOrDelete(string module, string label)
    {
        await SetupAsync(ManualPackage());
        var deactivate = await DeactivateAsync(module, label);
        deactivate.IsSuccessStatusCode.Should().BeFalse(await Body(deactivate));
        (await Body(deactivate)).Should().Contain("每天保留");

        // 繞過停用守衛（直接改資料庫）後刪除仍被依賴盤點擋下
        var id = (await FieldAsync(module, label)).GetProperty("id").GetInt64();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<Field>().Single(f => f.Id == id).Status = FieldStatus.Inactive;
            db.SaveChanges();
        }
        var preview = await _admin.GetAsync($"{Base}/fields/{id}/delete-check");
        var body = await Body(preview);
        var check = await JsonOf(preview);
        check.GetProperty("canDelete").GetBoolean().Should().BeFalse(body);
        check.GetProperty("blockers").EnumerateArray().Select(b => b.TryGetProperty("name", out var n) ? n.GetString() : null).Should().Contain("每天保留", body);
        var delete = await _admin.DeleteAsync($"{Base}/fields/{id}?purged=0");
        delete.IsSuccessStatusCode.Should().BeFalse(await Body(delete));
    }
}
