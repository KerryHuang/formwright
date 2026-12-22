using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// T-G60（s2g4a 部分）：不開任何內建積木包，臨時套件宣告餘額與佔用、警告檢查，各跑一次成功與失敗（鐵則 4）。
/// 套件 test-alloc：物件 a-thing、存量 a-stock（餘額，依物件）、保留 a-hold（佔用 a-stock，守衛 warn）、
/// 申請單 a-doc（送出時 claim 保留；數量超過 50 有 warn 檢查）。全部虛構，不放進 backend/apps/。
/// </summary>
[Trait("Category", "Postgres")]
public sealed partial class AllocationCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Thing = "tal-thing", Stock = "tal-stock", Hold = "tal-hold", Doc = "tal-doc", Hold2 = "tal-hold2";
    private readonly ScopeHookApp _app = new();   // 沒設掛鉤時原樣轉呼叫；#539 的競態案例用它（AllocationCoreTests.ScopedRead.cs）
    private readonly HttpClient _admin;

    public AllocationCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Package = $$"""
        {
          "format": "formwright-app", "formatVersion": 21,
          "manifest": { "id": "test-alloc", "version": "1.0.0", "name": { "zh-TW": "佔用核心（測試）" } },
          "groups": [],
          "modules": [
            { "code": "a-thing", "key": "{{Thing}}", "name": { "zh-TW": "物件" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": { "required": true } },
                { "code": "paused", "type": "boolean", "label": { "zh-TW": "暫停" }, "config": {} } ] } ] },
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
                { "code": "no", "type": "autonumber", "label": { "zh-TW": "單號" }, "config": { "format": "AD-{0000}" } },
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "required": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null },
                               { "code": "sent", "label": { "zh-TW": "已送出" }, "color": null } ],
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
            ,
            { "code": "a-hold2", "key": "{{Hold2}}", "name": { "zh-TW": "保留二" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "thing", "type": "reference", "label": { "zh-TW": "物件" },
                  "config": { "refTarget": { "kind": "module", "key": "a-thing" }, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3, "required": true, "isFilterable": true } },
                { "code": "doc", "type": "reference", "label": { "zh-TW": "申請單" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "a-doc" }, "isFilterable": true } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} },
                { "code": "reverses", "type": "reference", "label": { "zh-TW": "沖銷" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "a-hold2" } } } ] } ] }
          ],
          "workflows": [ { "module": "a-doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "sent", "readOnly": true } ],
            "transitions": [ { "from": "draft", "to": "sent", "groups": [] } ] } ],
          "events": [ { "code": "tal-claim", "name": { "zh-TW": "送出保留" }, "active": true, "source": "a-doc",
            "trigger": { "on": "transition", "from": ["draft"], "to": "sent" }, "when": null,
            "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold", "key": "a-hold.doc",
              "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "reject",
              "set": [ { "to": "a-hold.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] },
            { "code": "tal-hold-now", "name": { "zh-TW": "先保留" }, "active": true, "source": "a-doc",
              "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold", "key": "a-hold.doc",
                "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "reject",
                "set": [ { "to": "a-hold.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] },
            { "code": "tal-hold2-now", "name": { "zh-TW": "先保留到第二本" }, "active": true, "source": "a-doc",
              "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ { "code": "claim", "kind": "claim", "target": "a-hold2", "key": "a-hold2.doc",
                "amount": { "side": "header", "expr": "{a-doc.qty}" }, "onShort": "reject",
                "set": [ { "to": "a-hold2.thing", "from": { "side": "header", "field": "a-doc.thing" } } ] } ] } ],
          "checks": [ { "code": "tal-large", "name": { "zh-TW": "大量申請" }, "active": true, "module": "a-doc", "severity": "warn",
            "groupBy": ["a-doc.no"], "function": "count", "field": null,
            "where": { "all": [ { "field": "a-doc.qty", "op": "gt", "value": 50 } ] },
            "assert": { "op": "lte", "limit": { "const": 0 } }, "message": { "zh-TW": "申請數量超過 50，請確認" } } ],
          "ledgers": [
            { "module": "a-stock", "reversalField": "a-stock.reverses", "negate": ["a-stock.qty"], "swap": [],
              "balance": { "qty": "a-stock.qty", "dims": ["a-stock.thing"],
                "exclude": [ { "code": "paused", "name": { "zh-TW": "暫停的物件" }, "active": false, "via": "a-stock.thing", "field": "a-thing.paused", "eq": true } ] } },
            { "module": "a-hold", "reversalField": "a-hold.reverses", "negate": ["a-hold.qty"], "swap": [],
              "allocation": { "of": "a-stock", "qty": "a-hold.qty", "dims": ["a-hold.thing"], "guard": { "severity": "warn" } } },
            { "module": "a-hold2", "reversalField": "a-hold2.reverses", "negate": ["a-hold2.qty"], "swap": [],
              "allocation": { "of": "a-stock", "qty": "a-hold2.qty", "dims": ["a-hold2.thing"], "guard": { "severity": "warn" } } } ]
        }
        """;

    private async Task<long> SetupAsync(string package = Package)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-alloc/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var thing = await CreateAsync(Thing, ("名稱", "測試物件"));
        await CreateAsync(Stock, ("物件", thing), ("數量", 10), ("說明", "期初"));
        return thing;
    }

    private async Task<long> CreateAsync(string module, params (string Label, object Value)[] values)
    {
        var res = await PostAsync(module, null, values);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> PostAsync(string module, string? acknowledge, params (string Label, object Value)[] values)
    {
        var keys = await FieldsByLabel(_admin, module);
        var req = new HttpRequestMessage(HttpMethod.Post, $"{Base}/modules/{module}/records")
        {
            Content = JsonContent.Create(new { values = values.ToDictionary(v => keys[v.Label], v => v.Value) })
        };
        if (acknowledge is not null) req.Headers.Add("X-Acknowledge", acknowledge);
        return await _admin.SendAsync(req);
    }

    private async Task<HttpResponseMessage> SendDocAsync(long doc)
    {
        var keys = await FieldsByLabel(_admin, Doc);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        var status = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == keys["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已送出").GetProperty("value").GetString();
        return await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object?> { [keys["狀態"]] = status }, rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<decimal> AvailableAsync(long thing) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/allocations/{Hold}/available?dims={thing}"))).GetProperty("available").GetDecimal();

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    [Fact]
    public async Task BalanceAndAllocation_ClaimSucceeds_ShortRejected_GuardWarnsThenAcknowledged()
    {
        var thing = await SetupAsync();
        (await AvailableAsync(thing)).Should().Be(10m);

        // 成功：申請 4 → 保留 4、可用 6
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        var sent = await SendDocAsync(doc);
        sent.StatusCode.Should().Be(HttpStatusCode.OK, await Body(sent));
        (await AvailableAsync(thing)).Should().Be(6m);

        // 失敗：申請 8 超過可用 6，onShort reject → 409，不保留
        var tooMuch = await CreateAsync(Doc, ("物件", thing), ("數量", 8));
        var rejected = await SendDocAsync(tooMuch);
        var body = await Body(rejected);
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("AllocationShort");
        (await AvailableAsync(thing)).Should().Be(6m);

        // 失敗：直接扣存量 8 會用掉別人保留的 → 守衛 warn 409；帶確認後成功
        var take = await PostAsync(Stock, null, ("物件", thing), ("數量", -8), ("說明", "領用"));
        body = await Body(take);
        take.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("AllocationGuardWarning").And.Contain($"allocation:{Hold}");
        (await AvailableAsync(thing)).Should().Be(6m);

        var acknowledged = await PostAsync(Stock, $"allocation:{Hold}", ("物件", thing), ("數量", -8), ("說明", "領用"));
        acknowledged.StatusCode.Should().Be(HttpStatusCode.Created, await Body(acknowledged));
        (await AvailableAsync(thing)).Should().Be(-2m);
    }

    [Fact]
    public async Task WarnCheck_WithoutAcknowledge409_WithAcknowledgeSaved()
    {
        var thing = await SetupAsync();

        var small = await PostAsync(Doc, null, ("物件", thing), ("數量", 5));
        small.StatusCode.Should().Be(HttpStatusCode.Created, await Body(small));

        var large = await PostAsync(Doc, null, ("物件", thing), ("數量", 60));
        var body = await Body(large);
        large.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("CheckWarning").And.Contain("tal-large").And.Contain("申請數量超過 50，請確認");

        var wrongKey = await PostAsync(Doc, "other-check", ("物件", thing), ("數量", 60));
        wrongKey.StatusCode.Should().Be(HttpStatusCode.Conflict, "只確認了別的警告");

        var ok = await PostAsync(Doc, "tal-large", ("物件", thing), ("數量", 60));
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await Body(ok));
    }

    /// <summary>T-G60 手動動作：臨時套件的「先保留」按鈕（trigger.on action），不靠內建積木包。</summary>
    [Fact]
    public async Task ManualAction_ClaimsOnDemand_NoDuplicate_ShortRejected_WrongState409()
    {
        var thing = await SetupAsync();
        var doc = await CreateAsync(Doc, ("物件", thing), ("數量", 4));
        var record = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        record.GetProperty("actions").EnumerateArray().Select(a => a.GetProperty("event").GetString()).Should().BeEquivalentTo("tal-hold-now", "tal-hold2-now");

        var run = await _admin.PostAsync($"{Base}/records/{doc}/actions/tal-hold-now", null);
        run.StatusCode.Should().Be(HttpStatusCode.OK, await Body(run));
        (await AvailableAsync(thing)).Should().Be(6m);
        (await _admin.PostAsync($"{Base}/records/{doc}/actions/tal-hold-now", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await AvailableAsync(thing)).Should().Be(6m, "已保留足量，再按不重複佔用");

        var big = await CreateAsync(Doc, ("物件", thing), ("數量", 20));
        var shortRes = await _admin.PostAsync($"{Base}/records/{big}/actions/tal-hold-now", null);
        var body = await Body(shortRes);
        shortRes.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("AllocationShort");
        (await AvailableAsync(thing)).Should().Be(6m);

        var sentDoc = await CreateAsync(Doc, ("物件", thing), ("數量", 1));
        (await SendDocAsync(sentDoc)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{sentDoc}"))).TryGetProperty("actions", out var none).Should().BeFalse(none.ToString());
        var wrongState = await _admin.PostAsync($"{Base}/records/{sentDoc}/actions/tal-hold-now", null);
        wrongState.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(wrongState));
        (await Body(wrongState)).Should().Contain("EventActionNotAllowed");
    }
}
