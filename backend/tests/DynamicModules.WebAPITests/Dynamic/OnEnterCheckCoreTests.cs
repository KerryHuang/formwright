using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 D-105「進入狀態時才驗」的核心測試：不開任何內建積木包，沿用 <see cref="SubLineCoreTests.Package"/> 的臨時套件
/// （單據 → 明細 → 分配），另掛兩條檢查：
/// 分配合計要等於數量（彙總對數字欄位，D-106）；明細數量要大於 0（與分配無關的第二個用途）。
/// 草稿可存未完成的單，表頭進入「已過帳」時才擋；訊息用 {f:欄位} 帶出是哪一列（D-107）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class OnEnterCheckCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tsl-doc", Line = "tsl-line", Alloc = "tsl-alloc";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public OnEnterCheckCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    internal const string Checks = """
        ,
          "checks": [
            { "code": "tsl-alloc-match", "name": { "zh-TW": "分配合計等於數量" }, "active": true, "module": "sl-line",
              "groupBy": ["sl-line.doc", "sl-line.name"], "function": "sum", "field": "sl-line.allocQty", "where": null,
              "assert": { "op": "eq", "limit": { "const": null, "field": "sl-line.qty", "via": null } },
              "message": { "zh-TW": "#{f:name} 分配 {value}，與數量 {limit} 不符" },
              "onEnter": { "status": "sl-doc.status", "states": ["posted"] } },
            { "code": "tsl-qty-positive", "name": { "zh-TW": "數量大於零" }, "active": true, "module": "sl-line",
              "groupBy": ["sl-line.doc", "sl-line.name"], "function": "count", "field": null,
              "where": { "all": [ { "field": "sl-line.qty", "op": "lte", "value": 0 } ] },
              "assert": { "op": "lte", "limit": { "const": 0, "field": null, "via": null } },
              "message": { "zh-TW": "#{f:name} 數量必須大於 0" },
              "onEnter": { "status": "sl-doc.status", "states": ["posted"] } }
          ]
        """;

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task SetupAsync(int format = 22)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(format, events: Checks), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
    }

    private static object AllocRow(Dictionary<string, string> a, string code, decimal qty) =>
        new { values = new Dictionary<string, object> { [a["代號"]] = code, [a["數量"]] = qty } };

    private async Task<JsonElement> CreateDocAsync(params (string Name, decimal Qty, object[] Allocs)[] lines)
    {
        var d = await FieldsByLabel(_admin, Doc);
        var l = await FieldsByLabel(_admin, Line);
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "OE-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = lines.Select(x => (object)new
                {
                    values = new Dictionary<string, object> { [l["品名"]] = x.Name, [l["數量"]] = x.Qty },
                    details = new Dictionary<string, object[]> { [Alloc] = x.Allocs }
                }).ToArray()
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, "草稿可以存未完成的單：" + await Body(res));
        return await JsonOf(res);
    }

    private async Task<HttpResponseMessage> PostAsync(JsonElement doc)
    {
        var d = await FieldsByLabel(_admin, Doc);
        return await _admin.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object> { [d["狀態"]] = await StatusAsync(d["狀態"], "已過帳") },
            rowVersion = doc.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<string> StatusAsync(string fieldKey, string label) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == fieldKey)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == label).GetProperty("value").GetString()!;

    [Fact]
    public async Task AllocationShort_DraftSaved_PostRejectedWithRowAndGap_ThenFixedAndPosted()
    {
        await SetupAsync();
        var a = await FieldsByLabel(_admin, Alloc);
        var doc = await CreateDocAsync(("甲", 100m, [AllocRow(a, "A", 60m)]), ("乙", 5m, [AllocRow(a, "B", 5m)]));

        var post = await PostAsync(doc);
        var body = await Body(post);
        post.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#甲 分配 60，與數量 100 不符").And.NotContain("#乙");

        // 補齊分配後再過帳
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}"));
        var nameKey = (await FieldsByLabel(_admin, Line))["品名"];
        var line = current.GetProperty("details").GetProperty(Line).EnumerateArray()
            .Single(r => r.GetProperty("values").GetProperty(nameKey).GetString() == "甲");
        var fix = await _admin.PutAsJsonAsync($"{Base}/records/{current.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object>(), rowVersion = current.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { id = line.GetProperty("id").GetInt64(), rowVersion = line.GetProperty("rowVersion").GetString(),
                    values = new Dictionary<string, object>(), details = new Dictionary<string, object[]> { [Alloc] = [AllocRow(a, "C", 40m)] } }]
            }
        });
        fix.StatusCode.Should().Be(HttpStatusCode.OK, await Body(fix));
        var posted = await PostAsync(await JsonOf(fix));
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(posted));
    }

    /// <summary>第二個用途（與分配無關）：明細數量要大於 0，草稿照存、過帳才擋。</summary>
    [Fact]
    public async Task LineQtyNotPositive_DraftSaved_PostRejected()
    {
        await SetupAsync();
        var doc = await CreateDocAsync(("甲", 0m, []), ("乙", 3m, []));
        var post = await PostAsync(doc);
        var body = await Body(post);
        post.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#甲 數量必須大於 0");
        body.Should().Contain("#乙 分配 0，與數量 3 不符", "兩條進入狀態的檢查都評估");
    }

    /// <summary>明細的進入狀態檢查，條件引用下拉欄位：要帶著選項求值，不能回「條件值格式錯誤」。</summary>
    [Fact]
    public async Task WhereOnEnumField_EvaluatedWithOptions()
    {
        const string check = """
            ,
              "checks": [
                { "code": "tsl-no-service", "name": { "zh-TW": "服務列不能過帳" }, "active": true, "module": "sl-line",
                  "groupBy": ["sl-line.doc", "sl-line.name"], "function": "count", "field": null,
                  "where": { "all": [ { "field": "sl-line.kind", "op": "eq", "value": "opt_service" } ] },
                  "assert": { "op": "lte", "limit": { "const": 0, "field": null, "via": null } },
                  "message": { "zh-TW": "#{f:name} 服務列不能過帳" },
                  "onEnter": { "status": "sl-doc.status", "states": ["posted"] } }
              ]
            """;
        const string name = """{ "code": "name", "type": "text", "label": { "zh-TW": "品名" }, "config": { "required": true } },""";
        const string kind = """
            { "code": "kind", "type": "enum", "label": { "zh-TW": "類別" },
              "options": [ { "code": "goods", "label": { "zh-TW": "貨品" }, "color": null },
                           { "code": "service", "label": { "zh-TW": "服務" }, "color": null } ],
              "config": { "defaultValue": "opt_service" } },
            """;
        var package = SubLineCoreTests.Package(events: check);
        package.Should().Contain(name);
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(package.Replace(name, name + kind), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));

        var post = await PostAsync(await CreateDocAsync(("甲", 1m, [])));
        var body = await Body(post);
        post.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#甲 服務列不能過帳");
    }

    /// <summary>
    /// 負向（r2 遺留）：不經使用者轉移、由事件把表頭改進「已過帳」時，進入狀態的檢查照樣評估（同一個寫入管線的檢查階段）。
    /// 觸發單建立時以 update 效果設單據狀態；分配不足就整筆被拒、單據仍是草稿，分配齊全才轉成功。
    /// </summary>
    [Fact]
    public async Task EventSetsStatusToPosted_OnEnterChecksStillEvaluated()
    {
        const string poke = """
            ,
                { "code": "sl-poke", "key": "tsl-poke", "name": { "zh-TW": "觸發單" }, "kind": "standalone", "titleField": "note",
                  "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                    { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "sl-doc" } } },
                    { "code": "note", "type": "text", "label": { "zh-TW": "說明" } } ] } ] }
            """;
        const string events = """
            , "events": [ { "code": "tsl-poke-posts", "name": { "zh-TW": "觸發單過帳單據" }, "active": true, "source": "sl-poke",
                "trigger": { "on": "create" }, "when": null,
                "effects": [ { "code": "post", "kind": "update", "target": "sl-doc", "via": "sl-poke.doc",
                               "set": [ { "to": "sl-doc.status", "const": "opt_posted" } ] } ] } ]
            """;
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(22, extraModules: poke, events: Checks + events), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));

        var a = await FieldsByLabel(_admin, Alloc);
        var p = await FieldsByLabel(_admin, "tsl-poke");
        var d = await FieldsByLabel(_admin, Doc);
        var draft = await StatusAsync(d["狀態"], "草稿");
        var posted = await StatusAsync(d["狀態"], "已過帳");
        async Task<HttpResponseMessage> PokeAsync(JsonElement doc) => await _admin.PostAsJsonAsync($"{Base}/modules/tsl-poke/records", new
        {
            values = new Dictionary<string, object> { [p["單據"]] = doc.GetProperty("id").GetInt64(), [p["說明"]] = "過帳" }
        });
        async Task<string?> StatusOfAsync(JsonElement doc) =>
            (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}"))).GetProperty("values").GetProperty(d["狀態"]).GetString();

        var shortDoc = await CreateDocAsync(("甲", 100m, [AllocRow(a, "A", 60m)]));
        var rejected = await PokeAsync(shortDoc);
        var body = await Body(rejected);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#甲 分配 60，與數量 100 不符");
        (await StatusOfAsync(shortDoc)).Should().Be(draft, "整筆回滾");

        var fullDoc = await CreateDocAsync(("乙", 5m, [AllocRow(a, "B", 5m)]));
        var ok = await PokeAsync(fullDoc);
        ok.StatusCode.Should().Be(HttpStatusCode.Created, await Body(ok));
        (await StatusOfAsync(fullDoc)).Should().Be(posted);
    }

    /// <summary>
    /// 取消切換（s2g5 fix1 評估 WithDetailsOfCancelToggledAsync）：聚合依兩層上的表頭排除取消單的子表列（D-110），
    /// 表頭從取消轉回來時子表列重新計入，子表上的一般檢查（非進入狀態）也要重驗。
    /// 子表檢查「分配代號全系統不重複」：單一作廢後單二用同代號可存；單一轉回草稿時要被擋。
    /// </summary>
    [Fact]
    public async Task UncancelHeader_SubLineChecksReevaluated()
    {
        const string check = """
            , "checks": [ { "code": "tsl-alloc-code-unique", "name": { "zh-TW": "分配代號不重複" }, "active": true, "module": "sl-alloc",
                "groupBy": ["sl-alloc.code"], "function": "count", "field": null, "where": null,
                "assert": { "op": "lte", "limit": { "const": 1, "field": null, "via": null } },
                "message": { "zh-TW": "分配代號 {f:code} 重複" } } ]
            """;
        var package = SubLineCoreTests.Package(22, events: check)
            .Replace("""{ "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null } ],""",
                """{ "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null }, { "code": "void", "label": { "zh-TW": "作廢" }, "color": null } ],""")
            .Replace("""{ "option": "posted", "readOnly": true } ],""", """{ "option": "posted", "readOnly": true }, { "option": "void", "readOnly": true, "cancelled": true } ],""")
            .Replace("""{ "from": "draft", "to": "posted", "groups": [] } ]""",
                """{ "from": "draft", "to": "posted", "groups": [] }, { "from": "draft", "to": "void", "groups": [] }, { "from": "void", "to": "draft", "groups": [] } ]""");
        package.Should().Contain("\"void\", \"readOnly\": true, \"cancelled\": true").And.Contain("\"from\": \"void\"");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));

        var a = await FieldsByLabel(_admin, Alloc);
        var d = await FieldsByLabel(_admin, Doc);
        async Task<HttpResponseMessage> SetStatusAsync(JsonElement doc, string label) =>
            await _admin.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
            {
                values = new Dictionary<string, object> { [d["狀態"]] = await StatusAsync(d["狀態"], label) },
                rowVersion = doc.GetProperty("rowVersion").GetString()
            });

        var first = await CreateDocAsync(("甲", 5m, [AllocRow(a, "A", 5m)]));
        var voided = await SetStatusAsync(first, "作廢");
        voided.StatusCode.Should().Be(HttpStatusCode.OK, await Body(voided));
        await CreateDocAsync(("乙", 5m, [AllocRow(a, "A", 5m)]));   // 單一作廢，代號 A 可再用

        var back = await SetStatusAsync(await JsonOf(voided), "草稿");
        var body = await Body(back);
        back.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("分配代號 A 重複");
    }

    [Fact]
    public async Task OnEnter_InFormat21_PackageRejected()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(22, events: Checks).Replace("\"formatVersion\": 22", "\"formatVersion\": 21"), Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("onEnter");
    }

    /// <summary>設計器保存（讀出再原樣存回）保留 onEnter 與訊息佔位；狀態欄位不是最上層表頭的流程欄位時拒絕。</summary>
    [Fact]
    public async Task Designer_RoundTripKeepsOnEnter_WrongStatusRejected()
    {
        await SetupAsync();
        var check = await JsonOf(await _admin.GetAsync($"{Base}/checks/tsl-alloc-match"));
        var def = check.GetProperty("definition");
        def.GetProperty("onEnter").GetProperty("states").GetArrayLength().Should().Be(1);
        def.GetProperty("message").GetProperty("zh-TW").GetString().Should().MatchRegex(@"^#\{f:\d+\} 分配");

        var saved = await _admin.PutAsJsonAsync($"{Base}/checks/tsl-alloc-match", new
        {
            key = "tsl-alloc-match", name = check.GetProperty("name"), moduleKey = Line, active = true, definition = def
        });
        saved.StatusCode.Should().Be(HttpStatusCode.OK, await Body(saved));
        (await JsonOf(saved)).GetProperty("definition").GetProperty("onEnter").GetProperty("statusFieldId").GetInt64()
            .Should().Be(def.GetProperty("onEnter").GetProperty("statusFieldId").GetInt64());

        var wrong = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(def.GetRawText())!;
        wrong["onEnter"] = JsonSerializer.SerializeToElement(new { statusFieldId = def.GetProperty("fieldId").GetInt64(), states = new[] { 1 } });
        var rejected = await _admin.PutAsJsonAsync($"{Base}/checks/tsl-alloc-match", new
        {
            key = "tsl-alloc-match", name = check.GetProperty("name"), moduleKey = Line, active = true, definition = wrong
        });
        var body = await Body(rejected);
        rejected.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        // fix2 N11：onEnter 只能由積木包宣告，設計器帶不同的值一律擋下
        body.Should().Contain("這個設定由積木包宣告");
    }

    [Fact]
    public async Task Package_WrongStatusField_InstallRejected()
    {
        // 狀態欄位不是最上層表頭的流程狀態欄位：套件解析狀態時先擋（CheckValidator 是第二道）。設計器已不能改 onEnter，這是唯一的寫入入口
        var wrong = Checks.Replace("\"status\": \"sl-doc.status\", \"states\": [\"posted\"] } },", "\"status\": \"sl-line.qty\", \"states\": [\"posted\"] } },");
        wrong.Should().NotBe(Checks);
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(22, events: wrong), Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.IsSuccessStatusCode.Should().BeFalse(body);
        body.Should().Contain("onEnter");
    }
    /// <summary>
    /// fix2 N4：同一個請求裡表頭連續轉移（草稿 → 已過帳 → 完成），合併後的日誌只剩「草稿 → 完成」；
    /// 進入「已過帳」的檢查仍要執行。用一張「觸發單」，建立時事件依序把單據改成已過帳、再改成完成。
    /// </summary>
    [Fact]
    public async Task N4_TwoTransitionsInOneRequest_IntermediateStateStillChecked()
    {
        const string poke = """
            ,
            { "code": "sl-poke", "key": "tsl-poke", "name": { "zh-TW": "觸發單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "sl-doc" } } } ] } ] }
            """;
        const string events = Checks + """
            ,
              "events": [ { "code": "tsl-poke-advance", "name": { "zh-TW": "觸發單推進單據" }, "active": true, "source": "sl-poke",
                "trigger": { "on": "create" }, "when": null,
                "effects": [
                  { "code": "post", "kind": "update", "target": "sl-doc", "via": "sl-poke.doc", "set": [ { "to": "sl-doc.status", "const": "opt_posted" } ] },
                  { "code": "done", "kind": "update", "target": "sl-doc", "via": "sl-poke.doc", "set": [ { "to": "sl-doc.status", "const": "opt_done" } ] } ] } ]
            """;
        var json = SubLineCoreTests.Package(22, extraModules: poke, events: events)
            .Replace("""{ "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null } ],""",
                """{ "code": "posted", "label": { "zh-TW": "已過帳" }, "color": null }, { "code": "done", "label": { "zh-TW": "完成" }, "color": null } ],""")
            .Replace("""{ "option": "posted", "readOnly": true } ],""", """{ "option": "posted" }, { "option": "done", "readOnly": true } ],""")
            .Replace("""[ { "from": "draft", "to": "posted", "groups": [] } ]""",
                """[ { "from": "draft", "to": "posted", "groups": [] }, { "from": "posted", "to": "done", "groups": [] } ]""");
        json.Should().Contain("opt_done").And.Contain("\"option\": \"done\"").And.Contain("\"to\": \"done\"");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));

        var doc = await CreateDocAsync(("甲", 0m, []));
        var p = await FieldsByLabel(_admin, "tsl-poke");
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/tsl-poke/records", new
        {
            values = new Dictionary<string, object> { [p["單號"]] = "P-1", [p["單據"]] = doc.GetProperty("id").GetInt64() }
        });
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("#甲 數量必須大於 0");
    }

    /// <summary>
    /// 最終審查 F檢1：同一個請求裡表頭兩次進入同一狀態（草稿 → 已過帳 → 草稿 → 已過帳），檢查帶表頭 when：
    /// 第一次進入時條件不成立，第二次成立。第二次進入要照當次的 when 評估，不能因為第一次已「進入過」就略過。
    /// </summary>
    [Fact]
    public async Task FC1_SameStateEnteredTwiceInOneRequest_SecondEntryEvaluatedWithItsOwnWhen()
    {
        const string poke = """
            ,
            { "code": "sl-poke", "key": "tsl-poke", "name": { "zh-TW": "觸發單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "sl-doc" } } } ] } ] }
            """;
        const string events = """
            ,
              "checks": [
                { "code": "tsl-qty-positive", "name": { "zh-TW": "數量大於零" }, "active": true, "module": "sl-line",
                  "groupBy": ["sl-line.doc", "sl-line.name"], "function": "count", "field": null,
                  "where": { "all": [ { "field": "sl-line.qty", "op": "lte", "value": 0 } ] },
                  "assert": { "op": "lte", "limit": { "const": 0, "field": null, "via": null } },
                  "message": { "zh-TW": "#{f:name} 數量必須大於 0" },
                  "onEnter": { "status": "sl-doc.status", "states": ["posted"],
                               "when": { "all": [ { "field": "sl-doc.no", "op": "eq", "value": "GO" } ] } } }
              ],
              "events": [ { "code": "tsl-poke-bounce", "name": { "zh-TW": "觸發單來回推進單據" }, "active": true, "source": "sl-poke",
                "trigger": { "on": "create" }, "when": null,
                "effects": [
                  { "code": "post1", "kind": "update", "target": "sl-doc", "via": "sl-poke.doc", "set": [ { "to": "sl-doc.status", "const": "opt_posted" } ] },
                  { "code": "back", "kind": "update", "target": "sl-doc", "via": "sl-poke.doc",
                    "set": [ { "to": "sl-doc.status", "const": "opt_draft" }, { "to": "sl-doc.no", "const": "GO" } ] },
                  { "code": "post2", "kind": "update", "target": "sl-doc", "via": "sl-poke.doc", "set": [ { "to": "sl-doc.status", "const": "opt_posted" } ] } ] } ]
            """;
        var json = SubLineCoreTests.Package(22, extraModules: poke, events: events)
            .Replace("""{ "option": "posted", "readOnly": true } ],""", """{ "option": "posted" } ],""")
            .Replace("""[ { "from": "draft", "to": "posted", "groups": [] } ]""",
                """[ { "from": "draft", "to": "posted", "groups": [] }, { "from": "posted", "to": "draft", "groups": [] } ]""");
        json.Should().Contain("\"from\": \"posted\", \"to\": \"draft\"").And.Contain("{ \"option\": \"posted\" } ]");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));

        var doc = await CreateDocAsync(("甲", 0m, []));
        var p = await FieldsByLabel(_admin, "tsl-poke");
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/tsl-poke/records", new
        {
            values = new Dictionary<string, object> { [p["單號"]] = "P-1", [p["單據"]] = doc.GetProperty("id").GetInt64() }
        });
        var body = await Body(res);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, "第二次進入已過帳時單號是 GO，檢查要執行：" + body);
        body.Should().Contain("#甲 數量必須大於 0");
    }
}
