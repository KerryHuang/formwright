using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// remainingOnly 的揭露界線與匯出往返（ac2r 第二輪審查）：清單只在「佔量的每一個來源」讀者都看得到時才過濾，
/// 否則「哪幾列不見了」會透露隱藏的值或別人的單據；轉換刪掉後匯出的套件要匯得回去。
/// </summary>
public partial class LinePickFilterTests
{
    /// <summary>來源列多一個累計欄位 got（轉換的 fulfills），佔量來自帳單（經轉換）與退回單（其他履約來源）；帳單有作廢狀態。</summary>
    private static string FulfilledPackage(bool kind = false)
    {
        var p = JsonNode.Parse(Package(Remaining))!.AsObject();
        JsonArray Fields(string module) => p["modules"]!.AsArray().Single(m => (string?)m!["code"] == module)!["blocks"]![0]!["fields"]!.AsArray();
        Fields("oline").Add(JsonNode.Parse(Field("got", "decimal", """{ "scale": 2, "readOnly": true, "defaultValue": 0, "traceTotal": { "manual": "none" } }""")));
        Fields("bill").Add(JsonNode.Parse("""
            { "code": "status", "type": "enum", "label": { "zh-TW": "status" }, "config": { "defaultValue": "opt_open", "required": true },
              "options": [ { "code": "open", "label": { "zh-TW": "open" }, "color": null }, { "code": "void", "label": { "zh-TW": "void" }, "color": null } ] }
            """));
        p["modules"]!.AsArray().Add(JsonNode.Parse(Module("ret", "no", Field("no", "text"))));
        p["modules"]!.AsArray().Add(JsonNode.Parse(Module("rline", "memo",
            Field("ret", "reference", """{ "refTarget": { "kind": "module", "key": "ret" }, "relation": "detail" }"""), Field("memo", "text"),
            Field("qty", "decimal", """{ "scale": 2 }"""),
            Field("src", "reference", """{ "refTarget": { "kind": "module", "key": "oline" }, "relation": "lineTrace", "linePick": { "pickerFields": ["memo"] } }"""))));
        p["workflows"] = JsonNode.Parse("""
            [ { "module": "bill", "statusField": "status", "initial": "open", "states": [ { "option": "open" }, { "option": "void", "readOnly": true, "cancelled": true } ],
                "transitions": [ { "from": "open", "to": "void", "groups": [] } ] } ]
            """);
        p["traceTotals"] = JsonNode.Parse("""
            [ { "target": "oline.got", "module": "bline", "trace": "bline.src", "sum": "bline.qty" },
              { "target": "oline.got", "module": "rline", "trace": "rline.src", "sum": "rline.qty" } ]
            """);
        p["conversions"]![0]!["lines"]!["fulfills"] = "oline.got";
        if (kind) Fields("oline").Add(JsonNode.Parse("""
            { "code": "kind", "type": "enum", "label": { "zh-TW": "kind" }, "config": {},
              "options": [ { "code": "goods", "label": { "zh-TW": "goods" }, "color": null } ] }
            """));
        return p.ToJsonString();
    }

