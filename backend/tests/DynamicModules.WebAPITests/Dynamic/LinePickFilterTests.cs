using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 挑選清單的兩種過濾（ac2r R-01、#531），用和會計無關的測試套件（訂單與帳單）：
/// 數字條件（linePick.where 的 op／value／compareTo，清單與存檔同一份判斷；T-AR13、T-AR29）；
/// linePick.remainingOnly（已無可轉量的列不列出，和轉換可轉量同一份計算；只影響清單，存檔檢查照舊）。
/// </summary>
[Trait("Category", "Postgres")]
public partial class LinePickFilterTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-pkf";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;
    private readonly Dictionary<string, Dictionary<string, string>> _keys = [];

    public LinePickFilterTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "pkf-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    /// <param name="pick">bline.src 的 linePick 內容；<paramref name="tolerance"/> 是轉換的允許超轉比例。</param>
    private static string Package(string pick = """ "pickerFields": ["memo"] """, int tolerance = 0, string orderPick = """ "pickerFields": ["no"] """) => $$"""
        {
          "format": "formwright-app", "formatVersion": 42,
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "挑選過濾（測試）" } },
          "groups": [],
          "modules": [
            {{Module("order", "no", Field("no", "text"), Field("balance", "decimal", """{ "scale": 2 }"""))}},
            {{Module("oline", "memo", Field("order", "reference", """{ "refTarget": { "kind": "module", "key": "order" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("qty", "decimal", """{ "scale": 2 }"""), Field("done", "decimal", """{ "scale": 2 }"""))}},
            {{Module("bill", "no", Field("no", "text"), Field("fromOrder", "reference", """{ "refTarget": { "kind": "module", "key": "order" }, "readOnly": true }"""),
                Field("pickOrder", "reference", $$"""{ "refTarget": { "kind": "module", "key": "order" }, "relation": "headerTrace", "linePick": { {{orderPick}} } }"""))}},
            {{Module("bline", "memo", Field("bill", "reference", """{ "refTarget": { "kind": "module", "key": "bill" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("qty", "decimal", """{ "scale": 2 }"""),
                Field("src", "reference", $$"""{ "refTarget": { "kind": "module", "key": "oline" }, "relation": "lineTrace", "linePick": { {{pick}} } }"""))}}
          ],
          "conversions": [
            { "code": "pkf-oline-to-bline", "name": { "zh-TW": "訂單轉帳單" }, "active": true, "source": "order", "target": "bill",
              "header": { "sourceField": "bill.fromOrder", "copy": [] },
              "lines": { "sourceModule": "oline", "targetModule": "bline", "sourceLineField": "bline.src",
                "quantity": { "from": "oline.qty", "to": "bline.qty" }, "copy": [], "tolerancePercent": {{tolerance}} } }
          ]
        }
        """;

    private async Task OpenAsync(string package)
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(package, System.Text.Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        foreach (var m in new[] { "order", "oline", "bill", "bline" }) _app.GrantBusinessGroups($"pkf-{m}");
    }

    private async Task<string> Key(string module, string code)
    {
        if (!_keys.TryGetValue(module, out var map))
        {
            var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/pkf-{module}"));
            _keys[module] = map = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
        }
        return map[code];
    }

    private async Task<Dictionary<string, object?>> Values(string module, params (string Code, object? Value)[] values)
    {
        var result = new Dictionary<string, object?>();
        foreach (var (code, value) in values) result[await Key(module, code)] = value;
        return result;
    }

    private Task<HttpResponseMessage> PostAsync(string module, Dictionary<string, object?> values, string? detail = null,
        params Dictionary<string, object?>[] rows) => _admin.PostAsJsonAsync($"{Base}/modules/pkf-{module}/records", new
        {
            values,
            details = detail is null ? null : new Dictionary<string, object[]> { [$"pkf-{detail}"] = rows.Select(r => (object)new { values = r }).ToArray() }
        });

    private async Task<(long Id, long[] Lines)> CreateAsync(string module, Dictionary<string, object?> values, string? detail = null,
        params Dictionary<string, object?>[] rows)
    {
        var res = await PostAsync(module, values, detail, rows);
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var body = await JsonOf(res);
        var lines = detail is null ? []
            : body.GetProperty("details").GetProperty($"pkf-{detail}").EnumerateArray().Select(x => x.GetProperty("id").GetInt64()).OrderBy(x => x).ToArray();
        return (body.GetProperty("id").GetInt64(), lines);
    }

    /// <summary>訂單：每列 (memo, qty, done)。</summary>
    private async Task<long[]> OrderAsync(string no, params (string Memo, decimal Qty, decimal? Done)[] lines)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (var l in lines) rows.Add(await Values("oline", ("memo", l.Memo), ("qty", l.Qty), ("done", l.Done)));
        return (await CreateAsync("order", await Values("order", ("no", no)), "oline", [.. rows])).Lines;
    }

    private async Task<HttpResponseMessage> BillAsync(string no, params (long Src, decimal Qty)[] lines)
    {
        var rows = new List<Dictionary<string, object?>>();
        foreach (var l in lines) rows.Add(await Values("bline", ("src", l.Src), ("qty", l.Qty)));
        return await PostAsync("bill", await Values("bill", ("no", no)), "bline", [.. rows]);
    }

    private async Task<JsonElement> OptionsAsync(string module, string field, HttpClient? client = null)
    {
        var res = await (client ?? _admin).GetAsync($"{Base}/fields/{(await Key(module, field))["f_".Length..]}/line-options?size=50");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static List<long> Ids(JsonElement page) =>
        page.GetProperty("items").EnumerateArray().Select(i => long.Parse(i.GetProperty("id").GetString()!)).Order().ToList();

    private async Task HideAsync(string module, string code)
    {
        var fieldId = long.Parse((await Key(module, code))["f_".Length..]);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
            db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = fieldId, Access = FieldAccess.Hidden });
        db.SaveForTests();
    }

    /// <summary>直接改來源列的完成量（明細列沒有單筆更新的端點；這裡只要值變了）。</summary>
    private async Task SetDoneAsync(long lineId, decimal done)
    {
        var key = await Key("oline", "done");
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var row = db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Single(r => r.Id == lineId);
        var values = System.Text.Json.Nodes.JsonNode.Parse(row.ValuesJson)!.AsObject();
        values[key] = done;
        row.ValuesJson = values.ToJsonString();
        db.SaveForTests();
    }

    // ── R-01：數字條件 ──

    private const string NotDone = """ "pickerFields": ["memo"], "where": { "field": "oline.done", "op": "lt", "compareTo": { "field": "oline.qty" } } """;

    [Fact]
    public async Task R01_compareTo_filters_list_and_write_and_missing_value_does_not_match()
    {
        await OpenAsync(Package(NotDone));
        var lines = await OrderAsync("O1", ("a", 3, 0), ("b", 3, 3), ("c", 3, null), ("d", 3, 2.5m));

        Ids(await OptionsAsync("bline", "src")).Should().BeEquivalentTo([lines[0], lines[3]], "做完的與沒有值的（判斷不到）不列");
        (await BillAsync("B1", (lines[0], 1))).StatusCode.Should().Be(HttpStatusCode.Created);
        foreach (var bad in new[] { lines[1], lines[2] })
        {
            var res = await BillAsync("B2", (bad, 1));
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        }
    }

    /// <summary>參照值沒變就不重驗（和現況一致）：挑好之後來源做完了，帳單照樣改得動。</summary>
    [Fact]
    public async Task R01_unchanged_pick_is_not_rechecked()
    {
        await OpenAsync(Package(NotDone));
        var lines = await OrderAsync("O1", ("a", 3, 0));
        var created = await JsonOf(await BillAsync("B1", (lines[0], 1)));
        var bill = created.GetProperty("id").GetInt64();
        await SetDoneAsync(lines[0], 3);
        Ids(await OptionsAsync("bline", "src")).Should().BeEmpty("已做完，清單不再列");

        var current = await JsonOf(await _admin.GetAsync($"{Base}/records/{bill}"));
        var edit = await _admin.PutAsJsonAsync($"{Base}/records/{bill}",
            new { values = await Values("bill", ("no", "B1x")), rowVersion = current.GetProperty("rowVersion").GetString() });
        edit.IsSuccessStatusCode.Should().BeTrue(await edit.Content.ReadAsStringAsync());
    }

    /// <summary>表頭追溯＋常數比較（收款挑未收不是 0 的發票就是這個形狀）。</summary>
    [Fact]
    public async Task R01_header_mode_value_comparison_lists_only_matching_records()
    {
        await OpenAsync(Package(orderPick: """ "pickerFields": ["no"], "where": { "field": "order.balance", "op": "ne", "value": 0 } """));
        var ids = new Dictionary<string, long>();
        foreach (var (no, balance) in new (string, decimal?)[] { ("zero", 0), ("positive", 5), ("negative", -5), ("empty", null) })
            ids[no] = (await CreateAsync("order", await Values("order", ("no", no), ("balance", balance)))).Id;

        Ids(await OptionsAsync("bill", "pickOrder")).Should().BeEquivalentTo([ids["positive"], ids["negative"]]);
        (await PostAsync("bill", await Values("bill", ("no", "B1"), ("pickOrder", ids["negative"])))).StatusCode.Should().Be(HttpStatusCode.Created);
        var bad = await PostAsync("bill", await Values("bill", ("no", "B2"), ("pickOrder", ids["zero"])));
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, await bad.Content.ReadAsStringAsync());
    }

    /// <summary>T-AR29：條件欄位（或比較對象）看不到時一列都不列、直接送 403（fail closed）。</summary>
    [Theory]
    [InlineData("done")]
    [InlineData("qty")]
    public async Task R01_T_AR29_hidden_condition_field_lists_nothing_and_write_is_403(string hidden)
    {
        await OpenAsync(Package(NotDone));
        var lines = await OrderAsync("O1", ("a", 3, 0));
        var sales = _app.AsUser("sales01");
        (await OptionsAsync("bline", "src", sales)).GetProperty("total").GetInt32().Should().Be(1);
        await HideAsync("oline", hidden);

        var page = await OptionsAsync("bline", "src", sales);
        page.GetProperty("total").GetInt32().Should().Be(0);
        page.GetProperty("reason").GetString().Should().Be("沒有挑選條件欄位的檢視權限，無法選取來源明細");
        var bad = await sales.PostAsJsonAsync($"{Base}/modules/pkf-bill/records", new
        {
            values = await Values("bill", ("no", "B1")),
            details = new Dictionary<string, object[]> { ["pkf-bline"] = [new { values = await Values("bline", ("src", lines[0]), ("qty", 1m)) }] }
        });
        bad.StatusCode.Should().Be(HttpStatusCode.Forbidden, await bad.Content.ReadAsStringAsync());
    }

    // ── #531：已無可轉量的列不列出 ──

    private const string Remaining = """ "pickerFields": ["memo"], "remainingOnly": true """;

    [Fact]
    public async Task P531_used_up_lines_are_not_listed_and_come_back_when_released()
    {
        await OpenAsync(Package(Remaining));
        var lines = await OrderAsync("O1", ("a", 3, null), ("b", 2, null), ("c", 0, null));
        Ids(await OptionsAsync("bline", "src")).Should().BeEquivalentTo([lines[0], lines[1]], "數量 0 的列沒有可轉量");

        var first = await JsonOf(await BillAsync("B1", (lines[0], 3), (lines[1], 1)));
        Ids(await OptionsAsync("bline", "src")).Should().BeEquivalentTo([lines[1]], "a 轉完、b 還剩 1");

        var deleted = await _admin.DeleteAsync(
            $"{Base}/records/{first.GetProperty("id").GetInt64()}?rowVersion={Uri.EscapeDataString(first.GetProperty("rowVersion").GetString()!)}");
        deleted.IsSuccessStatusCode.Should().BeTrue(await deleted.Content.ReadAsStringAsync());
        Ids(await OptionsAsync("bline", "src")).Should().BeEquivalentTo([lines[0], lines[1]]);
    }

    /// <summary>過濾只影響清單：直接送一列已轉完的來源，照舊由存檔的數量上限擋下。</summary>
    [Fact]
    public async Task P531_write_check_is_unchanged()
    {
        await OpenAsync(Package(Remaining));
        var lines = await OrderAsync("O1", ("a", 3, null));
        (await BillAsync("B1", (lines[0], 3))).StatusCode.Should().Be(HttpStatusCode.Created);
        var over = await BillAsync("B2", (lines[0], 1));
        over.StatusCode.Should().Be(HttpStatusCode.Conflict, await over.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task P531_tolerance_counts_as_convertible()
    {
        await OpenAsync(Package(Remaining, tolerance: 10));
        var lines = await OrderAsync("O1", ("a", 10, null));
        (await BillAsync("B1", (lines[0], 10))).StatusCode.Should().Be(HttpStatusCode.Created);
        Ids(await OptionsAsync("bline", "src")).Should().BeEquivalentTo([lines[0]], "允許超轉 10%，還能再轉 1");
        (await BillAsync("B2", (lines[0], 1))).StatusCode.Should().Be(HttpStatusCode.Created);
        Ids(await OptionsAsync("bline", "src")).Should().BeEmpty();
    }

    /// <summary>讀者看不到來源數量時不依它過濾（清單和沒宣告時一樣），免得從「哪幾列不見了」推出數量。</summary>
    [Fact]
    public async Task P531_hidden_quantity_does_not_filter()
    {
        await OpenAsync(Package(Remaining));
        var lines = await OrderAsync("O1", ("a", 3, null));
        (await BillAsync("B1", (lines[0], 3))).StatusCode.Should().Be(HttpStatusCode.Created);
        var sales = _app.AsUser("sales01");
        (await OptionsAsync("bline", "src", sales)).GetProperty("total").GetInt32().Should().Be(0);
        await HideAsync("oline", "qty");
        (await OptionsAsync("bline", "src", sales)).GetProperty("total").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task R01_P531_export_round_trips_the_new_keys()
    {
        await OpenAsync(Package(NotDone + """, "remainingOnly": true """));
        var exported = await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync();
        var pick = System.Text.Json.Nodes.JsonNode.Parse(exported)!["modules"]!.AsArray().Single(m => (string?)m!["code"] == "bline")!
            ["blocks"]![0]!["fields"]!.AsArray().Single(f => (string?)f!["code"] == "src")!["config"]!["linePick"]!;
        ((bool)pick["remainingOnly"]!).Should().BeTrue();
        ((string?)pick["where"]!["field"], (string?)pick["where"]!["op"], (string?)pick["where"]!["compareTo"]!["field"])
            .Should().Be(("oline.done", "lt", "oline.qty"));
    }
}
