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
/// M4 不鎖來源的佔用，每個維度都追得回一個來源欄位而且都守得住，追不回的在驗證時拒絕；
/// N2 寫入後還有未釋放的量、而且維度和這一列現在的維度不同才擋（依維度分組，不正負相抵）；刪列時任何維度有量就擋。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AllocationSourceLineTests : IDisposable
{
    private const string Thing = "tln-thing", Place = "tln-place", Zone = "tln-zone", Stock = "tln-stock", Hold = "tln-hold";
    private const string Doc = "tln-doc", Line = "tln-line", Part = "tln-part";
    private const string Viewer = "sales01", InUse = "AllocationSourceInUse";
    private const string HeaderPlace = """{ "from": { "side": "header", "field": "b-doc.place" } }""";
    private const string LineThing = """{ "from": { "side": "line", "field": "b-line.thing" } }""";
    private const string LinePlace = """{ "from": { "side": "line", "field": "b-line.place" } }""";
    private const string ParentThing = """{ "from": { "side": "line", "via": "b-part.line", "field": "b-line.thing" } }""";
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
        var claim = $$"""
            { "code": "claim", "kind": "claim", "target": "b-hold", "each": "{{each}}", "key": "b-hold.{{key}}", {{(locks ? "" : "\"locksSource\": false, \"inUseHint\": { \"zh-TW\": \"請先按「放掉」\" }, ")}}
                "amount": { "side": "line", "expr": "{{{each}}.qty}" }, "onShort": "partial", "set": [ {{To("thing", thing)}}, {{To("place", place)}} ] }
            """;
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
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" }, "options": [ { "code": "draft", "label": { "zh-TW": "草稿" }, "color": null }, { "code": "sent", "label": { "zh-TW": "送出" }, "color": null } ],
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
          "workflows": [ { "module": "b-doc", "statusField": "status", "initial": "draft", "states": [ { "option": "draft" }, { "option": "sent" } ],
            "transitions": [ { "from": "draft", "to": "sent", "groups": [] } ] } ],
          "traceTotals": [ { "target": "b-line.held", "module": "b-hold", "trace": "b-hold.line", "sum": "b-hold.qty" } ],
          "events": [
            { "code": "tln-hold-now", "name": { "zh-TW": "先保留" }, "active": true, "source": "b-doc", "trigger": { "on": "action", "from": ["draft"] }, "when": null,
              "effects": [ {{before}} {{claim}} ] },
            { "code": "tln-hold-send", "name": { "zh-TW": "送出保留" }, "active": true, "source": "b-doc", "trigger": { "on": "transition", "from": ["draft"], "to": "sent" }, "when": null,
              "effects": [ {{before}} {{claim}} ] },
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
        foreach (var (t, p) in new[] { (thing, place), (other, place), (thing, elsewhere), (other, elsewhere) })
            await CreateAsync(Stock, new() { ["物件"] = t, ["地點"] = p, ["數量"] = 100, ["說明"] = "期初" });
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

    /// <summary>
    /// #563：餘額帳被佔用帳引用時，移除它的流水帳設定回 409 並列出佔用帳名稱，什麼都不改；先移除佔用帳的設定之後才移得掉。
    /// （餘額帳已經不在時「不連累其他寫入」由上面的 balanceGone 案例守住。）
    /// </summary>
    [Fact]
    public async Task BalanceLedger_referenced_by_allocation_cannot_be_removed_563()
    {
        (await OpenAsync(Package())).StatusCode.Should().Be(HttpStatusCode.Created);

        var blocked = await _admin.DeleteAsync($"{Base}/modules/{Stock}/ledger");

        blocked.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(blocked));
        (await Body(blocked)).Should().Contain("「保留」");
        (await _admin.GetAsync($"{Base}/modules/{Stock}/ledger")).StatusCode.Should().Be(HttpStatusCode.OK);
        var hold = await _admin.DeleteAsync($"{Base}/modules/{Hold}/ledger");
        hold.IsSuccessStatusCode.Should().BeTrue(await Body(hold));
        var removed = await _admin.DeleteAsync($"{Base}/modules/{Stock}/ledger");
        removed.IsSuccessStatusCode.Should().BeTrue(await Body(removed));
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

    /// <summary>維度取自哪裡：逐明細或逐子列、地點與物件的來源、要改的來源欄位（所在:標籤）。</summary>
    public static TheoryData<string, string, string, string> Sources => new()
    {
        { "b-line", HeaderPlace, LineThing, "表頭:地點" },
        { "b-line", """{ "from": { "side": "header", "via": "b-doc.zone", "field": "b-zone.place" } }""", LineThing, "表頭:區域" },
        { "b-line", LinePlace, LineThing, "明細:地點" },
        { "b-line", """{ "from": { "side": "line", "via": "b-line.zone", "field": "b-zone.place" } }""", LineThing, "明細:區域" },
        { "b-part", HeaderPlace, ParentThing, "表頭:地點" },
        { "b-part", HeaderPlace, ParentThing, "明細:物件" }
    };

    /// <summary>
    /// M4：地點取自表頭、表頭經參照、明細、明細經參照；逐子列佔用時物件取自所屬明細列（經明細參照讀一層）。改到來源欄位就 409，
    /// 不相干的欄位照常；全部釋放之後可改。
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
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

    /// <summary>#565：同一次存檔改表頭維度又刪掉還有佔用的明細列：刪列由那一列自己判斷，回佔用中，不是佔用設定失效。</summary>
    [Theory]
    [InlineData("b-line", LineThing)]
    [InlineData("b-part", ParentThing)]
    public async Task M5_Header_dimension_change_with_line_delete_reports_in_use_565(string each, string thing)
    {
        var w = await SetupAsync(Package(HeaderPlace, thing, each));
        var (doc, line) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");
        var d = await FieldsByLabel(_admin, Doc);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        var row = current.GetProperty("details").GetProperty(Line).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == line);
        var before = await _admin.GetStringAsync($"{Base}/records/{doc}");

        var res = await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = new Dictionary<string, object?> { [d["地點"]] = w.OtherPlace }, rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [Line] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object?>(), _delete = true }] }
        });

        (await ConflictAsync(res, InUse)).Should().Contain("還有佔用 37").And.Contain("不能刪除");
        (await _admin.GetStringAsync($"{Base}/records/{doc}")).Should().Be(before, "整筆回滾");
    }

    // ---- N2：只有舊維度的量才擋 ----

    /// <summary>同一次存檔改表頭與第 2 列（標籤 → 值）；<paramref name="send"/> 時一起送出（觸發佔用）。</summary>
    private async Task<HttpResponseMessage> SaveAsync(long doc, long line, Dictionary<string, object?> header, Dictionary<string, object?> values, bool send)
    {
        var (d, l) = (await FieldsByLabel(_admin, Doc), await FieldsByLabel(_admin, Line));
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        var row = current.GetProperty("details").GetProperty(Line).EnumerateArray().Single(r => r.GetProperty("id").GetInt64() == line);
        var head = header.ToDictionary(v => d[v.Key], v => v.Value);
        if (send) head[d["狀態"]] = await StatusAsync("送出");
        return await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = head, rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]> { [Line] = [new { id = line, rowVersion = row.GetProperty("rowVersion").GetString(), values = values.ToDictionary(v => l[v.Key], v => v.Value) }] }
        });
    }

    private async Task<string> StatusAsync(string label) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .Single(f => f.GetProperty("label").GetProperty("zh-TW").GetString() == "狀態").GetProperty("options").EnumerateArray()
            .Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;

    /// <summary>保留帳依（物件、地點）加總，去掉 0。</summary>
    private async Task<Dictionary<(long Thing, long Place), decimal>> HeldAsync() =>
        (await HoldRowsAsync()).GroupBy(r => (r.Thing, r.Place)).Select(g => (g.Key, Qty: g.Sum(r => r.Qty))).Where(g => g.Qty != 0).ToDictionary(g => g.Key, g => g.Qty);

    private async Task<List<(long Id, long Thing, long Place, decimal Qty)>> HoldRowsAsync()
    {
        var k = await FieldsByLabel(_admin, Hold);
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var module = await db.Set<Module>().AsNoTracking().SingleAsync(m => m.Key == Hold);
        return (await db.Set<Domain.Entities.Dynamic.Record>().AsNoTracking().Where(r => r.ModuleId == module.Id && !r.DeleteFlag).OrderBy(r => r.Id).ToListAsync()).Select(r =>
        {
            var v = JsonDocument.Parse(r.ValuesJson).RootElement;
            return (r.Id, v.GetProperty(k["物件"]).GetInt64(), v.GetProperty(k["地點"]).GetInt64(), v.GetProperty(k["數量"]).GetDecimal());
        }).ToList();
    }

    /// <summary>
    /// N2：同一次存檔改了維度的來源、又觸發佔用。原本沒有佔用時可過，量全部落在新維度；原本就有佔用時 409、只報舊維度的量，整筆回滾。
    /// </summary>
    [Theory]
    [MemberData(nameof(Sources))]
    public async Task N2_Changing_dimension_and_claiming_in_one_save(string each, string place, string thing, string changed)
    {
        var w = await SetupAsync(Package(place, thing, each));
        var label = changed.Split(':')[1];
        object value = label switch { "地點" => w.OtherPlace, "區域" => w.OtherZone, _ => w.OtherThing };
        var target = label == "物件" ? (w.OtherThing, w.Place) : (w.Thing, w.OtherPlace);
        Task<HttpResponseMessage> Send(long doc, long line, Dictionary<string, object?> more)
        {
            var edit = new Dictionary<string, object?> { [label] = value };
            return changed.StartsWith("表頭", StringComparison.Ordinal) ? SaveAsync(doc, line, edit, more, send: true)
                : SaveAsync(doc, line, [], more.Concat(edit).ToDictionary(x => x.Key, x => x.Value), send: true);
        }

        var (fresh, freshLine) = await DocAsync(w);
        await OkAsync(await Send(fresh, freshLine, []), "沒有舊佔用：");
        (await HeldAsync()).Should().Equal(new Dictionary<(long, long), decimal> { [target] = 37 });

        var (doc, line) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");
        var before = await _admin.GetStringAsync($"{Base}/records/{doc}");
        var held = await HeldAsync();
        held.Should().Contain((w.Thing, w.Place), 37);
        // 數量一起加到 50：逐明細佔用時新維度會先補 13，訊息仍只報舊維度的 37
        (await ConflictAsync(await Send(doc, line, new() { ["數量"] = 50 }), InUse)).Should().Contain("還有佔用 37").And.Contain($"不能改「{label}」");
        (await HeldAsync()).Should().Equal(held);
        (await _admin.GetStringAsync($"{Base}/records/{doc}")).Should().Be(before, "整筆回滾");
    }

    /// <summary>
    /// N2：不同維度一正一負相抵成 0，舊維度仍有未釋放的量就擋（改維度、刪列都一樣），數量只算舊維度的正數。
    /// 用畫面上的「沖銷」弄出來，或直接改帳（舊資料）；人工沖銷的列算下游，刪列會先被追溯守衛擋，所以刪列用後者驗。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task N2_Opposite_quantities_in_two_dimensions_do_not_cancel_out(bool byReversal)
    {
        var w = await SetupAsync(Package(LinePlace));
        var (doc, line) = await DocAsync(w);
        foreach (var place in new[] { w.Place, w.OtherPlace })
        {
            await OkAsync(await PutLineAsync(_admin, doc, line, "地點", place));
            await ActAsync(doc, "tln-hold-now");
            await ActAsync(doc, "tln-let-go");
        }
        // 依序是：甲 +37、甲 -37、乙 +37、乙 -37；沖銷「甲的釋放」與「乙的保留」後是甲 +37、乙 -37
        var rows = await HoldRowsAsync();
        rows.Select(r => (r.Place, r.Qty)).Should().Equal((w.Place, 37m), (w.Place, -37m), (w.OtherPlace, 37m), (w.OtherPlace, -37m));
        foreach (var row in byReversal ? new[] { rows[1], rows[2] } : [])
        {
            var reversed = await _admin.PostAsJsonAsync($"{Base}/records/{row.Id}/reverse", new { });
            reversed.StatusCode.Should().Be(HttpStatusCode.Created, await Body(reversed));
        }
        if (!byReversal)
        {
            // 甲的釋放改記到乙：甲 +37、乙 -37 +37 -37
            var (field, key) = (await FieldIdAsync(Hold, "地點"), (await FieldsByLabel(_admin, Hold))["地點"]);
            await DbAsync(async db =>
            {
                var release = await db.Set<Domain.Entities.Dynamic.Record>().SingleAsync(r => r.Id == rows[1].Id);
                var values = JsonNode.Parse(release.ValuesJson)!;
                values[key] = w.OtherPlace;
                release.ValuesJson = values.ToJsonString();
                (await db.Set<RecordIndex>().SingleAsync(i => i.RecordId == release.Id && i.FieldId == field)).RefKey = $"{w.OtherPlace}";
            });
        }
        (await HeldAsync()).Should().BeEquivalentTo(new Dictionary<(long, long), decimal> { [(w.Thing, w.Place)] = 37, [(w.Thing, w.OtherPlace)] = -37 });

        (await ConflictAsync(await PutLineAsync(_admin, doc, line, "物件", w.OtherThing), InUse)).Should().Contain("還有佔用 37");
        if (byReversal) await ConflictAsync(await PutLineAsync(_admin, doc, line, null), "不能刪除");
        else (await ConflictAsync(await PutLineAsync(_admin, doc, line, null), InUse)).Should().Contain("還有佔用 37");
        await OkAsync(await PutLineAsync(_admin, doc, line, "地點", w.Place), "改回和未釋放的量同一個維度，就是正常的佔用：");
    }

    /// <summary>N2：經參照讀一層時比的是讀出來的維度；換成另一個指到同一地點的區域，佔用仍然對得上，不擋。</summary>
    [Fact]
    public async Task N2_Reference_change_that_keeps_the_same_dimension_is_allowed()
    {
        var w = await SetupAsync(Package("""{ "from": { "side": "header", "via": "b-doc.zone", "field": "b-zone.place" } }"""));
        var (doc, _) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");
        var twin = await CreateAsync(Zone, new() { ["名稱"] = "區域甲之二", ["地點"] = w.Place });
        await OkAsync(await PutAsync(_admin, doc, Doc, "區域", twin));
        await ConflictAsync(await PutAsync(_admin, doc, Doc, "區域", w.OtherZone), InUse);
        await ConflictAsync(await PutAsync(_admin, doc, Doc, "區域", null), InUse);
    }

    /// <summary>N2、D-85：存著的宣告算不出現在的維度（舊資料）時 409，不當成對得上而放行；用不到它的寫入照常。</summary>
    [Fact]
    public async Task N2_Unreadable_current_dimension_is_conflict_not_pass()
    {
        var w = await SetupAsync();
        var (doc, line) = await DocAsync(w);
        await ActAsync(doc, "tln-hold-now");
        var place = await FieldIdAsync(Hold, "地點");
        await DbAsync(async db =>
        {
            foreach (var ev in (await db.Set<ModuleEvent>().ToListAsync()).Where(e => e.Key is "tln-hold-now" or "tln-hold-send"))
                ev.Definition = ev.Definition with
                {
                    Effects = ev.Definition.Effects.Select(fx => fx with
                    {
                        Set = fx.Set!.Select(s => s.To == place ? s with { From = null, Formula = new EventFormula("header", "1") } : s).ToList()
                    }).ToList()
                };
        });
        await OkAsync(await PutLineAsync(_admin, doc, line, "說明", "改說明"));
        await ConflictAsync(await PutLineAsync(_admin, doc, line, "物件", w.OtherThing), "AllocationDefinitionBroken");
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