    private void ScopeOwn(string module) => Db(db =>
    {
        var id = db.Set<Module>().Single(m => m.Key == $"pkf-{module}").Id;
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
            db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = id, GroupId = group.Id, Scope = DataScope.Own });
    });

    private void Db(Action<DynamicDbContext> change)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        change(db);
        db.SaveForTests();
    }

    /// <summary>a 開帳單用完、b 由退回單（其他履約來源）用完、c 還有剩。回傳三列。</summary>
    private async Task<long[]> UsedUpAsync(bool where = false)
    {
        await OpenAsync(FulfilledPackage(where));
        if (where)
        {
            // 適用條件只有跨積木包的整合能帶；這裡只要來源列上有條件
            var kind = long.Parse((await Key("oline", "kind"))["f_".Length..]);
            Db(db =>
            {
                var rline = db.Set<Module>().Single(m => m.Key == "pkf-rline").Id;
                db.Set<TraceTotalSource>().Single(s => s.SourceModuleId == rline).Where =
                    new TraceTotalWhere(null, kind, [db.Set<FieldOption>().Single(o => o.FieldId == kind).Id]);
            });
        }
        var lines = await OrderAsync("O1", ("a", 3, null), ("b", 2, null), ("c", 5, null));
        (await BillAsync("B1", (lines[0], 3))).StatusCode.Should().Be(HttpStatusCode.Created);
        var ret = await PostAsync("ret", await Values("ret", ("no", "R1")), "rline", await Values("rline", ("src", lines[1]), ("qty", 2m)));
        ret.StatusCode.Should().Be(HttpStatusCode.Created, await ret.Content.ReadAsStringAsync());
        return lines;
    }

    /// <summary>對照組：每個佔量來源都看得到時照常過濾（含其他履約來源用掉的）。</summary>
    [Fact]
    public async Task P531_reader_who_sees_every_source_gets_the_filtered_list()
    {
        var lines = await UsedUpAsync();
        _app.GrantBusinessGroups("pkf-ret");
        Ids(await OptionsAsync("bline", "src", _app.AsUser("sales01"))).Should().BeEquivalentTo([lines[2]]);
    }

    /// <summary>來源的適用條件只決定目標列鎖不鎖人工基準量、不影響合計：有條件、甚至看不到條件欄位，都照常過濾。</summary>
    [Fact]
    public async Task P531_source_condition_does_not_stop_the_filter()
    {
        var lines = await UsedUpAsync(where: true);
        _app.GrantBusinessGroups("pkf-ret");
        await HideAsync("oline", "kind");
        Ids(await OptionsAsync("bline", "src", _app.AsUser("sales01"))).Should().BeEquivalentTo([lines[2]]);
    }

    /// <summary>佔量任一來源看不到（欄位、資料範圍、模組）就不過濾；存檔照完整資料擋。</summary>
    [Theory]
    [InlineData("field:oline.got")]
    [InlineData("field:bline.qty")]
    [InlineData("field:bill.status")]
    [InlineData("scope:bill")]
    [InlineData("scope:ret")]
    [InlineData("field:rline.qty")]
    [InlineData("field:rline.src")]
    [InlineData("noread:ret")]
    public async Task P531_reader_who_cannot_see_a_source_gets_the_unfiltered_list(string limit)
    {
        var lines = await UsedUpAsync();
        if (limit != "noread:ret") _app.GrantBusinessGroups("pkf-ret");
        var target = limit[(limit.IndexOf(':') + 1)..];
        if (limit.StartsWith("field:", StringComparison.Ordinal)) await HideAsync(target.Split('.')[0], target.Split('.')[1]);
        else if (limit.StartsWith("scope:", StringComparison.Ordinal)) ScopeOwn(target);

        var sales = _app.AsUser("sales01");
        Ids(await OptionsAsync("bline", "src", sales)).Should().BeEquivalentTo(lines, "看不到佔量的來源，就不能從少了哪幾列推出來");
        Ids(await OptionsAsync("bline", "src")).Should().BeEquivalentTo([lines[2]], "看得到全部的人照常過濾");
        if (target == "bline.qty") return;   // 看不到數量就寫不進數量，存檔沒有超轉可擋
        var over = await sales.PostAsJsonAsync($"{Base}/modules/pkf-bill/records", new
        {
            values = await Values("bill", ("no", "B2")),
            details = new Dictionary<string, object[]> { ["pkf-bline"] = [new { values = await Values("bline", ("src", lines[0]), ("qty", 1m)) }] }
        });
        over.StatusCode.Should().BeOneOf(HttpStatusCode.Conflict, HttpStatusCode.BadRequest);
    }

    // ── 匯出往返 ──

    private async Task<JsonObject> ExportAsync() =>
        JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!.AsObject();

    private static JsonObject PickOf(JsonObject package) => package["modules"]!.AsArray().Single(m => (string?)m!["code"] == "bline")!
        ["blocks"]![0]!["fields"]!.AsArray().Single(f => (string?)f!["code"] == "src")!["config"]!["linePick"]!.AsObject();

    /// <summary>設計器刪掉轉換後，remainingOnly 判斷不了可轉量：匯出要拿掉它，否則這份套件自己匯不回去。</summary>
    [Fact]
    public async Task P531_export_after_deleting_the_conversion_can_be_imported_again()
    {
        await OpenAsync(Package(Remaining));
        ((bool)PickOf(await ExportAsync())["remainingOnly"]!).Should().BeTrue("轉換還在就照舊帶出");

        var deleted = await _admin.DeleteAsync($"{Base}/conversions/pkf-oline-to-bline");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        var response = await _admin.GetAsync($"{Apps}/{AppId}/export");
        var exported = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
        PickOf(exported).ContainsKey("remainingOnly").Should().BeFalse();
        PickOf(exported).ContainsKey("pickerFields").Should().BeTrue("其餘設定留著");

        exported["manifest"]!["id"] = "test-pkf-copy";
        foreach (var m in exported["modules"]!.AsArray()) if (m!["key"] is { } key) m["key"] = $"copy-{(string?)key}";
        var imported = await _admin.PostAsync($"{Apps}/packages/import",
            new StringContent(exported.ToJsonString(), System.Text.Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
    }
}
