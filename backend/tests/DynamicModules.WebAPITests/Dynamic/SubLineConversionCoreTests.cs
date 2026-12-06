using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s2g5 C-05 轉換複製子表（D-109）與明細追溯指向子表列：不開內建積木包，沿用 <see cref="SubLineCoreTests.Package"/>
/// （單據 → 明細 → 分配），另加「回單」（明細 → 回分配，回分配的追溯欄位指向來源分配列）與帶 subLines 的轉換。全部虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SubLineConversionCoreTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string Doc = "tsl-doc", Line = "tsl-line", Alloc = "tsl-alloc", Ret = "tsl-ret", RetLine = "tsl-ret-line", RetAlloc = "tsl-ret-alloc";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public SubLineConversionCoreTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private const string Modules = """
        ,
            { "code": "sl-ret", "key": "tsl-ret", "name": { "zh-TW": "回單" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" } },
                { "code": "fromDoc", "type": "reference", "label": { "zh-TW": "原單據" },
                  "config": { "readOnly": true, "refTarget": { "kind": "module", "key": "sl-doc" } } } ] } ] },
            { "code": "sl-ret-line", "key": "tsl-ret-line", "name": { "zh-TW": "回單明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "ret", "type": "reference", "label": { "zh-TW": "回單" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "sl-ret" } } },
                { "code": "sourceLine", "type": "reference", "label": { "zh-TW": "原明細" },
                  "config": { "relation": "lineTrace", "readOnly": true, "refTarget": { "kind": "module", "key": "sl-line" } } },
                { "code": "name", "type": "text", "label": { "zh-TW": "品名" } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3 } } ] } ] },
            { "code": "sl-ret-alloc", "key": "tsl-ret-alloc", "name": { "zh-TW": "回分配" }, "kind": "standalone", "titleField": "code",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "line", "type": "reference", "label": { "zh-TW": "回單明細" },
                  "config": { "relation": "detail", "refTarget": { "kind": "module", "key": "sl-ret-line" } } },
                { "code": "sourceAlloc", "type": "reference", "label": { "zh-TW": "原分配" },
                  "config": { "relation": "lineTrace", "readOnly": true, "refTarget": { "kind": "module", "key": "sl-alloc" } } },
                { "code": "code", "type": "text", "label": { "zh-TW": "代號" } },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 3 } } ] } ] }
        """;

    private const string Conversions = """
        ,
          "conversions": [ { "code": "tsl-doc-to-ret", "name": { "zh-TW": "單據轉回單" }, "active": true, "source": "sl-doc", "target": "sl-ret",
            "sourceStates": ["posted"],
            "header": { "sourceField": "sl-ret.fromDoc", "copy": [ { "from": "sl-doc.no", "to": "sl-ret.no" } ] },
            "lines": { "sourceModule": "sl-line", "targetModule": "sl-ret-line", "sourceLineField": "sl-ret-line.sourceLine",
              "quantity": { "from": "sl-line.qty", "to": "sl-ret-line.qty" },
              "copy": [ { "from": "sl-line.name", "to": "sl-ret-line.name" } ],
              "subLines": { "sourceModule": "sl-alloc", "targetModule": "sl-ret-alloc", "sourceField": "sl-ret-alloc.sourceAlloc",
                "copy": [ { "from": "sl-alloc.code", "to": "sl-ret-alloc.code" }, { "from": "sl-alloc.qty", "to": "sl-ret-alloc.qty" } ] } } } ]
        """;

    private static async Task<string> Body(HttpResponseMessage res) => SalesRig.Text(await res.Content.ReadAsStringAsync());

    private async Task SetupAsync(int format = 22)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(format, extraModules: Modules, events: Conversions), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
    }

    private async Task<(JsonElement Doc, long LineId, List<long> AllocIds)> PostedDocAsync()
    {
        var d = await FieldsByLabel(_admin, Doc);
        var l = await FieldsByLabel(_admin, Line);
        var a = await FieldsByLabel(_admin, Alloc);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{Doc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "CV-1" },
            details = new Dictionary<string, object[]>
            {
                [Line] = [new { values = new Dictionary<string, object> { [l["品名"]] = "甲", [l["數量"]] = 100m },
                    details = new Dictionary<string, object[]> { [Alloc] = [
                        new { values = new Dictionary<string, object> { [a["代號"]] = "A", [a["數量"]] = 60m } },
                        new { values = new Dictionary<string, object> { [a["代號"]] = "B", [a["數量"]] = 40m } } ] } }]
            }
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = await JsonOf(created);
        var status = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Doc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == d["狀態"])
            .GetProperty("options").EnumerateArray().Single(o => o.GetProperty("label").GetProperty("zh-TW").GetString() == "已過帳").GetProperty("value").GetString();
        var posted = await _admin.PutAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}", new
        {
            values = new Dictionary<string, object?> { [d["狀態"]] = status }, rowVersion = doc.GetProperty("rowVersion").GetString()
        });
        posted.StatusCode.Should().Be(HttpStatusCode.OK, await Body(posted));
        var line = doc.GetProperty("details").GetProperty(Line)[0];
        var allocs = line.GetProperty("details").GetProperty(Alloc).EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).ToList();
        return (doc, line.GetProperty("id").GetInt64(), allocs);
    }

    private Task<HttpResponseMessage> ConvertAsync(long docId, long lineId, decimal qty) =>
        _admin.PostAsJsonAsync($"{Base}/records/{docId}/conversions/tsl-doc-to-ret/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = qty } } });

    private static long RefId(JsonElement v) => v.ValueKind == JsonValueKind.Object ? v.GetProperty("id").GetInt64() : v.GetInt64();

    [Fact]
    public async Task Convert_CopiesSubLines_WithTraceToSourceSubLine()
    {
        await SetupAsync();
        var (doc, lineId, allocIds) = await PostedDocAsync();
        var res = await ConvertAsync(doc.GetProperty("id").GetInt64(), lineId, 30m);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        var ret = await JsonOf(res);
        var record = ret.TryGetProperty("record", out var r) ? r : ret;
        var retId = record.GetProperty("id").GetInt64();

        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{retId}"));
        var retLine = reread.GetProperty("details").GetProperty(RetLine)[0];
        var rows = retLine.GetProperty("details").GetProperty(RetAlloc).EnumerateArray().ToList();
        var ra = await FieldsByLabel(_admin, RetAlloc);
        rows.Select(x => x.GetProperty("values").GetProperty(ra["代號"]).GetString()).Should().Equal("A", "B");
        rows.Select(x => x.GetProperty("values").GetProperty(ra["數量"]).GetDecimal()).Should().Equal(60m, 40m);
        rows.Select(x => RefId(x.GetProperty("values").GetProperty(ra["原分配"]))).Should().Equal(allocIds, "明細追溯指向來源子表列");
    }

    [Fact]
    public async Task Convert_SourceSubLineModuleClosed_NotCopied_LineStillConverted()
    {
        await SetupAsync();
        var (doc, lineId, _) = await PostedDocAsync();
        // 讀不到來源子表（模組關閉）：不複製子表，明細照轉
        var closed = await _admin.PostAsync($"{Base}/modules/{Alloc}/deactivate", null);
        closed.IsSuccessStatusCode.Should().BeTrue(await Body(closed));
        var res = await ConvertAsync(doc.GetProperty("id").GetInt64(), lineId, 30m);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        var ret = await JsonOf(res);
        var record = ret.TryGetProperty("record", out var r) ? r : ret;
        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}"));
        var retLine = reread.GetProperty("details").GetProperty(RetLine)[0];
        (retLine.TryGetProperty("details", out var dd) && dd.ValueKind == JsonValueKind.Object && dd.TryGetProperty(RetAlloc, out var rows)
            ? rows.GetArrayLength() : 0).Should().Be(0);
    }

    private async Task GrantSalesAsync(string module, bool read, params (string Label, string Access)[] fields)
    {
        var sales = DashboardTestKit.GroupId(_app, "sales");
        var keys = await FieldsByLabel(_admin, module);
        var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/{module}"));
        var ids = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .ToDictionary(f => f.GetProperty("key").GetString()!, f => f.GetProperty("id").GetInt64());
        var put = await _admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new
        {
            groups = read
                ? new object[] { new { groupId = sales, privileges = new { read = true, add = true, edit = true, delete = true, printExport = true, pricing = true, approve = false }, scope = "all" } }
                : Array.Empty<object>(),
            users = Array.Empty<object>(),
            fields = fields.Select(f => (object)new { fieldId = ids[keys[f.Label]], groupId = sales, access = f.Access }).ToArray(),
            options = Array.Empty<object>()
        });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await Body(put));
    }

    /// <summary>負向（r2 遺留）：操作者看不到來源子表被複製的欄位（數量隱藏）：不複製子表，明細照轉，不外洩隱藏的值。</summary>
    [Fact]
    public async Task Convert_SourceSubLineFieldHidden_NotCopied_LineStillConverted()
    {
        await SetupAsync();
        var (doc, lineId, _) = await PostedDocAsync();
        await GrantSalesAsync(Doc, read: true);
        await GrantSalesAsync(Ret, read: true);
        await GrantSalesAsync(Alloc, read: false, ("數量", "hidden"));
        var res = await _app.AsUser("sales01").PostAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}/conversions/tsl-doc-to-ret/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = 30m } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        var ret = await JsonOf(res);
        var record = ret.TryGetProperty("record", out var r) ? r : ret;
        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}"));
        var retLine = reread.GetProperty("details").GetProperty(RetLine)[0];
        (retLine.TryGetProperty("details", out var dd) && dd.ValueKind == JsonValueKind.Object && dd.TryGetProperty(RetAlloc, out var rows)
            ? rows.GetArrayLength() : 0).Should().Be(0, "看不到的欄位不複製，整個子表不帶");
    }

    /// <summary>負向（r2 遺留）：操作者讀不到來源單據（子表的讀取權取自根表頭）：轉換被拒，什麼都沒建。</summary>
    [Fact]
    public async Task Convert_SourceUnreadable_Rejected_NothingCreated()
    {
        await SetupAsync();
        var (doc, lineId, _) = await PostedDocAsync();
        await GrantSalesAsync(Doc, read: false);
        await GrantSalesAsync(Ret, read: true);
        var res = await _app.AsUser("sales01").PostAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}/conversions/tsl-doc-to-ret/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = 30m } } });
        res.IsSuccessStatusCode.Should().BeFalse(await Body(res));
        var page = await JsonOf(await _admin.GetAsync($"{Base}/modules/{Ret}/records/paged?pageSize=10"));
        page.GetProperty("items").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task SubLines_InFormat21_Rejected()
    {
        var json = SubLineCoreTests.Package(22, extraModules: Modules, events: Conversions).Replace("\"formatVersion\": 22", "\"formatVersion\": 21");
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("subLines");
    }
    /// <summary>fix2 N12：subLines 的必填鍵省略或為 null 不能被正規化吞掉；模組代號不存在、欄位不屬於子表時回驗證錯誤，不拋例外。</summary>
    [Theory]
    [InlineData("omitCopy")]
    [InlineData("nullCopy")]
    [InlineData("unknownSourceModule")]
    [InlineData("unknownTargetModule")]
    [InlineData("fieldNotInSubModule")]
    public async Task N12_SubLines_BadInput_RejectedWithValidationError(string variant)
    {
        const string copy = "\"copy\": [ { \"from\": \"sl-alloc.code\", \"to\": \"sl-ret-alloc.code\" }, { \"from\": \"sl-alloc.qty\", \"to\": \"sl-ret-alloc.qty\" } ]";
        var events = variant switch
        {
            "omitCopy" => System.Text.RegularExpressions.Regex.Replace(Conversions, ",\\s*" + System.Text.RegularExpressions.Regex.Escape(copy), ""),
            "nullCopy" => Conversions.Replace(copy, "\"copy\": null"),
            "unknownSourceModule" => Conversions.Replace("\"sourceModule\": \"sl-alloc\"", "\"sourceModule\": \"sl-nope\""),
            "unknownTargetModule" => Conversions.Replace("\"targetModule\": \"sl-ret-alloc\"", "\"targetModule\": \"sl-nope\""),
            _ => Conversions.Replace("{ \"from\": \"sl-alloc.code\", \"to\": \"sl-ret-alloc.code\" }", "{ \"from\": \"sl-line.name\", \"to\": \"sl-ret-alloc.code\" }"),
        };
        events.Should().NotBe(Conversions);
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(22, extraModules: Modules, events: events), Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        if (imported.StatusCode == HttpStatusCode.Created)
        {
            var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() });
            body = await Body(opened);
            opened.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        }
        else imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("subLines");
    }
    /// <summary>fix2 C4：子表轉換複製的欄位被刪除預檢列為轉換引用（繞過停用守衛直接改庫成停用，模擬可進入刪除的狀態）。</summary>
    [Fact]
    public async Task C4_SubLineCopyField_DeleteCheckListsConversion()
    {
        await SetupAsync();
        var key = (await FieldsByLabel(_admin, Alloc))["代號"];
        var id = (await JsonOf(await _admin.GetAsync($"{Base}/modules/{Alloc}"))).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).Single(f => f.GetProperty("key").GetString() == key).GetProperty("id").GetInt64();
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            (await db.Set<Field>().SingleAsync(f => f.Id == id)).Status = FieldStatus.Inactive;
            await db.SaveChangesAsync();
        }
        var preview = await _admin.GetAsync($"{Base}/fields/{id}/delete-check");
        var body = await Body(preview);
        var check = await JsonOf(preview);
        check.GetProperty("canDelete").GetBoolean().Should().BeFalse(body);
        check.GetProperty("blockers").EnumerateArray().Select(b => b.GetProperty("kind").GetString()).Should().Contain("conversion", body);
    }
    /// <summary>
    /// fix2 N3（D-129）：子表追溯欄位被權限設成唯讀時，操作者不能靠轉換把來源列 Id 寫進去——整個子表不複製（同看不到來源欄位），明細照轉。
    /// </summary>
    [Fact]
    public async Task N3_SubLineTraceFieldReadOnlyByPermission_SubLinesNotCopied_LineStillConverted()
    {
        await SetupAsync();
        var (doc, lineId, _) = await PostedDocAsync();
        await GrantSalesAsync(Doc, read: true);
        await GrantSalesAsync(Ret, read: true);
        await GrantSalesAsync(RetAlloc, read: false, ("原分配", "readOnly"));
        var res = await _app.AsUser("sales01").PostAsJsonAsync($"{Base}/records/{doc.GetProperty("id").GetInt64()}/conversions/tsl-doc-to-ret/convert",
            new { lines = new[] { new { sourceLineId = lineId, quantity = 30m } } });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await Body(res));
        var ret = await JsonOf(res);
        var record = ret.TryGetProperty("record", out var r) ? r : ret;
        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{record.GetProperty("id").GetInt64()}"));
        var retLine = reread.GetProperty("details").GetProperty(RetLine)[0];
        (retLine.TryGetProperty("details", out var dd) && dd.ValueKind == JsonValueKind.Object && dd.TryGetProperty(RetAlloc, out var rows)
            ? rows.GetArrayLength() : 0).Should().Be(0, "追溯欄位寫不進去就整個子表不複製，不建缺追溯的子表列");
    }
    private const string QtyCopy = "{ \"from\": \"sl-alloc.qty\", \"to\": \"sl-ret-alloc.qty\" }";

    /// <summary>
    /// fix2 N9（D-134，核心、不開庫存）：subLines 宣告 quantity 後，第二次轉換預填「來源量 − 已轉量」，扣完的列不帶。
    /// 回單（沒有流程）第一次轉換後把 A 改成 20；第二次 A 帶 40、B 已轉滿不帶。
    /// </summary>
    [Fact]
    public async Task N9_SubLinesQuantity_SecondConversionPrefillsRemaining()
    {
        var events = Conversions.Replace(", " + QtyCopy + " ] } } } ]", " ], \"quantity\": " + QtyCopy + " } } } ]");
        events.Should().NotBe(Conversions);
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(22, extraModules: Modules, events: events), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        (await _admin.PostAsJsonAsync($"{Apps}/packages/test-subline/open", new { groupMap = new Dictionary<string, object>() }))
            .StatusCode.Should().Be(HttpStatusCode.Created);
        var (doc, lineId, _) = await PostedDocAsync();
        var ra = await FieldsByLabel(_admin, RetAlloc);

        var first = await ConvertAsync(doc.GetProperty("id").GetInt64(), lineId, 30m);
        first.StatusCode.Should().Be(HttpStatusCode.Created, await Body(first));
        var firstRec = await JsonOf(first);
        var firstId = (firstRec.TryGetProperty("record", out var fr) ? fr : firstRec).GetProperty("id").GetInt64();
        var reread = await JsonOf(await _admin.GetAsync($"{Base}/records/{firstId}"));
        var retLine = reread.GetProperty("details").GetProperty(RetLine)[0];
        var rows = retLine.GetProperty("details").GetProperty(RetAlloc).EnumerateArray().ToList();
        rows.Select(x => x.GetProperty("values").GetProperty(ra["數量"]).GetDecimal()).Should().Equal(60m, 40m);
        var edit = await _admin.PutAsJsonAsync($"{Base}/records/{firstId}", new
        {
            values = new Dictionary<string, object>(), rowVersion = reread.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [RetLine] = [new { id = retLine.GetProperty("id").GetInt64(), rowVersion = retLine.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object>(),
                    details = new Dictionary<string, object[]> { [RetAlloc] = [new { id = rows[0].GetProperty("id").GetInt64(), rowVersion = rows[0].GetProperty("rowVersion").GetString(),
                        values = new Dictionary<string, object> { [ra["數量"]] = 20m } }] } }]
            }
        });
        edit.StatusCode.Should().Be(HttpStatusCode.OK, await Body(edit));

        var second = await ConvertAsync(doc.GetProperty("id").GetInt64(), lineId, 30m);
        second.StatusCode.Should().Be(HttpStatusCode.Created, await Body(second));
        var secondRec = await JsonOf(second);
        var secondId = (secondRec.TryGetProperty("record", out var sr) ? sr : secondRec).GetProperty("id").GetInt64();
        var line2 = (await JsonOf(await _admin.GetAsync($"{Base}/records/{secondId}"))).GetProperty("details").GetProperty(RetLine)[0];
        line2.GetProperty("details").GetProperty(RetAlloc).EnumerateArray()
            .Select(x => (x.GetProperty("values").GetProperty(ra["代號"]).GetString(), x.GetProperty("values").GetProperty(ra["數量"]).GetDecimal()))
            .Should().Equal(("A", 40m));
    }

    /// <summary>fix2 N9：quantity 要有 sourceField（扣已轉量靠追溯），沒有就匯入拒絕。</summary>
    [Fact]
    public async Task N9_SubLinesQuantityWithoutSourceField_Rejected()
    {
        var events = Conversions.Replace(", " + QtyCopy + " ] } } } ]", " ], \"quantity\": " + QtyCopy + " } } } ]")
            .Replace("\"sourceField\": \"sl-ret-alloc.sourceAlloc\",", "");
        events.Should().NotContain("sourceAlloc\",");
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(SubLineCoreTests.Package(22, extraModules: Modules, events: events), Encoding.UTF8, "application/json"));
        var body = await Body(imported);
        imported.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("subLines.quantity");
    }
}
