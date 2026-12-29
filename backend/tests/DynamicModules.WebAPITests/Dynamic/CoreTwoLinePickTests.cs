using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// s3c3 K-07 的會計形狀（發票挑出貨明細；內建會計套件在 s3c4 才用，先以測試套件證明，T-K10）：
/// 帳單明細手選出貨明細，一次多選、挑選條件比對帳單客戶（match，本單表頭 ⇄ 候選表頭）、選入時帶出貨數量（defaults）；
/// 寫入時不符的來源 400；匯出往返保留三個鍵。另一用途是庫存銷貨退回（BuiltinTraceTotalTests.MultiPick）。
/// </summary>
public class CoreTwoLinePickTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string AppId = "test-c2p";

    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public CoreTwoLinePickTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Field(string code, string type, string config = "{}") =>
        $$"""{ "code": "{{code}}", "type": "{{type}}", "label": { "zh-TW": "{{code}}" }, "config": {{config}} }""";

    private static string Module(string code, string titleField, params string[] fields) => $$"""
        { "code": "{{code}}", "key": "c2p-{{code}}", "name": { "zh-TW": "{{code}}" }, "kind": "standalone", "titleField": "{{titleField}}",
          "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ {{string.Join(", ", fields)}} ] } ] }
        """;

    private static string Package() => $$"""
        {
          "format": "formwright-app", "formatVersion": 32,
          "manifest": { "id": "{{AppId}}", "version": "1.0.0", "name": { "zh-TW": "核心二挑選（測試）" } },
          "groups": [],
          "modules": [
            {{Module("ship", "no", Field("no", "text"), Field("cust", "text"))}},
            {{Module("sline", "memo", Field("ship", "reference", """{ "refTarget": { "kind": "module", "key": "ship" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("qty", "decimal", """{ "scale": 2 }"""))}},
            {{Module("bill", "no", Field("no", "text"), Field("cust", "text"))}},
            {{Module("bline", "memo", Field("bill", "reference", """{ "refTarget": { "kind": "module", "key": "bill" }, "relation": "detail" }"""),
                Field("memo", "text"), Field("qty", "decimal", """{ "scale": 2 }"""),
                Field("src", "reference", """
                  { "refTarget": { "kind": "module", "key": "sline" }, "relation": "lineTrace",
                    "linePick": { "pickerFields": ["memo", "qty"], "multiple": true,
                      "match": [ { "field": "ship.cust", "eq": "bill.cust" } ],
                      "defaults": [ { "from": "sline.qty", "to": "bline.qty" } ] } }
                  """))}}
          ]
        }
        """;

    private async Task<long> CreateAsync(string module, Dictionary<string, object> values, string? detail = null, params Dictionary<string, object>[] rows)
    {
        var res = await _admin.PostAsJsonAsync($"{Base}/modules/c2p-{module}/records", new
        {
            values,
            details = detail is null ? null : new Dictionary<string, object[]> { [$"c2p-{detail}"] = rows.Select(r => (object)new { values = r }).ToArray() }
        });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private readonly Dictionary<string, Dictionary<string, string>> _keys = [];

    private async Task<string> Key(string module, string code)
    {
        if (!_keys.TryGetValue(module, out var map))
        {
            var schema = await JsonOf(await _admin.GetAsync($"{Base}/modules/c2p-{module}"));
            _keys[module] = map = schema.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
                .ToDictionary(f => f.GetProperty("label").GetProperty("zh-TW").GetString()!, f => f.GetProperty("key").GetString()!);
        }
        return map[code];
    }

    private async Task<List<long>> ShipLinesAsync(long ship) => Db(ship, await Key("sline", "ship"));

    private List<long> Db(long header, string parentKey)
    {
        using var scope = _app.Services.CreateScope();
        var db = (DynamicModules.Domain.Data.DynamicDbContext)scope.ServiceProvider.GetService(typeof(DynamicModules.Domain.Data.DynamicDbContext))!;
        return db.Set<DynamicModules.Domain.Entities.Dynamic.Record>().Where(r => !r.DeleteFlag).Select(r => new { r.Id, r.ValuesJson }).ToList()
            .Where(r => JsonDocument.Parse(r.ValuesJson).RootElement.TryGetProperty(parentKey, out var v) && v.ToString() == header.ToString())
            .OrderBy(r => r.Id).Select(r => r.Id).ToList();
    }

    [Fact]
    public async Task T_K10_Package_multi_pick_matches_header_and_defaults_qty()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(), System.Text.Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());

        Dictionary<string, object> Line(string memo, decimal qty) => new() { ["__memo"] = memo, ["__qty"] = qty };
        async Task<Dictionary<string, object>> Real(Dictionary<string, object> l) => new()
        {
            [await Key("sline", "memo")] = l["__memo"], [await Key("sline", "qty")] = l["__qty"]
        };
        var a1 = await CreateAsync("ship", new() { [await Key("ship", "no")] = "S1", [await Key("ship", "cust")] = "甲" }, "sline",
            await Real(Line("a", 3)), await Real(Line("b", 4)));
        var a2 = await CreateAsync("ship", new() { [await Key("ship", "no")] = "S2", [await Key("ship", "cust")] = "甲" }, "sline", await Real(Line("c", 5)));
        var b1 = await CreateAsync("ship", new() { [await Key("ship", "no")] = "S3", [await Key("ship", "cust")] = "乙" }, "sline", await Real(Line("d", 6)));
        var mine = (await ShipLinesAsync(a1)).Concat(await ShipLinesAsync(a2)).ToList();
        var foreign = (await ShipLinesAsync(b1)).Single();

        var src = await Key("bline", "src");
        var url = $"{Base}/fields/{src["f_".Length..]}/line-options?match.{await Key("bill", "cust")}={Uri.EscapeDataString("甲")}";
        var options = await JsonOf(await _admin.GetAsync(url));
        var items = options.GetProperty("items").EnumerateArray().ToList();
        items.Select(i => long.Parse(i.GetProperty("id").GetString()!)).Should().BeEquivalentTo(mine, "兩張出貨單共 3 列，乙客戶的不出現");
        var qtyKey = await Key("bline", "qty");
        items.Select(i => i.GetProperty("defaults").GetProperty(qtyKey).GetDecimal()).Should().BeEquivalentTo([3m, 4m, 5m]);

        // 一次帶入 3 列
        var billQty = await Key("bline", "qty");
        var rows = mine.Select(id => new Dictionary<string, object> { [src] = id, [billQty] = 1 }).ToArray();
        await CreateAsync("bill", new() { [await Key("bill", "no")] = "B1", [await Key("bill", "cust")] = "甲" }, "bline", rows);

        // 手動送入乙客戶的出貨明細 → 400
        var bad = await _admin.PostAsJsonAsync($"{Base}/modules/c2p-bill/records", new
        {
            values = new Dictionary<string, object> { [await Key("bill", "no")] = "B2", [await Key("bill", "cust")] = "甲" },
            details = new Dictionary<string, object[]> { ["c2p-bline"] = [new { values = new Dictionary<string, object> { [src] = foreign, [billQty] = 1 } }] }
        });
        bad.StatusCode.Should().Be(HttpStatusCode.BadRequest, await bad.Content.ReadAsStringAsync());

        // 匯出往返保留 multiple、match、defaults
        var exported = JsonNode.Parse(await (await _admin.GetAsync($"{Apps}/{AppId}/export")).Content.ReadAsStringAsync())!;
        var pick = exported["modules"]!.AsArray().Single(m => (string?)m!["code"] == "bline")!["blocks"]![0]!["fields"]!.AsArray()
            .Single(f => (string?)f!["code"] == "src")!["config"]!["linePick"]!;
        pick["multiple"]!.GetValue<bool>().Should().BeTrue();
        ((string?)pick["match"]![0]!["field"], (string?)pick["match"]![0]!["eq"]).Should().Be(("ship.cust", "bill.cust"));
        ((string?)pick["defaults"]![0]!["from"], (string?)pick["defaults"]![0]!["to"]).Should().Be(("sline.qty", "bline.qty"));
    }

    /// <summary>
    /// §12 權限（修正輪必修 1）：match 比對的來源欄位呼叫者看不到時，不能拿自己傳的值逐值探測（候選 ID 與標題會洩漏隱藏值），
    /// 挑選清單沒有候選並說明原因、寫入時同一條判斷回 403（vg1 V3；fail closed）。
    /// </summary>
    [Fact]
    public async Task Match_on_hidden_source_field_lists_nothing_and_write_403()
    {
        var imported = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(Package(), System.Text.Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.Created, await imported.Content.ReadAsStringAsync());
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        foreach (var m in new[] { "ship", "sline", "bill", "bline" }) _app.GrantBusinessGroups($"c2p-{m}");

        var ship = await CreateAsync("ship", new() { [await Key("ship", "no")] = "S1", [await Key("ship", "cust")] = "甲" }, "sline",
            new Dictionary<string, object> { [await Key("sline", "memo")] = "a", [await Key("sline", "qty")] = 3 });
        var line = (await ShipLinesAsync(ship)).Single();
        var src = await Key("bline", "src");
        var url = $"{Base}/fields/{src["f_".Length..]}/line-options?match.{await Key("bill", "cust")}={Uri.EscapeDataString("甲")}";
        var sales = _app.AsUser("sales01");
        (await JsonOf(await sales.GetAsync(url))).GetProperty("total").GetInt32().Should().Be(1, "看得到客戶欄位時照常列出");

        var custId = long.Parse((await Key("ship", "cust"))["f_".Length..]);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicModules.Domain.Data.DynamicDbContext>();
            foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
                db.Set<FieldPermission>().Add(new FieldPermission { GroupId = group.Id, FieldId = custId, Access = FieldAccess.Hidden });
            db.SaveForTests();
        }

        var page = await JsonOf(await sales.GetAsync(url));
        page.GetProperty("total").GetInt32().Should().Be(0, "客戶欄位看不到，不能用 match 探測它的值");
        page.GetProperty("items").GetArrayLength().Should().Be(0);
        page.GetProperty("reason").GetString().Should().Be("沒有挑選條件欄位的檢視權限，無法選取來源明細");
        var bad = await sales.PostAsJsonAsync($"{Base}/modules/c2p-bill/records", new
        {
            values = new Dictionary<string, object> { [await Key("bill", "no")] = "B1", [await Key("bill", "cust")] = "甲" },
            details = new Dictionary<string, object[]>
            {
                ["c2p-bline"] = [new { values = new Dictionary<string, object> { [src] = line, [await Key("bline", "qty")] = 1 } }]
            }
        });
        bad.StatusCode.Should().Be(HttpStatusCode.Forbidden, await bad.Content.ReadAsStringAsync());
        (await JsonOf(await _admin.GetAsync(url))).GetProperty("total").GetInt32().Should().Be(1, "admin 看得到，照常列出");
    }
}
