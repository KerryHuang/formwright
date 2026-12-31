using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 C-08 新增依鍵比對與效果間引用、C-05 事件逐子表列（T-G60 子表與比對部分）：不開內建積木包。
/// 單據過帳時對每個子表列（sl-alloc）依代號找或建標籤（sl-tag，match），再建記號（sl-mark）指向那個標籤（as）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class MatchAsCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tsl-doc", Line = "tsl-line", Alloc = "tsl-alloc", Tag = "tsl-tag", Mark = "tsl-mark";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public MatchAsCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Modules = """
        ,
            { "code": "sl-tag", "key": "tsl-tag", "name": { "zh-TW": "標籤" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" }, "config": { "required": true } } ] } ] },
            { "code": "sl-mark", "key": "tsl-mark", "name": { "zh-TW": "記號" }, "kind": "standalone", "titleField": "note",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "tag", "type": "reference", "label": { "zh-TW": "標籤" },
                  "config": { "refTarget": { "kind": "module", "key": "sl-tag" }, "required": true, "isFilterable": true } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3 } },
                { "code": "note", "type": "text", "label": { "zh-TW": "說明" }, "config": {} } ] } ] }
        """;

    private static string Events(string mode, string message = "") => $$"""
        , "events": [ { "code": "tsl-post", "name": { "zh-TW": "過帳" }, "active": true, "source": "sl-doc",
            "trigger": { "on": "transition", "from": ["draft"], "to": "posted" }, "when": null,
            "effects": [
              { "code": "tag", "kind": "create", "target": "sl-tag", "each": "sl-alloc",
                "match": { "fields": ["sl-tag.code"], "mode": "{{mode}}"{{message}} }, "as": "tag",
                "set": [ { "to": "sl-tag.code", "from": { "side": "line", "field": "sl-alloc.code" } } ] },
              { "code": "mark", "kind": "create", "target": "sl-mark", "each": "sl-alloc",
                "set": [ { "to": "sl-mark.tag", "from": { "as": "tag" } },
                         { "to": "sl-mark.qty", "from": { "side": "line", "field": "sl-alloc.qty" } } ] } ] } ]
        """;

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task SetupAsync(string mode, string message = "")
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(extraModules: Modules, events: Events(mode, message)), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
    }

    private Task<HttpResponseMessage> PostDocAsync(string no, params (string Code, decimal Qty)[] allocs) => PostDocAsync(no, _admin, allocs);

    private async Task<HttpResponseMessage> PostDocAsync(string no, HttpClient c, params (string Code, decimal Qty)[] allocs)
    {
        var d = await FieldsByLabel(_admin, Doc);
        var l = await FieldsByLabel(_admin, Line);
        var a = await FieldsByLabel(_admin, Alloc);
        var created = await c.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = no },
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = new Dictionary<string, object> { [l["品名"]] = "甲", [l["數量"]] = allocs.Sum(x => x.Qty) },
                    details = new Dictionary<string, object[]> { [Alloc] = allocs.Select(x => (object)new { values = new Dictionary<string, object> { [a["代號"]] = x.Code, [a["數量"]] = x.Qty } }).ToArray() } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = await JsonOf(created);
        var status = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == d["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已過帳").GetProperty("value").GetString();
        return await c.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object?> { [d["狀態"]] = status }, rowVersion = doc.GetProperty("rowVersion").GetString()
        });
    }

    private async Task<List<JsonElement>> RowsAsync(string module) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("values")).ToList();

    [Fact]
    public async Task MatchUse_EachSubLine_CreatesOrReuses_AsLinksResult()
    {
        await SetupAsync("use");
        var posted = await PostDocAsync("SL-1", ("A", 60m), ("B", 40m));
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(posted));
        (await RowsAsync(Tag)).Should().HaveCount(2);
        var marks = await RowsAsync(Mark);
        marks.Should().HaveCount(2);
        var m = await FieldsByLabel(_admin, Mark);
        marks.Select(v => v.GetProperty(m["數量"]).GetDecimal()).Should().BeEquivalentTo([60m, 40m]);
        marks.Should().OnlyContain(v => v.GetProperty(m["標籤"]).ValueKind != JsonValueKind.Null);

        // 第二張單據用到已存在的 A：不再建標籤，記號指向原本的 A
        var again = await PostDocAsync("SL-2", ("A", 5m), ("C", 1m));
        again.StatusCode.Should().Be(HttpStatusCode.OK, await Body(again));
        var tags = await RowsAsync(Tag);
        tags.Should().HaveCount(3);
        var tagA = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Tag}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()
            .Single(x => x.GetProperty("title").GetString() == "A").GetProperty("id").GetInt64();
        static long RefId(JsonElement v) => v.ValueKind == JsonValueKind.Object ? v.GetProperty("id").GetInt64() : v.GetInt64();
        (await RowsAsync(Mark)).Count(v => RefId(v.GetProperty(m["標籤"])) == tagA).Should().Be(2);
    }

    /// <summary>
    /// #596：子表列屬於哪一列明細，選列與排序都照索引。保存值和索引不一致（存量異常）時順序不變，不會因為保存值少了就排到最後。
    /// </summary>
    [Theory]
    [InlineData("missing")]
    [InlineData("null")]
    [InlineData("sibling")]
    public async Task Issue596_EachSubLine_IsOrderedByTheIndexEvenWhenTheStoredValueDisagrees(string how)
    {
        await SetupAsync("use");
        var (d, l, a) = (await FieldsByLabel(_admin, Doc), await FieldsByLabel(_admin, Line), await FieldsByLabel(_admin, Alloc));
        object Row(string code) => new
        {
            values = new Dictionary<string, object> { [l["品名"]] = "列" + code, [l["數量"]] = 1 },
            details = new Dictionary<string, object[]> { [Alloc] = [new { values = new Dictionary<string, object> { [a["代號"]] = code, [a["數量"]] = 1 } }] }
        };
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "SL-9" }, details = new Dictionary<string, object[]> { [Line] = [Row("A"), Row("B"), Row("C")] }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = await JsonOf(created);
        var lines = doc.GetProperty("details").GetProperty(Line).EnumerateArray().ToList();
        var first = lines[0].GetProperty("details").GetProperty(Alloc)[0].GetProperty("id").GetInt64();
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == first);
            var values = JsonNode.Parse(row.ValuesJson)!.AsObject();
            if (how == "missing") values.Remove(a["明細"]).Should().BeTrue();
            else values[a["明細"]] = how == "null" ? null : JsonValue.Create(lines[2].GetProperty("id").GetInt64());
            row.ValuesJson = values.ToJsonString();
            db.SaveForTests();
        }

        var posted = await _admin.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object?> { [d["狀態"]] = await PostedAsync(d["狀態"]) }, rowVersion = doc.GetProperty("rowVersion").GetString()
        });
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(posted));

        var tags = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Tag}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray();
        tags.OrderBy(x => x.GetProperty("id").GetInt64()).Select(x => x.GetProperty("title").GetString()).Should().Equal("A", "B", "C");
    }

    private async Task<string?> PostedAsync(string statusKey) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == statusKey)
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已過帳").GetProperty("value").GetString();

    [Fact]
    public async Task MatchReject_Existing_409MatchExists_NothingWritten()
    {
        await SetupAsync("reject");
        (await PostDocAsync("SL-1", ("A", 1m))).StatusCode.Should().Be(HttpStatusCode.OK);
        var rejected = await PostDocAsync("SL-2", ("B", 1m), ("A", 2m));
        var body = await Body(rejected);
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("MatchExists").And.Contain("已有相同的標籤「A」");
        (await RowsAsync(Tag)).Should().HaveCount(1, "整筆回滾，B 也沒建");
        (await RowsAsync(Mark)).Should().HaveCount(1);
    }

    [Fact]
    public async Task FromAs_UnknownName_PackageRejected()
    {
        var bad = Events("use").Replace("\"from\": { \"as\": \"tag\" }", "\"from\": { \"as\": \"nope\" }");
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(extraModules: Modules, events: bad), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        var body = await Body(opened);
        opened.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("nope");
    }

    [Fact]
    public async Task Format21_MatchAndAs_Rejected()   // T-G53 步驟 1
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(format: 21, extraModules: Modules, events: Events("use"))
                .Replace("\"relation\": \"detail\", \"refTarget\": { \"kind\": \"module\", \"key\": \"sl-line\" }", "\"refTarget\": { \"kind\": \"module\", \"key\": \"sl-doc\" }"),
                Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("formatVersion 22 才支援 match").And.Contain("formatVersion 22 才支援 as");
    }

    /// <summary>D-108：reject 帶積木包提供的訊息，{f:限定欄位名} 換成比對到的記錄的值；錯誤碼仍是 MatchExists。</summary>
    [Fact]
    public async Task MatchReject_PackageMessage_UsedWithFieldValues()
    {
        await SetupAsync("reject", ", \"message\": { \"zh-TW\": \"代號「{f:sl-tag.code}」已用過，請加後綴\" }");
        (await PostDocAsync("SL-1", ("A", 1m))).StatusCode.Should().Be(HttpStatusCode.OK);
        var rejected = await PostDocAsync("SL-2", ("A", 2m));
        var body = await Body(rejected);
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("MatchExists").And.Contain("代號「A」已用過，請加後綴").And.NotContain("已有相同的");
    }

    /// <summary>
    /// 審查 R1（D-112）：非管理員 sales01 能過帳單據、但讀不到標籤模組；撞到管理員建的標籤時，409 不能帶出標籤標題（機密名稱）
    /// 與非比對鍵的欄位，只留比對鍵（他自己輸入的代號）。管理員撞號時照常看得到標題。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task R1_MatchReject_TargetUnreadable_NoTitleOrOtherFieldsLeaked(bool custom)
    {
        var json = SubLineCoreTests.Package(extraModules: Modules
                .Replace("\"key\": \"tsl-tag\", \"name\": { \"zh-TW\": \"標籤\" }, \"kind\": \"standalone\", \"titleField\": \"code\"",
                    "\"key\": \"tsl-tag\", \"name\": { \"zh-TW\": \"標籤\" }, \"kind\": \"standalone\", \"titleField\": \"secret\"")
                .Replace("{ \"code\": \"code\", \"type\": \"text\", \"label\": { \"zh-TW\": \"代號\" }, \"config\": { \"required\": true } } ] } ] },",
                    "{ \"code\": \"code\", \"type\": \"text\", \"label\": { \"zh-TW\": \"代號\" }, \"config\": { \"required\": true } },\n"
                    + "                { \"code\": \"secret\", \"type\": \"text\", \"label\": { \"zh-TW\": \"名稱\" } } ] } ] },"),
            events: Events("reject", custom ? ", \"message\": { \"zh-TW\": \"代號「{f:sl-tag.code}」已被「{f:sl-tag.secret}」使用\" }" : ""));
        json.Should().Contain("\"titleField\": \"secret\"").And.Contain("\"code\": \"secret\"");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        (await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var t = await FieldsByLabel(_admin, Tag);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{Tag}/records",
            new { values = new Dictionary<string, object> { [t["代號"]] = "A", [t["名稱"]] = "機密名稱" } })).StatusCode.Should().Be(HttpStatusCode.Created);
        var granted = await _admin.PutAsJsonAsync($"{Base}/modules/{Doc}/permissions", new
        {
            groups = new[] { new { groupId = DashboardTestKit.GroupId(_app, "sales"),
                privileges = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = true, approve = false }, scope = "all" } },
            users = Array.Empty<object>(), fields = Array.Empty<object>(), options = Array.Empty<object>()
        });
        granted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(granted));
        var sales = _app.AsUser("sales01");
        (await sales.GetAsync($"{Base}/modules/{Tag}/records/paged?currentPage=1&pagesSize=10")).IsSuccessStatusCode.Should().BeFalse("前提：sales01 讀不到標籤");

        var rejected = await PostDocAsync("SL-9", sales, ("A", 1m));
        var body = await Body(rejected);
        rejected.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        body.Should().Contain("MatchExists").And.NotContain("機密名稱");
        if (custom) body.Should().Contain("代號「A」已被「…」使用");

        var byAdmin = await Body(await PostDocAsync("SL-10", _admin, ("A", 1m)));
        byAdmin.Should().Contain(custom ? "代號「A」已被「機密名稱」使用" : "機密名稱", "看得到的人照常揭露");
    }

    /// <summary>T-G53 步驟 2：事件編輯器看不懂 match、as，存檔沒帶就保留原值（含撞號訊息）；帶了不同的 match 拒絕。</summary>
    [Fact]
    public async Task DesignerSave_MatchAndAsOmitted_Kept_ChangedRejected()
    {
        await SetupAsync("reject", ", \"message\": { \"zh-TW\": \"代號「{f:sl-tag.code}」已用過\" }");
        async Task<JsonObject> EventAsync() =>
            JsonNode.Parse(await (await _admin.GetAsync($"{Base}/events/tsl-post")).Content.ReadAsStringAsync())!.AsObject();
        var stored = await EventAsync();
        var match = stored["definition"]!["effects"]![0]!["match"]!.ToJsonString();
        match.Should().Contain("message");

        var omitted = (JsonObject)stored.DeepClone();
        var fx = omitted["definition"]!["effects"]![0]!.AsObject();
        fx.Remove("match");
        fx.Remove("as");
        omitted["active"] = false;
        var ok = await _admin.PutAsJsonAsync($"{Base}/events/tsl-post", omitted);
        ok.StatusCode.Should().Be(HttpStatusCode.OK, await Body(ok));
        var after = (await EventAsync())["definition"]!["effects"]![0]!.AsObject();
        after["match"]!.ToJsonString().Should().Be(match);
        after["as"]!.GetValue<string>().Should().Be("tag");

        var changed = (JsonObject)stored.DeepClone();
        changed["definition"]!["effects"]![0]!["match"]!["mode"] = "use";
        (await _admin.PutAsJsonAsync($"{Base}/events/tsl-post", changed)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }
}
