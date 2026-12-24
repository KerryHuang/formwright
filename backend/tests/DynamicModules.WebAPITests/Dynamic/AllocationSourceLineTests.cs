using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s4p3 K-10 守衛 AllocationSourceInUse 的整類案例（第一輪審查 M1、M2、M4、S2），不開任何內建積木包。
/// 臨時套件 test-alline：申請單 → 明細 → 子列，存量與保留各兩個維度（物件、地點）；地點取自哪裡由案例決定。全部虛構。
/// 不變式：
/// M1 佔用帳算不出來只擋真的需要它判斷的寫入（409），其他寫入照常；M2 訊息只有在讀者看得到這個量時才帶數量；
/// M4 不鎖來源的佔用，每個維度都追得回一個來源欄位而且都守得住，追不回的在驗證時拒絕。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AllocationSourceLineTests : IDisposable
{
    private const string Thing = "tln-thing", Place = "tln-place", Zone = "tln-zone", Stock = "tln-stock", Hold = "tln-hold";
    private const string Doc = "tln-doc", Line = "tln-line", Part = "tln-part";
    private const string Viewer = "sales01", InUse = "AllocationSourceInUse";
    private const string HeaderPlace = """{ "from": { "side": "header", "field": "b-doc.place" } }""";
    private const string LineThing = """{ "from": { "side": "line", "field": "b-line.thing" } }""";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public AllocationSourceLineTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    // ---- 臨時套件 ----

    private static string Ref(string code, string label, string target, string extra = "") =>
        $$"""{ "code": "{{code}}", "type": "reference", "label": { "zh-TW": "{{label}}" }, "config": { "refTarget": { "kind": "module", "key": "{{target}}" }{{extra}} } }""";

    private static string Number(string label = "數量", string extra = "") =>
        $$"""{ "code": "qty", "type": "decimal", "label": { "zh-TW": "{{label}}" }, "config": { "scale": 3, "required": true{{extra}} } }""";

    private static string Text(string code, string label) => $$"""{ "code": "{{code}}", "type": "text", "label": { "zh-TW": "{{label}}" }, "config": {} }""";

    private static string Module(string code, string key, string label, string title, params string[] fields) =>
        $$"""{ "code": "{{code}}", "key": "{{key}}", "name": { "zh-TW": "{{label}}" }, "kind": "standalone", "titleField": "{{title}}", "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }""";

    /// <summary><paramref name="place"/>、<paramref name="thing"/>：維度的來源（set 項目去掉 to）；<paramref name="each"/>：逐明細或逐子列；<paramref name="before"/>：放在佔用前面的效果。</summary>
    private static string Package(string place = HeaderPlace, string thing = LineThing, string each = "b-line", bool locks = false, string before = "")
    {
        const string filter = ", \"isFilterable\": true";
        string To(string field, string source) => $$"""{ "to": "b-hold.{{field}}", {{source.Trim()[1..]}}""";
        var key = each == "b-line" ? "line" : "part";
        var free = locks ? "" : "\"locksSource\": false, \"inUseHint\": { \"zh-TW\": \"請先按「放掉」\" }, ";
        return $$"""
        {
          "format": "formwright-app", "formatVersion": 40,
          "manifest": { "id": "test-alline", "version": "1.0.0", "name": { "zh-TW": "明細佔用不鎖來源（測試）" } },
          "groups": [],
          "modules": [
            {{Module("b-thing", Thing, "物件", "name", Text("name", "名稱"))}},
            {{Module("b-place", Place, "地點", "name", Text("name", "名稱"))}},
            {{Module("b-zone", Zone, "區域", "name", Text("name", "名稱"), Ref("place", "地點", "b-place"))}},
            {{Module("b-stock", Stock, "存量", "note", Ref("thing", "物件", "b-thing", filter), Ref("place", "地點", "b-place", filter), Number(extra: filter), Text("note", "說明"),
                Ref("reverses", "沖銷", "b-stock", ", \"readOnly\": true"))}},
            {{Module("b-doc", Doc, "申請單", "no",
                """{ "code": "no", "type": "autonumber", "label": { "zh-TW": "單號" }, "config": { "format": "AL-{0000}" } }""",
                Ref("place", "地點", "b-place"), Ref("zone", "區域", "b-zone"), Text("note", "說明"),
                """
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null } ],
                  "config": { "defaultValue": "opt_draft", "required": true } }
                """)}},
            {{Module("b-line", Line, "申請明細", "note", Ref("doc", "申請單", "b-doc", ", \"relation\": \"detail\""),
                """{ "code": "seq", "type": "autonumber", "label": { "zh-TW": "項次" }, "config": { "format": "{0}", "scope": "parent" } }""",
                Ref("thing", "物件", "b-thing"), Ref("place", "地點", "b-place"), Ref("zone", "區域", "b-zone"), Number(), Text("note", "說明"),
                """{ "code": "held", "type": "decimal", "label": { "zh-TW": "已保留" }, "config": { "scale": 3, "readOnly": true, "traceTotal": { "manual": "none" } } }""")}},
            {{Module("b-part", Part, "申請子列", "note", Ref("line", "申請明細", "b-line", ", \"relation\": \"detail\""), Number(), Text("note", "說明"))}},
            {{Module("b-hold", Hold, "保留", "note", Ref("thing", "物件", "b-thing", filter), Ref("place", "地點", "b-place", filter), Number(extra: filter), Text("note", "說明"),
                Ref("line", "申請明細", "b-line", ", \"readOnly\": true, \"relation\": \"lineTrace\"" + filter),
                Ref("part", "申請子列", "b-part", ", \"readOnly\": true, \"relation\": \"lineTrace\"" + filter),
                Ref("reverses", "沖銷", "b-hold", ", \"readOnly\": true"))}}
          ],
          "workflows": [ { "module": "b-doc", "statusField": "status", "initial": "draft", "states": [ { "option": "draft" } ], "transitions": [] } ],
          "traceTotals": [ { "target": "b-line.held", "module": "b-hold", "trace": "b-hold.line", "sum": "b-hold.qty" } ],
          "events": [
            { "code": "tln-hold-now", "name": { "zh-TW": "先保留" }, "active": true, "source": "b-doc", "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ {{before}} { "code": "claim", "kind": "claim", "target": "b-hold", "each": "{{each}}", "key": "b-hold.{{key}}", {{free}}
                "amount": { "side": "line", "expr": "{{{each}}.qty}" }, "onShort": "partial", "set": [ {{To("thing", thing)}}, {{To("place", place)}} ] } ] },
            { "code": "tln-let-go", "name": { "zh-TW": "放掉" }, "active": true, "source": "b-doc", "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ { "code": "release", "kind": "release", "target": "b-hold", "each": "{{each}}", "key": "b-hold.{{key}}", {{(locks ? "" : "\"locksSource\": false, ")}}
                "set": [ { "to": "b-hold.note", "const": "釋放" } ] } ] } ],
          "ledgers": [
            { "module": "b-stock", "reversalField": "b-stock.reverses", "negate": ["b-stock.qty"], "swap": [], "balance": { "qty": "b-stock.qty", "dims": ["b-stock.thing", "b-stock.place"] } },
            { "module": "b-hold", "reversalField": "b-hold.reverses", "negate": ["b-hold.qty"], "swap": [],
              "allocation": { "of": "b-stock", "qty": "b-hold.qty", "dims": ["b-hold.thing", "b-hold.place"], "guard": { "severity": "warn" } } } ]
        }
        """;
    }

    // ---- 工具 ----

    private async Task<HttpResponseMessage> OpenAsync(string package)
    {
        var imported = await _admin.PostAsync($"{Base}/apps/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        return await _admin.PostAsJsonAsync($"{Base}/apps/packages/test-alline/open", new { groupMap = new Dictionary<string, object>() });
    }

    private sealed record World(long Thing, long OtherThing, long Place, long OtherPlace, long Zone, long OtherZone);

    private async Task<World> SetupAsync(string? package = null)
    {
        var opened = await OpenAsync(package ?? Package());
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var (thing, other) = (await CreateAsync(Thing, new() { ["名稱"] = "物件甲" }), await CreateAsync(Thing, new() { ["名稱"] = "物件乙" }));
        var (place, elsewhere) = (await CreateAsync(Place, new() { ["名稱"] = "地點甲" }), await CreateAsync(Place, new() { ["名稱"] = "地點乙" }));
        var (zone, otherZone) = (await CreateAsync(Zone, new() { ["名稱"] = "區域甲", ["地點"] = place }), await CreateAsync(Zone, new() { ["名稱"] = "區域乙", ["地點"] = elsewhere }));
        await CreateAsync(Stock, new() { ["物件"] = thing, ["地點"] = place, ["數量"] = 100, ["說明"] = "期初" });
        return new World(thing, other, place, elsewhere, zone, otherZone);
    }

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task<long> CreateAsync(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null)
    {
        var keys = await FieldsByLabel(_admin, module);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = values.ToDictionary(v => keys[v.Key], v => v.Value), details });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    /// <summary>一張兩列的申請單：第 1 列數量 0（沒有佔用）、第 2 列 37（子列同量）；回（單、第 2 列）。</summary>
    private async Task<(long Doc, long Line)> DocAsync(World w)
    {
        var l = await FieldsByLabel(_admin, Line);
        var p = await FieldsByLabel(_admin, Part);
        object Row(int qty) => new
        {
            values = new Dictionary<string, object?> { [l["物件"]] = w.Thing, [l["地點"]] = w.Place, [l["區域"]] = w.Zone, [l["數量"]] = qty },
            details = new Dictionary<string, object[]> { [Part] = [new { values = new Dictionary<string, object?> { [p["數量"]] = qty } }] }
        };
        var doc = await CreateAsync(Doc, new() { ["地點"] = w.Place, ["區域"] = w.Zone }, new() { [Line] = [Row(0), Row(37)] });
        return (doc, (await LinesAsync(doc))[1].GetProperty("id").GetInt64());
    }

    private async Task<List<JsonElement>> LinesAsync(long doc) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"))).GetProperty("details").GetProperty(Line).EnumerateArray().OrderBy(r => r.GetProperty("id").GetInt64()).ToList();

    private async Task ActAsync(long doc, string action)
    {
        var res = await _admin.PostAsync($"{Base}/records/{doc}/actions/{action}", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await Body(res));
    }

    private async Task<HttpResponseMessage> PutAsync(HttpClient client, long record, string module, string label, object? value) =>
        await client.PutAsJsonAsync($"{Base}/records/{record}", new
        {
            values = new Dictionary<string, object?> { [(await FieldsByLabel(_admin, module))[label]] = value },
            rowVersion = (await JsonOf(await _admin.GetAsync($"{Base}/records/{record}"))).GetProperty("rowVersion").GetString()
        });

    /// <summary>改或刪一列明細；<paramref name="label"/> 是 null 表示刪列。</summary>
    private async Task<HttpResponseMessage> PutLineAsync(HttpClient client, long doc, long line, string? label, object? value = null)
    {
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        var row = current.GetProperty("details").GetProperty(Line).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == line);
        var values = new Dictionary<string, object?>();
        if (label is not null) values[(await FieldsByLabel(_admin, Line))[label]] = value;
        return await client.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [Line] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values, _delete = label is null }] }
        });
    }

    private static async Task<string> ConflictAsync(HttpResponseMessage res, string code)
    {
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain(code);
        return body;
    }

    private static async Task OkAsync(HttpResponseMessage res, string because = "") =>
        res.StatusCode.Should().Be(HttpStatusCode.OK, because + await Body(res));

    private async Task DbAsync(Func<DynamicDbContext, Task> change)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    private async Task<long> FieldIdAsync(string module, string label) => long.Parse((await FieldsByLabel(_admin, module))[label][2..]);

    // ---- M1：佔用帳算不出來 ----

    /// <summary>M1：定義失效或索引缺漏時，無關模組、單據的其他欄位、沒有佔用維度的改動照常可存；改佔用維度、刪列要靠佔用帳判斷，409 而不是 500。</summary>
    [Theory]
    [InlineData("indexOff", "AllocationDefinitionBroken")]
    [InlineData("balanceGone", "AllocationDefinitionBroken")]
    [InlineData("dimensionOff", "AllocationDefinitionBroken")]
    [InlineData("indexRowMissing", "AllocationIndexIncomplete")]
    public async Task M1_BrokenAllocation_blocks_only_writes_that_need_it(string damage, string code)
    {
        var w = await SetupAsync();
        var (doc, line) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");
        var qty = await FieldIdAsync(Hold, "數量");
        var place = await FieldIdAsync(Hold, "地點");
        await DbAsync(async db =>
        {
            switch (damage)
            {
                case "indexOff":
                    var field = await db.Set<Field>().SingleAsync(f => f.Id == qty);
                    field.Config = field.Config with { IsFilterable = false, IsSortable = false };
                    break;
                case "dimensionOff": (await db.Set<Field>().SingleAsync(f => f.Id == place)).Status = FieldStatus.Inactive; break;
                case "balanceGone":
                    var stock = await db.Set<Module>().SingleAsync(m => m.Key == Stock);
                    db.Set<ModuleLedger>().RemoveRange(await db.Set<ModuleLedger>().Where(l => l.ModuleId == stock.Id).ToListAsync());
                    break;
                default: db.Set<RecordIndex>().RemoveRange(await db.Set<RecordIndex>().Where(i => i.FieldId == qty).ToListAsync()); break;
            }
        });

        await OkAsync(await PutAsync(_admin, w.OtherThing, Thing, "名稱", "改名"), "無關模組：");
        await OkAsync(await PutAsync(_admin, doc, Doc, "說明", "改說明"), "表頭其他欄位：");
        await OkAsync(await PutLineAsync(_admin, doc, line, "說明", "改說明"), "明細其他欄位：");

        await ConflictAsync(await PutLineAsync(_admin, doc, line, "物件", w.OtherThing), code);
        await ConflictAsync(await PutLineAsync(_admin, doc, line, null), code);
        await ConflictAsync(await PutAsync(_admin, doc, Doc, "地點", w.OtherPlace), code);
    }

    /// <summary>M1 的審查反例，全走 API：還沒有任何存量時把餘額帳的流水帳設定移除，之後改任何模組的既有記錄都照常。</summary>
    [Fact]
    public async Task M1_BalanceLedger_removed_by_api_keeps_other_modules_writable()
    {
        (await OpenAsync(Package())).StatusCode.Should().Be(HttpStatusCode.Created);
        var thing = await CreateAsync(Thing, new() { ["名稱"] = "物件甲" });
        var removed = await _admin.DeleteAsync($"{Base}/modules/{Stock}/ledger");
        removed.IsSuccessStatusCode.Should().BeTrue(await Body(removed));
        await OkAsync(await PutAsync(_admin, thing, Thing, "名稱", "改名"));
    }

    // ---- M2：訊息帶不帶數量 ----

    /// <summary>
    /// M2：看得到量的條件是「佔用帳可讀、範圍全部、數量與維度與鍵都沒隱藏」，或「來源列上加總這本帳的履約欄位看得到」；其餘四種讀不到都不帶數量。
    /// 改維度、刪列、改表頭維度三條路都一樣；擋下的行為不變。
    /// </summary>
    [Theory]
    [InlineData("all", "", false, true)]            // 佔用帳全看得到
    [InlineData("all", "數量", false, false)]       // 數量欄位隱藏
    [InlineData("all", "地點", false, false)]       // 維度隱藏
    [InlineData("all", "申請明細", false, false)]   // 鍵隱藏
    [InlineData("own", "", false, false)]           // 資料範圍受限
    [InlineData(null, "", false, false)]            // 沒有 Read
    [InlineData(null, "", true, true)]              // 沒有 Read，但看得到來源列的履約欄位
    [InlineData("own", "數量", true, true)]
    public async Task M2_Quantity_in_message_only_when_reader_can_see_it(string? holdScope, string hidden, bool heldVisible, bool shown)
    {
        var w = await SetupAsync();
        var (doc, line) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");

        var res = await _admin.PostAsJsonAsync($"{Base}/admin/groups", new { name = "申請人", locale = "zh-TW" });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        var group = (await JsonOf(res)).GetProperty("id").GetInt64();
        (await _admin.PutAsJsonAsync($"{Base}/admin/groups/{group}/members", new { userIds = new[] { Viewer } })).EnsureSuccessStatusCode();
        await GrantAsync(Doc, group, "all", edit: true);
        if (!heldVisible) await GrantAsync(Line, group, scope: null, hidden: await FieldIdAsync(Line, "已保留"));   // 明細的權限沿用表頭，只能設欄位
        await GrantAsync(Thing, group, "all");
        await GrantAsync(Place, group, "all");
        if (holdScope is not null) await GrantAsync(Hold, group, holdScope, hidden: hidden == "" ? null : await FieldIdAsync(Hold, hidden));

        var viewer = _app.AsUser(Viewer);
        foreach (var attempt in new[]
                 {
                     await PutLineAsync(viewer, doc, line, "物件", w.OtherThing), await PutLineAsync(viewer, doc, line, null), await PutAsync(viewer, doc, Doc, "地點", w.OtherPlace)
                 })
        {
            var body = await ConflictAsync(attempt, InUse);
            body.Should().Contain("請先按「放掉」", "套件提示照給");
            if (shown) body.Should().Contain("第 2 列還有佔用 37，");
            else body.Should().Contain("第 2 列還有佔用，").And.NotContain("37");
        }
    }

    private async Task GrantAsync(string module, long group, string? scope, bool edit = false, long? hidden = null)
    {
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = scope is null ? Array.Empty<object>() : [new { groupId = group, privileges = new { read = true, add = false, edit, delete = false, printExport = false, pricing = false, approve = false }, scope }],
            users = Array.Empty<object>(), fields = hidden is null ? Array.Empty<object>() : [new { fieldId = hidden, groupId = group, access = "hidden" }], options = Array.Empty<object>()
        });
        await OkAsync(res);
    }

    // ---- M4：每個維度都守 ----

    /// <summary>
    /// M4：地點取自表頭、表頭經參照、明細、明細經參照；逐子列佔用時物件取自所屬明細列（經明細參照讀一層）。改到來源欄位就 409，
    /// 不相干的欄位照常；全部釋放之後可改。
    /// </summary>
    [Theory]
    [InlineData("b-line", HeaderPlace, LineThing, "表頭:地點")]
    [InlineData("b-line", """{ "from": { "side": "header", "via": "b-doc.zone", "field": "b-zone.place" } }""", LineThing, "表頭:區域")]
    [InlineData("b-line", """{ "from": { "side": "line", "field": "b-line.place" } }""", LineThing, "明細:地點")]
    [InlineData("b-line", """{ "from": { "side": "line", "via": "b-line.zone", "field": "b-zone.place" } }""", LineThing, "明細:區域")]
    [InlineData("b-part", HeaderPlace, """{ "from": { "side": "line", "via": "b-part.line", "field": "b-line.thing" } }""", "表頭:地點")]
    [InlineData("b-part", HeaderPlace, """{ "from": { "side": "line", "via": "b-part.line", "field": "b-line.thing" } }""", "明細:物件")]
    public async Task M4_Dimension_source_is_guarded_wherever_it_comes_from(string each, string place, string thing, string guarded)
    {
        var w = await SetupAsync(Package(place, thing, each));
        var (doc, line) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");
        var label = guarded.Split(':')[1];
        Task<HttpResponseMessage> Change(string field) => guarded.StartsWith("表頭", StringComparison.Ordinal)
            ? PutAsync(_admin, doc, Doc, field, field == "說明" ? "x" : field == "地點" ? w.OtherPlace : w.OtherZone)
            : PutLineAsync(_admin, doc, line, field, field == "說明" ? "x" : field == "地點" ? w.OtherPlace : field == "物件" ? w.OtherThing : w.OtherZone);

        await OkAsync(await Change("說明"));
        // 同一張單上不是維度來源的地點／區域照常可改（改到的只有來源欄位才擋）
        if (label is "地點" or "區域") await OkAsync(await Change(label == "地點" ? "區域" : "地點"));
        (await ConflictAsync(await Change(label), InUse)).Should().Contain("還有佔用 37").And.Contain($"不能改「{label}」");
        await ActAsync(doc, "tln-let-go");
        await OkAsync(await Change(label), "全部釋放之後可改：");
    }

    /// <summary>M4：追不回單一來源欄位的維度，不鎖來源時整份拒絕；鎖來源（事實鎖擋著）照舊可用。</summary>
    [Theory]
    [InlineData("""{ "chain": [ { "from": { "side": "line", "field": "b-line.place" } }, { "from": { "side": "header", "field": "b-doc.place" } } ] }""", "")]
    [InlineData("""{ "lookup": { "module": "b-zone", "match": [ { "field": "b-zone.name", "const": "區域甲" } ], "value": "b-zone.place", "asSystem": true } }""", "")]
    [InlineData("""{ "from": { "as": "spot" } }""",
        """{ "code": "spot", "kind": "create", "target": "b-place", "each": "b-line", "as": "spot", "set": [ { "to": "b-place.name", "from": { "side": "line", "field": "b-line.note" } } ] }, """)]
    public async Task M4_Untraceable_dimension_is_rejected_unless_source_is_locked(string place, string before)
    {
        var rejected = await OpenAsync(Package(place, before: before));
        var body = await Body(rejected);
        rejected.IsSuccessStatusCode.Should().BeFalse(body);
        body.Should().Contain("佔用不鎖來源時");

        using var other = new TestApp();
        var admin = other.AsUser();
        var imported = await admin.PostAsync($"{Base}/apps/packages/import", new StringContent(Package(place, locks: true, before: before), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await admin.PostAsJsonAsync($"{Base}/apps/packages/test-alline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
    }

    // ---- 設計器：同一個 EventValidator ----

    /// <summary>設計器另建事件走同一份驗證：固定值的維度可以、取值鏈拒絕（M4）；提示寫在鎖來源的佔用上拒絕（S2），鎖來源不寫提示可以。</summary>
    [Fact]
    public async Task Designer_uses_the_same_rules_for_dimensions_and_hint()
    {
        var w = await SetupAsync();
        var place = await FieldIdAsync(Hold, "地點");
        var stored = (await JsonOf(await _admin.GetAsync($"{Base}/events/tln-hold-now"))).GetRawText();
        async Task<HttpResponseMessage> PostAsync(string key, Action<JsonObject, JsonObject> edit)
        {
            var ev = JsonNode.Parse(stored)!.AsObject();
            ev["key"] = key;
            ev.Remove("id");
            var claim = ev["definition"]!["effects"]![0]!.AsObject();
            edit(claim, claim["set"]!.AsArray().OfType<JsonObject>().Single(s => (long)s["to"]! == place));
            return await _admin.PostAsync($"{Base}/events", new StringContent(ev.ToJsonString(), Encoding.UTF8, "application/json"));
        }
        static async Task RejectedAsync(HttpResponseMessage res, string text)
        {
            var body = await Body(res);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
            body.Should().Contain(text);
        }

        var constant = await PostAsync("tln-const", (_, set) => { set.Remove("from"); set["const"] = w.Place; });
        constant.IsSuccessStatusCode.Should().BeTrue(await Body(constant));
        await RejectedAsync(await PostAsync("tln-chain", (_, set) =>
        {
            var from = set["from"]!.DeepClone();
            set.Remove("from");
            set["chain"] = new JsonArray(new JsonObject { ["from"] = from });
        }), "佔用不鎖來源時");
        foreach (var locks in new bool?[] { null, true })
            await RejectedAsync(await PostAsync("tln-hint", (claim, _) => { if (locks is null) claim.Remove("locksSource"); else claim["locksSource"] = locks; }), "inUseHint");
        var locked = await PostAsync("tln-lock", (claim, _) => { claim.Remove("locksSource"); claim.Remove("inUseHint"); });
        locked.IsSuccessStatusCode.Should().BeTrue(await Body(locked));
    }
}
