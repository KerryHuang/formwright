using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Data;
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
    /// <summary>在變更重新調和的套件上加一個「取消」狀態與一般釋放事件（無 each，以表頭為鍵）。</summary>
    private static string ReleasePackage()
    {
        var pkg = JsonNode.Parse(ResyncPackage(each: false))!.AsObject();
        var wf = pkg["workflows"]![0]!.AsObject();
        wf["states"]!.AsArray().Add(JsonNode.Parse("""{ "option": "cancelled" }"""));
        wf["transitions"]!.AsArray().Add(JsonNode.Parse("""{ "from": "confirmed", "to": "cancelled", "groups": [] }"""));
        var statusField = pkg["modules"]!.AsArray().Single(m => m!["code"]!.GetValue<string>() == "r-doc")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => f!["code"]!.GetValue<string>() == "status")!;
        statusField["options"]!.AsArray().Add(JsonNode.Parse("""{ "code": "cancelled", "label": { "zh-TW": "已取消" }, "color": null }"""));
        pkg["events"]!.AsArray().Add(JsonNode.Parse("""
            { "code": "tal-r-release", "name": { "zh-TW": "取消釋放" }, "active": true, "source": "r-doc",
              "trigger": { "on": "transition", "from": ["confirmed"], "to": "cancelled" }, "when": null,
              "effects": [ { "code": "release", "kind": "release", "target": "r-hold", "key": "r-hold.doc",
                "set": [ { "to": "r-hold.tag", "const": "釋放" } ] } ] }
            """));
        return pkg.ToJsonString();
    }

    /// <summary>匯入並開啟套件，建立 10 箱、換算率 24 的需求單並確認（佔 240、次數量 10）；回傳需求單與物件 id。</summary>
    private async Task<(long Doc, long Thing)> ConfirmedDocAsync(string package)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await Body(imported));
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/test-resync/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await Body(opened));
        var thing = await CreateAsync(Thing, ("名稱", "物件甲"));
        await CreateAsync(Stock, ("物件", thing), ("數量", 1000), ("說明", "期初"));
        var box = await CreateAsync(RUnit, ("名稱", "箱"));
        var d = await FieldsByLabel(_admin, RDoc);
        var created = await _admin.PostAsJsonAsync($"{Base}/modules/{RDoc}/records", new
        {
            values = new Dictionary<string, object> { [d["單號"]] = "RD-1", [d["物件"]] = thing, [d["數量"]] = 10, [d["單位"]] = box, [d["換算率"]] = 24 },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created, await Body(created));
        var doc = (await JsonOf(created)).GetProperty("id").GetInt64();
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") });
        return (doc, thing);
    }

    /// <summary>繞過守衛，移除佔用帳次數量（單據數量）的索引列（模擬舊資料或直接改庫）。</summary>
    private async Task DropAltIndexAsync()
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var altKey = (await FieldsByLabel(_admin, RHold))["單據數量"];
        var field = await db.Set<Field>().SingleAsync(x => x.Key == altKey);
        var removed = await db.Set<RecordIndex>().Where(i => i.FieldId == field.Id).ToListAsync();
        removed.Should().NotBeEmpty();
        db.Set<RecordIndex>().RemoveRange(removed);
        await db.SaveChangesAsync();
    }

    private async Task<List<JsonElement>> HoldValuesAsync() =>
        (await JsonOf(await _admin.GetAsync($"{Base}/modules/{RHold}/records/paged?currentPage=1&pagesSize=200"))).GetProperty("items").EnumerateArray()
            .Select(x => x.GetProperty("values")).ToList();

    [Fact]
    public async Task I535_Release_AltIndexMissing_FailsClosed_NoPartialRelease()
    {
        var (doc, _) = await ConfirmedDocAsync(ReleasePackage());
        await DropAltIndexAsync();

        var put = await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已取消") });
        put.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(put));
        (await Body(put)).Should().Contain("AllocationIndexIncomplete");
        var h = await FieldsByLabel(_admin, RHold);
        (await HoldValuesAsync()).Where(v => v.TryGetProperty(h["數量"], out var q) && q.GetDecimal() < 0)
            .Should().BeEmpty("次數量索引缺漏時不能只釋放主數量、次數量寫 0 而殘留");
    }

    [Fact]
    public async Task I535_Resync_AltIndexMissing_FailsClosed_NoPartialRelease()
    {
        var (doc, _) = await ConfirmedDocAsync(ResyncPackage(each: false));
        await PutDocAsync(doc, new() { ["狀態"] = await StatusOptionAsync("變更中") }, "改數量");
        await DropAltIndexAsync();
        await PutDocAsync(doc, new() { ["數量"] = 5, ["換算率"] = 24 });

        var put = await PutDocRawAsync(doc, new() { ["狀態"] = await StatusOptionAsync("已確認") });
        put.StatusCode.Should().Be(HttpStatusCode.Conflict, await Body(put));
        (await Body(put)).Should().Contain("AllocationIndexIncomplete");
        var h = await FieldsByLabel(_admin, RHold);
        (await HoldValuesAsync()).Where(v => v.TryGetProperty(h["數量"], out var q) && q.GetDecimal() < 0)
            .Should().BeEmpty("次數量索引缺漏時重新調和不能只釋放主數量");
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

    /// <summary>設計器存檔：次數量欄位沒有索引（不可篩選也不可排序）要擋，與數量欄位同規則。</summary>
    [Fact]
    public async Task I535_LedgerSave_AltFieldNotIndexed_Rejected()
    {
        await ConfirmedDocAsync(ResyncPackage(each: false));
        var current = JsonNode.Parse(await (await _admin.GetAsync($"{Base}/modules/{RHold}/ledger")).Content.ReadAsStringAsync())!.AsObject();
        var notIndexed = (await FieldAsync(RHold, "換算率")).GetProperty("id").GetInt64();
        var allocation = current["allocation"]!.DeepClone().AsObject();
        allocation["altFieldId"] = notIndexed;
        var body = new JsonObject
        {
            ["reversalFieldId"] = current["reversalFieldId"]!.DeepClone(), ["negate"] = current["negate"]!.DeepClone(),
            ["swap"] = current["swap"]!.DeepClone(), ["confirmFreeze"] = false, ["allocation"] = allocation
        };
        var res = await _admin.PutAsJsonAsync($"{Base}/modules/{RHold}/ledger", body);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await Body(res));
        (await Body(res)).Should().Contain("allocation.alt");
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
