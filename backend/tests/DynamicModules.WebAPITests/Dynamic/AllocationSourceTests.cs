using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p3 K-10（佔用不鎖來源）與守衛 AllocationSourceInUse，不開任何內建積木包（鐵則 4、T-P57 第 4～6 步、T-P58 的核心部分）。
/// 臨時套件 test-alsrc：物件、存量（餘額）、保留（佔用，鍵指向申請單）、申請單（草稿可改；動作「先保留」不鎖來源、
/// 「先保留（鎖）」照預設鎖來源、「放掉」釋放）。全部虛構，不放進 backend/apps/。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AllocationSourceTests : IDisposable
{
    private const string Thing = "tas-thing", Stock = "tas-stock", Hold = "tas-hold", Doc = "tas-doc";
    private const string Viewer = "sales01";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public AllocationSourceTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(int format = 40, string locksSource = "\"locksSource\": false, ") => $$"""
        {
          "format": "formwright-app", "formatVersion": {{format}},
          "manifest": { "id": "test-alsrc", "version": "1.0.0", "name": { "zh-TW": "佔用不鎖來源（測試）" } },
          "groups": [],
          "modules": [
            { "code": "a-thing", "key": "{{Thing}}", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } } ] } ] },
            { "code": "a-stock", "key": "{{Stock}}", "name": { "zh-TW": "存量" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "required": true, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "a-stock" } } } ] } ] },
            { "code": "a-doc", "key": "{{Doc}}", "name": { "zh-TW": "申請單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "autonumber", "label": { "zh-TW": "單號" }, "config": { "format": "AS-{0000}" } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ] },
            { "code": "a-hold", "key": "{{Hold}}", "name": { "zh-TW": "保留" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "doc", "type": "reference", "label": { "zh-TW": "申請單" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "a-doc" }, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "a-hold" } } } ] } ] }
          ],
          "workflows": [ { "module": "a-doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" } ], "transitions": [] } ],
          "events": [
            { "code": "tas-hold-now", "name": { "zh-TW": "先保留" }, "active": true, "source": "a-doc",
              "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold", "key": "a-hold.doc", {{locksSource}}
                "inUseHint": { "zh-TW": "要換物件，請先按「放掉」", "en-US": "To switch, release it first" },
                "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "partial",
                "set": [ { "to": "a-hold.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] },
            { "code": "tas-hold-lock", "name": { "zh-TW": "先保留（鎖）" }, "active": true, "source": "a-doc",
              "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold", "key": "a-hold.doc",
                "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "partial",
                "set": [ { "to": "a-hold.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] },
            { "code": "tas-let-go", "name": { "zh-TW": "放掉" }, "active": true, "source": "a-doc",
              "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ { "code": "release", "kind": "release", "target": "a-hold", "key": "a-hold.doc", {{locksSource}}
                "set": [ { "to": "a-hold.note", "const": "釋放" } ] } ] } ],
          "ledgers": [
            { "module": "a-stock", "reversalField": "a-stock.reverses", "negate": ["a-stock.qty"], "swap": [],
              "balance": { "qty": "a-stock.qty", "dims": ["a-stock.thing"] } },
            { "module": "a-hold", "reversalField": "a-hold.reverses", "negate": ["a-hold.qty"], "swap": [],
              "allocation": { "of": "a-stock", "qty": "a-hold.qty", "dims": ["a-hold.thing"], "guard": { "severity": "warn" } } } ]
        }
        """;

    private async Task<(long Thing, long Other)> SetupAsync(string? package = null)
    {
        var imported = await _admin.PostAsync($"{Base}/apps/packages/import", new StringContent(package ?? Package(), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Base}/apps/packages/test-alsrc/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var thing = await CreateAsync(Thing, ("名稱", "測試物件"));
        var other = await CreateAsync(Thing, ("名稱", "替代物件"));
        await CreateAsync(Stock, ("物件", thing), ("數量", 10), ("說明", "期初"));
        return (thing, other);
    }

    private async Task<long> CreateAsync(string module, params (string Label, object Value)[] values)
    {
        var keys = await FieldsByLabel(_admin, module);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = values.ToDictionary(v => keys[v.Label], v => v.Value) });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> PutDocAsync(HttpClient client, long doc, string label, object value)
    {
        var keys = await FieldsByLabel(_admin, Doc);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        return await client.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object?> { [keys[label]] = value }, rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<HttpResponseMessage> DeleteAsync(long doc)
    {
        var rv = (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"))).GetProperty("rowVersion").GetString()!;
        return await _admin.DeleteAsync($"{Base}/records/{doc}?rowVersion={Uri.EscapeDataString(rv)}");
    }

    private async Task ActAsync(long doc, string action)
    {
        var res = await _admin.PostAsync($"{Base}/records/{doc}/actions/{action}", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task<decimal> AvailableAsync(long thing) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing}"))).GetProperty("available").GetDecimal();

    private static async Task<string> Text(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private static async Task<string> ConflictAsync(HttpResponseMessage res, string code)
    {
        var body = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain(code);
        return SalesRig.Text(body);
    }

    /// <summary>T-P57 第 4 步的核心：不鎖來源的佔用之後來源照常可改數量與說明；鎖來源的佔用（預設）照舊 409 已記帳。</summary>
    [Fact]
    public async Task K10_NotLocking_claim_keeps_source_editable_default_claim_still_locks()
    {
        var (thing, _) = await SetupAsync();
        var free = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        await ActAsync(free, "tas-hold-now");
        (await AvailableAsync(thing)).Should().Be(6m);
        (await PutDocAsync(_admin, free, "數量", 3)).StatusCode.Should().Be(HttpStatusCode.OK, "不鎖來源：數量照常可改");
        (await PutDocAsync(_admin, free, "說明", "改說明")).StatusCode.Should().Be(HttpStatusCode.OK);

        var locked = await CreateAsync(Doc, ("物件", thing), ("數量", 2));
        await ActAsync(locked, "tas-hold-lock");
        var res = await PutDocAsync(_admin, locked, "數量", 1);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, "預設 locksSource: true，照舊已記帳：" + await Text(res));

        // T-P57 第 4 步：同一筆記錄先有不鎖的佔用、再有一個會鎖來源的動作，之後就照鎖
        var both = await CreateAsync(Doc, ("物件", thing), ("數量", 1));
        await ActAsync(both, "tas-hold-now");
        (await PutDocAsync(_admin, both, "數量", 2)).StatusCode.Should().Be(HttpStatusCode.OK);
        await ActAsync(both, "tas-hold-lock");
        (await PutDocAsync(_admin, both, "數量", 1)).StatusCode.Should().Be(HttpStatusCode.Conflict, "另有會鎖的事實就照樣鎖住");

        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var facts = await db.Set<EventFact>().AsNoTracking().Where(f => f.SourceRecordId == free || f.SourceRecordId == locked).ToListAsync();
        facts.Where(f => f.SourceRecordId == free).Should().NotBeEmpty().And.OnlyContain(f => !f.LocksSource, "事實照寫，記下不鎖來源");
        facts.Where(f => f.SourceRecordId == locked).Should().NotBeEmpty().And.OnlyContain(f => f.LocksSource);
    }

    /// <summary>T-P58 第 1～3、5 步的核心：還有佔用時改佔用維度 409（訊息帶數量與套件提示），釋放後可改；佔用過的記錄不能刪。</summary>
    [Fact]
    public async Task K10_AllocationSourceInUse_blocks_dimension_change_until_released_and_delete_stays_blocked()
    {
        var (thing, other) = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        await ActAsync(doc, "tas-hold-now");

        var msg = await ConflictAsync(await PutDocAsync(_admin, doc, "物件", other), "AllocationSourceInUse");
        msg.Should().Contain("還有佔用 4").And.Contain("不能改「物件」").And.Contain("要換物件，請先按「放掉」");
        (await AvailableAsync(thing)).Should().Be(6m, "被擋下時資料與佔用不變");

        var del = await DeleteAsync(doc);
        del.StatusCode.Should().Be(HttpStatusCode.Conflict, "刪除照舊看全部事實：" + await Text(del));

        await ActAsync(doc, "tas-let-go");
        (await AvailableAsync(thing)).Should().Be(10m);
        (await PutDocAsync(_admin, doc, "物件", other)).StatusCode.Should().Be(HttpStatusCode.OK, "已全部釋放，佔用維度可改");
        var again = await DeleteAsync(doc);
        again.StatusCode.Should().Be(HttpStatusCode.Conflict, "有過佔用的記錄不能刪（就算已全部釋放）：" + await Text(again));
    }

    /// <summary>T-P58 第 7 步的核心：讀不到佔用帳的人照樣 409，訊息不帶數量，套件提示照給。</summary>
    [Fact]
    public async Task K10_AllocationSourceInUse_hides_quantity_from_reader_without_ledger_access()
    {
        var (thing, other) = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        await ActAsync(doc, "tas-hold-now");

        var res = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "申請人", locale = "zh-TW" });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var group = (await JsonOf(res)).GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{group}/members", new { userIds = new[] { Viewer } })).EnsureSuccessStatusCode();
        await GrantAsync(Doc, group, edit: true);
        await GrantAsync(Thing, group, edit: false);

        var msg = await ConflictAsync(await PutDocAsync(_app.AsUser(Viewer), doc, "物件", other), "AllocationSourceInUse");
        msg.Should().Contain("還有佔用，不能改「物件」").And.Contain("要換物件，請先按「放掉」").And.NotContain("4");
        (await AvailableAsync(thing)).Should().Be(6m);
    }

    private const string NotEditable = "此記錄目前不可修改";

    /// <summary>檢視者群組：申請單的讀、改權可調，可隱藏一個申請單欄位、限定範圍。</summary>
    private async Task ViewerAsync(bool read = true, bool edit = true, string scope = "all", string? hidden = null)
    {
        var groups = (await JsonOf(await _admin.GetAsync($"{Base}/groups"))).EnumerateArray().ToList();
        var existing = groups.Where(g => g.GetProperty("key").GetString() == _viewerGroupKey).ToList();
        long group;
        if (existing.Count > 0) group = existing[0].GetProperty("id").GetInt64();
        else
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "可見性檢視者", locale = "zh-TW" });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            var body = await JsonOf(res);
            (group, _viewerGroupKey) = (body.GetProperty("id").GetInt64(), body.GetProperty("key").GetString());
            (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{group}/members", new { userIds = new[] { Viewer } })).EnsureSuccessStatusCode();
            await GrantAsync(Thing, group, edit: false);
        }
        var saved = await _admin.PutAsJsonAsync($"{Base}/modules/{Doc}/permissions", new
        {
            groups = new[] { new { groupId = group, privileges = new { read, add = false, edit, delete = false, printExport = false, pricing = false, approve = false }, scope } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await saved.Content.ReadAsStringAsync());
        // 被事件複製的欄位不能從設計器隱藏，直接改庫（存量資料可能有這種設定）
        if (hidden is not null) VisibilityTestKit.HideField(_app, long.Parse((await FieldsByLabel(_admin, Doc))[hidden][2..]), _viewerGroupKey!);
    }

    private string? _viewerGroupKey;

    private void EventDb(string key, Func<EventDefinition, EventDefinition> change) => VisibilityTestKit.Db(_app, db =>
    {
        var ev = db.Set<ModuleEvent>().Single(e => e.Key == key);
        ev.Definition = change(ev.Definition);
    });

    /// <summary>
    /// VG-17（佔用守衛）：事件以系統身分改佔用維度時，遮蔽和本人直接改相同。申請單在範圍外、或被改的維度欄位看不到時是通用 409，
    /// 沒有代碼、列 id 與欄位名稱；管理者觸發時確認擋下的真的是這道守衛。
    /// </summary>
    [Theory]
    [InlineData("scope")]
    [InlineData("field")]
    public async Task VG17_AllocationSourceInUse_HiddenRowOrDimension_GenericConflict(string hidden)
    {
        var (thing, other) = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        await ActAsync(doc, "tas-hold-now");
        var fire = await VisibilityTestKit.UpdateEventAsync(_app, _admin, Doc, long.Parse((await FieldsByLabel(_admin, Doc))["物件"][2..]), other);
        await ConflictAsync(await fire(_admin, doc), "AllocationSourceInUse");

        // 看得到時契約不變（檢視者看不到佔用帳，沒有數量）
        await ViewerAsync();
        (await ConflictAsync(await fire(_app.AsUser(Viewer), doc), "AllocationSourceInUse")).Should().Contain("還有佔用，不能改「物件」");

        await ViewerAsync(scope: hidden == "scope" ? "own" : "all", hidden: hidden == "field" ? "物件" : null);
        var body = await Text(await fire(_app.AsUser(Viewer), doc));
        body.Should().Contain(NotEditable).And.NotContain("AllocationSourceInUse").And.NotContain("佔用").And.NotContain("物件").And.NotContain("放掉");
        (await AvailableAsync(thing)).Should().Be(6m, "整筆回滾");
    }

    /// <summary>
    /// VG-23（#554-2）：手動動作限定狀態或條件。狀態與條件欄位都看得到時是現行句子；任一看不到時是通用句、沒有代碼，
    /// 而且不論是狀態不符還是條件不成立都一樣。
    /// </summary>
    [Theory]
    [InlineData("狀態")]
    [InlineData("說明")]
    public async Task VG23_ManualActionNotAllowed_HiddenReason_Generic(string hidden)
    {
        var (thing, _) = await SetupAsync();
        var note = long.Parse((await FieldsByLabel(_admin, Doc))["說明"][2..]);
        var when = JsonSerializer.SerializeToElement(new { all = new object[] { new { field = note, op = "eq", value = "可" } } });
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4), ("說明", "可"));
        await ViewerAsync();
        var viewer = _app.AsUser(Viewer);
        async Task<string> ActAsViewer() => await VisibilityTestKit.OutcomeAsync(await viewer.PostAsync($"{Base}/records/{doc}/actions/tas-hold-now", null));

        List<long> draft = [];
        void State(bool matches) => EventDb("tas-hold-now", d => d with
        {
            When = when, Trigger = d.Trigger with { FromStates = matches ? draft : [999999999] }
        });
        EventDb("tas-hold-now", d => { draft = d.Trigger.FromStates!; return d; });
        State(matches: false);
        (await ActAsViewer()).Should().StartWith("409").And.Contain("EventActionNotAllowed");

        await ViewerAsync(hidden: hidden);
        var byState = await ActAsViewer();
        byState.Should().StartWith("409").And.Contain("目前不能執行「先保留」").And.NotContain("EventActionNotAllowed").And.NotContain("狀態").And.NotContain("\"code\"");
        State(matches: true);
        (await PutDocAsync(_admin, doc, "說明", "不可")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ActAsViewer()).Should().Be(byState, "條件不成立時的回應相同");
        (await AvailableAsync(thing)).Should().Be(10m);

        (await PutDocAsync(_admin, doc, "說明", "可")).StatusCode.Should().Be(HttpStatusCode.OK);
        (await ActAsViewer()).Should().StartWith("200", "看不到原因不影響能不能執行");
    }

    /// <summary>VG-24（#554-2）：先判記錄再查事件。範圍外的記錄不論事件代碼存不存在，都和不存在的 id 相同；只有修改權的人仍能執行。</summary>
    [Fact]
    public async Task VG24_RecordOutOfScope_404_WhateverTheEventKey_EditOnlyStillRuns()
    {
        var (thing, _) = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        await ViewerAsync(scope: "own");
        var viewer = _app.AsUser(Viewer);
        async Task<string> Act(long id, string key) => await VisibilityTestKit.OutcomeAsync(await viewer.PostAsync($"{Base}/records/{id}/actions/{key}", null));

        var missing = await Act(999999999, "tas-hold-now");
        missing.Should().StartWith("404");
        foreach (var key in new[] { "tas-hold-now", "no-such-action" }) (await Act(doc, key)).Should().Be(missing, key);
        (await Act(999999999, "no-such-action")).Should().Be(missing);

        await ViewerAsync(edit: false);
        (await Act(doc, "no-such-action")).Should().StartWith("404");
        (await Act(doc, "tas-hold-now")).Should().StartWith("403", "看得到但沒有修改權");

        await ViewerAsync(read: false, edit: true);   // 沒有讀取權時範圍退回本人
        VisibilityTestKit.OwnedBy(_app, Viewer, doc);
        (await Act(doc, "tas-hold-now")).Should().StartWith("200", "只有修改權、沒有讀取權維持可以執行");
        (await AvailableAsync(thing)).Should().Be(6m);
    }

    /// <summary>T-P57 第 6 步的核心：判斷看事實當時記下的值。事件改成鎖來源後，舊記錄仍可改，之後佔用的新記錄才鎖。</summary>
    [Fact]
    public async Task K10_Fact_remembers_locks_source_at_write_time()
    {
        var (thing, _) = await SetupAsync();
        var old = await CreateAsync(Doc, ("物件", thing), ("數量", 2));
        await ActAsync(old, "tas-hold-now");

        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var ev = db.Set<ModuleEvent>().Single(e => e.Key == "tas-hold-now");
            ev.Definition = ev.Definition with { Effects = ev.Definition.Effects.Select(fx => fx with { LocksSource = null }).ToList() };
            db.SaveForTests();
        }

        (await PutDocAsync(_admin, old, "數量", 3)).StatusCode.Should().Be(HttpStatusCode.OK, "舊事實記的是不鎖來源");
        var fresh = await CreateAsync(Doc, ("物件", thing), ("數量", 2));
        await ActAsync(fresh, "tas-hold-now");
        (await PutDocAsync(_admin, fresh, "數量", 1)).StatusCode.Should().Be(HttpStatusCode.Conflict, "新事實照現在的定義鎖來源");
    }

    /// <summary>T-P48 (d) 的佔用部分：匯出再匯入另一個系統，locksSource 與 inUseHint 不變。</summary>
    [Fact]
    public async Task K10_Export_then_import_keeps_locks_source_and_hint()
    {
        await SetupAsync();
        var exported = await (await _admin.GetAsync($"{Base}/apps/test-alsrc/export")).Content.ReadAsStringAsync();
        using var other = new TestApp();
        var admin = other.AsUser();
        var imported = await admin.PostAsync($"{Base}/apps/packages/import", new StringContent(exported, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await admin.PostAsJsonAsync($"{Base}/apps/packages/test-alsrc/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var claim = (await JsonOf(await admin.GetAsync($"{Base}/events/tas-hold-now"))).GetProperty("definition").GetProperty("effects")[0];
        claim.GetProperty("locksSource").GetBoolean().Should().BeFalse();
        claim.GetProperty("inUseHint").GetProperty("en-US").GetString().Should().Be("To switch, release it first");
    }

    private async Task GrantAsync(string module, long group, bool edit)
    {
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = new[] { new { groupId = group, privileges = new { read = true, add = false, edit, delete = false, printExport = false, pricing = false, approve = false }, scope = "all" } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }
}
