using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #535：佔用帳的次數量（alt）索引缺漏時，一般釋放與重新調和都要 fail closed（AllocationIndexIncomplete），
/// 不能主數量照釋放、次數量寫 0 而殘留（佔 240／次數量 10，完整釋放後次數量仍剩 10）。
/// </summary>
public sealed partial class AllocationCoreTests
{
    /// <summary>在變更重新調和的套件上加一個「取消」狀態與一般釋放事件（each＝false 以表頭為鍵，true 以明細列為鍵）。</summary>
    private static string ReleasePackage(bool each = false)
    {
        var pkg = JsonNode.Parse(ResyncPackage(each))!.AsObject();
        var wf = pkg["workflows"]![0]!.AsObject();
        wf["states"]!.AsArray().Add(JsonNode.Parse("""{ "option": "cancelled" }"""));
        wf["transitions"]!.AsArray().Add(JsonNode.Parse("""{ "from": "confirmed", "to": "cancelled", "groups": [] }"""));
        var statusField = pkg["modules"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == "r-doc")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => f!["code"]!.GetValue<string>() == "status")!;
        statusField["options"]!.AsArray().Add(JsonNode.Parse("""{ "code": "cancelled", "label": { "zh-TW": "已取消" }, "color": null }"""));
        var effect = each
            ? """{ "code": "release", "kind": "release", "target": "r-hold", "each": "r-line", "key": "r-hold.line", "set": [ { "to": "r-hold.tag", "const": "釋放" } ] }"""
            : """{ "code": "release", "kind": "release", "target": "r-hold", "key": "r-hold.doc", "set": [ { "to": "r-hold.tag", "const": "釋放" } ] }""";
        pkg["events"]!.AsArray().Add(JsonNode.Parse($$"""
            { "code": "tal-r-release", "name": { "zh-TW": "取消釋放" }, "active": true, "source": "r-doc",
              "trigger": { "on": "transition", "from": ["confirmed"], "to": "cancelled" }, "when": null,
              "effects": [ {{effect}} ] }
            """));
        return pkg.ToJsonString();
    }

    /// <summary>
    /// 匯入並開啟套件，建立 10 箱、換算率 24 的需求單並確認（佔 240、次數量 10）；回傳需求單與物件 id。
    /// lines＞0 時（each 套件）建立那麼多列明細，每列 240、換算率 24。
    /// </summary>
    private async Task<(long Doc, long Thing)> ConfirmedDocAsync(string package, int lines = 0)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-resync/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var thing = await CreateAsync(Thing, ("名稱", "物件甲"));
        await CreateAsync(Stock, ("物件", thing), ("數量", 1000), ("說明", "期初"));
        var box = await CreateAsync(RUnit, ("名稱", "箱"));
        var d = await FieldsByLabel(_admin, RDoc);
        var l = await FieldsByLabel(_admin, RLine);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{RDoc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "RD-1", [d["物件"]] = thing, [d["數量"]] = 10, [d["單位"]] = box, [d["換算率"]] = 24 },
            details = lines > 0
                ? new Dictionary<string, object[]>
                {
                    [RLine] = Enumerable.Range(0, lines).Select(_ => (object)new
                    {
                        values = new Dictionary<string, object> { [l["物件"]] = thing, [l["數量"]] = 240, [l["換算率"]] = 24 }
                    }).ToArray()
                }
                : null
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = (await JsonOf(created)).GetProperty("id").GetInt64();
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") });
        return (doc, thing);
    }

    /// <summary>繞過守衛，移除佔用帳某欄位（預設次數量「單據數量」）的索引列；lastRecordOnly＝只刪最後一筆佔用列的（模擬多鍵時只有後面的鍵壞掉）。</summary>
    private async Task DropHoldIndexAsync(string label = "單據數量", bool lastRecordOnly = false)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var key = (await FieldsByLabel(_admin, RHold))[label];
        var field = await db.Set<Field>().SingleAsync(x => x.Key == key);
        var rows = await db.Set<RecordIndex>().Where(i => i.FieldId == field.Id).OrderBy(i => i.RecordId).ToListAsync();
        rows.Should().NotBeEmpty();
        db.Set<RecordIndex>().RemoveRange(lastRecordOnly ? rows.TakeLast(1) : rows);
        await db.SaveChangesAsync();
    }

    private async Task<List<JsonElement>> HoldValuesAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{RHold}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("values").Clone()).ToList();

    /// <summary>佔用列快照（排序後的原始 JSON），失敗前後要完全一致。</summary>
    private async Task<List<string>> HoldSnapshotAsync() => (await HoldValuesAsync()).Select(v => v.GetRawText()).Order().ToList();

    private async Task<int> FactCountAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<EventFact>().CountAsync();
    }

    private async Task<string> DocStatusAsync(long doc) =>
        (await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"))).GetProperty("values").GetProperty((await FieldsByLabel(_admin, RDoc))["狀態"]).GetString()!;

    /// <summary>失敗前先確認佔用是主 240／次 10（不是空集合），回傳失敗前的快照與單據狀態、事實筆數。</summary>
    private async Task<(List<string> Rows, string Status, int Facts)> BeforeAsync(long doc, decimal qty, decimal alt)
    {
        var h = await FieldsByLabel(_admin, RHold);
        var rows = await HoldValuesAsync();
        rows.Sum(v => v.GetProperty(h["數量"]).GetDecimal()).Should().Be(qty);
        rows.Sum(v => v.TryGetProperty(h["單據數量"], out var a) && a.ValueKind == JsonValueKind.Number ? a.GetDecimal() : 0m).Should().Be(alt);
        return (await HoldSnapshotAsync(), await DocStatusAsync(doc), await FactCountAsync());
    }

    private async Task AssertNothingChangedAsync(long doc, (List<string> Rows, string Status, int Facts) before)
    {
        (await HoldSnapshotAsync()).Should().Equal(before.Rows, "索引缺漏時整筆回滾，不能留下部分釋放列");
        (await DocStatusAsync(doc)).Should().Be(before.Status, "狀態轉移跟著回滾");
        (await FactCountAsync()).Should().Be(before.Facts, "事件事實跟著回滾");
    }

    private static async Task ShouldBeIncompleteAsync(HttpResponseMessage res)
    {
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(res));
        (await Body(res)).Should().Contain("AllocationIndexIncomplete");
    }

    [Fact]
    public async Task I535_Release_AltIndexMissing_FailsClosed_NoPartialRelease()
    {
        var (doc, _) = await ConfirmedDocAsync(ReleasePackage());
        await DropHoldIndexAsync();
        var before = await BeforeAsync(doc, 240m, 10m);

        await ShouldBeIncompleteAsync(await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已取消") }));
        await AssertNothingChangedAsync(doc, before);
    }

    [Fact]
    public async Task I535_Release_SecondKeyAltIndexMissing_RollsBackFirstKey()
    {
        var (doc, _) = await ConfirmedDocAsync(ReleasePackage(each: true), lines: 2);
        await DropHoldIndexAsync(lastRecordOnly: true);
        var before = await BeforeAsync(doc, 480m, 20m);
        before.Rows.Should().HaveCount(2);

        await ShouldBeIncompleteAsync(await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已取消") }));
        await AssertNothingChangedAsync(doc, before);
    }

    [Fact]
    public async Task I535_Resync_PartialRelease_AltIndexMissing_FailsClosed()
    {
        var (doc, _) = await ConfirmedDocAsync(ResyncPackage(each: false));
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("變更中") }, "改數量");
        await DropHoldIndexAsync();
        await PutDocAsync(doc, new() { ["數量"] = 5, ["換算率"] = 24 });
        var before = await BeforeAsync(doc, 240m, 10m);

        await ShouldBeIncompleteAsync(await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") }));
        await AssertNothingChangedAsync(doc, before);
    }

    /// <summary>完整釋放：換物件（維度變了）時舊維度整筆釋放，次數量索引缺漏一樣擋。</summary>
    [Fact]
    public async Task I535_Resync_FullRelease_AltIndexMissing_FailsClosed()
    {
        var (doc, _) = await ConfirmedDocAsync(ResyncPackage(each: false));
        var other = await CreateAsync(Thing, ("名稱", "物件乙"));
        await CreateAsync(Stock, ("物件", other), ("數量", 1000), ("說明", "期初"));
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("變更中") }, "換物件");
        await DropHoldIndexAsync();
        await PutDocAsync(doc, new() { ["物件"] = other });
        var before = await BeforeAsync(doc, 240m, 10m);

        await ShouldBeIncompleteAsync(await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") }));
        await AssertNothingChangedAsync(doc, before);
    }

    /// <summary>主數量索引缺漏時重新調和也是 409（ResyncAsync 原本沒包 AllocationSafeAsync，會是 500）。</summary>
    [Fact]
    public async Task I535_Resync_QtyIndexMissing_Conflict()
    {
        var (doc, _) = await ConfirmedDocAsync(ResyncPackage(each: false));
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("變更中") }, "改數量");
        await DropHoldIndexAsync("數量");
        await PutDocAsync(doc, new() { ["數量"] = 5, ["換算率"] = 24 });
        var before = await BeforeAsync(doc, 240m, 10m);

        await ShouldBeIncompleteAsync(await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") }));
        await AssertNothingChangedAsync(doc, before);
    }

    /// <summary>次數量欄位不能取消可篩選與可排序（比照數量，釋放時靠索引加總）。</summary>
    [Fact]
    public async Task I535_AltField_CannotDropIndex()
    {
        await ConfirmedDocAsync(ResyncPackage(each: false));
        var f = await FieldAsync(RHold, "單據數量");
        var config = JsonSerializer.Deserialize<Dictionary<string, object?>>(f.GetProperty("config").GetRawText())!;
        config["isFilterable"] = false;
        config["isSortable"] = false;
        var res = await _admin.PutAsJsonAsync($"{Base}/fields/{f.GetProperty("id").GetInt64()}", new
        {
            type = f.GetProperty("type").GetString(), label = new Dictionary<string, string> { ["zh-TW"] = "單據數量" }, config,
            blockId = f.GetProperty("blockId").GetInt64()
        });
        res.IsSuccessStatusCode.Should().BeFalse(await Body(res));
        (await Body(res)).Should().Contain("LedgerFieldInUse");
        (await FieldAsync(RHold, "單據數量")).GetProperty("config").GetProperty("isFilterable").GetBoolean().Should().BeTrue();
    }

    /// <summary>設計器存檔：HTTP 帶了次數量欄位沒有索引（不可篩選也不可排序）的 allocation 要擋，與數量欄位同規則。</summary>
    [Fact]
    public async Task I535_LedgerSave_AltFieldNotIndexed_Rejected()
    {
        await ConfirmedDocAsync(ResyncPackage(each: false));
        var current = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{RHold}/ledger")).Content.ReadAsStringAsync())!.AsObject();
        var notIndexed = (await FieldAsync(RHold, "換算率")).GetProperty("id").GetInt64();
        var wrongType = (await _admin.GetFromJsonAsync<JsonElement>($"{Base}/modules/{RHold}")).GetProperty("blocks").EnumerateArray()
            .SelectMany(b => b.GetProperty("fields").EnumerateArray()).First(f => f.GetProperty("type").GetString() == "reference").GetProperty("id").GetInt64();
        var allocation = current["allocation"]!.DeepClone().AsObject();
        allocation["altFieldId"] = notIndexed;
        var body = new JsonObject
        {
            ["reversalFieldId"] = current["reversalFieldId"]!.DeepClone(), ["negate"] = current["negate"]!.DeepClone(),
            ["swap"] = current["swap"]!.DeepClone(), ["confirmFreeze"] = false, ["allocation"] = allocation
        };
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{RHold}/ledger", body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
        (await Body(res)).Should().Contain("allocation.alt").And.Contain(AltIndexMessage);

        // 型別不符是另一回事，訊息照舊（#545）
        allocation["altFieldId"] = wrongType;
        body["allocation"] = allocation.DeepClone();
        res = await _admin.PutAsJsonAsync($"{Base}/modules/{RHold}/ledger", body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
        (await Body(res)).Should().Contain("次數量欄位必須是本模組的整數或小數欄位").And.NotContain(AltIndexMessage);
    }

    /// <summary>擋下時要說怎麼改（#545）。</summary>
    private const string AltIndexMessage = "次數量欄位必須開啟「可篩選」或「可排序」";

    /// <summary>
    /// 審查必修：設計器不送 allocation（結構沿用現值），既有未索引的次數量定義（舊套件、直接改庫）重新存檔時仍要擋；原設定不變。
    /// 以設計器 buildLedgerBody() 真正送出的四個欄位存檔。
    /// </summary>
    [Fact]
    public async Task I535_DesignerResave_ExistingUnindexedAlt_Rejected_Unchanged()
    {
        await ConfirmedDocAsync(ResyncPackage(each: false));
        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var altKey = (await FieldsByLabel(_admin, RHold))["單據數量"];
            var field = await db.Set<Field>().SingleAsync(x => x.Key == altKey);
            field.Config = field.Config with { IsFilterable = false, IsSortable = false };
            await db.SaveChangesAsync();
        }
        var url = $"{Base}/modules/{RHold}/ledger";
        var before = JsonNode.Parse(await (await _admin.GetAsync(url)).Content.ReadAsStringAsync())!.AsObject();
        var body = new JsonObject
        {
            ["reversalFieldId"] = before["reversalFieldId"]!.DeepClone(), ["negate"] = before["negate"]!.DeepClone(),
            ["swap"] = before["swap"]!.DeepClone(), ["confirmFreeze"] = false
        };

        var res = await _admin.PutAsJsonAsync(url, body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
        (await Body(res)).Should().Contain("allocation.alt").And.Contain(AltIndexMessage);
        var after = JsonNode.Parse(await (await _admin.GetAsync(url)).Content.ReadAsStringAsync())!.AsObject();
        after.ToJsonString().Should().Be(before.ToJsonString(), "被擋下的存檔不能改到原設定");
    }

    private async Task<HttpResponseMessage> PutDocRawAsync(long doc, Dictionary<string, object?> header)
    {
        var keys = await FieldsByLabel(_admin, RDoc);
        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{doc}"));
        return await _admin.PutAsJsonAsync($"{Base}/records/{doc}", new
        {
            values = header.ToDictionary(kv => keys[kv.Key], kv => kv.Value), rowVersion = current.GetProperty("rowVersion").GetString()
        });
    }
}
