using System.Net;
using System.Net.Http.Json;
using System.Text;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 查表相依的升級（#502）：逐欄套用的中間狀態（新舊版相依交錯）可能暫時有循環，不能因此擋下兩版都合法的升級；
/// 全部套完的最終設定真有循環才拒絕。
/// 1.0.0：甲 依 品項、乙 依 甲；1.1.0：甲 依 乙、乙 依 品項。兩版都是 DAG，但只升甲或先升甲時中間會是 甲↔乙。
/// </summary>
public sealed class LookupOrderUpgradeTests : IDisposable
{
    private const string Apps = Base + "/apps", AppId = "t502-swap";
    private readonly TestApp _app = new();
    private readonly HttpClient _admin;

    public LookupOrderUpgradeTests() => _admin = _app.AsUser();

    public void Dispose() => _app.Dispose();

    private static string Package(string version, string aEq, string bEq, string cLabel = "備註") => $$"""
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": { "id": "t502-swap", "version": "{{version}}", "name": { "zh-TW": "查表升級" },
            "requires": { "apps": [], "entities": [], "masters": [] } },
          "groups": [],
          "modules": [
            { "code": "src", "key": "t502s-src", "name": { "zh-TW": "對照" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "key", "type": "text", "label": { "zh-TW": "鍵" }, "config": {} },
                { "code": "val", "type": "text", "label": { "zh-TW": "值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "swap", "key": "t502s-swap", "name": { "zh-TW": "相依互換" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                { "code": "a", "type": "text", "label": { "zh-TW": "甲" },
                  "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{aEq}}" } ], "value": "src.val" } } },
                { "code": "b", "type": "text", "label": { "zh-TW": "乙" },
                  "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{bEq}}" } ], "value": "src.val" } } },
                { "code": "c", "type": "text", "label": { "zh-TW": "{{cLabel}}" }, "config": {} }
              ] } ], "permissions": [] }
          ]
        }
        """;

    private Task<HttpResponseMessage> Import(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task<HttpResponseMessage> UpgradeAsync(string[] items, string aEq = "b", string bEq = "item", string cLabel = "備註",
        Action<DynamicDbContext>? afterOpen = null)
    {
        (await Import(Package("1.0.0", "item", "a"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        if (afterOpen is not null)
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            afterOpen(db);
            db.SaveChanges();
        }
        var imported = await Import(Package("1.1.0", aEq, bEq, cLabel));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var token = (await JsonOf(preview)).GetProperty("token").GetString();
        return await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade", new { token, items });
    }

    private static string? Zh(Field f) => f.LabelI18n.Values.FirstOrDefault(v => v.Key == "zh-TW").Value;

    [Fact]
    public async Task Upgrade_DependencyDirectionSwaps_BothVersionsValid_Applies()
    {
        var res = await UpgradeAsync(["field:swap.a", "field:swap.b"]);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Upgrade_FinalSettingHasCycle_Rejected()
    {
        // 只升甲：甲 依 乙、乙（舊版）依 甲 → 最終設定真有循環
        var res = await UpgradeAsync(["field:swap.a"]);
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync()).Should().Contain("形成循環");
    }

    /// <summary>客戶已有 甲↔乙 的舊循環（資料庫直接寫），這次只升無關欄位的標籤：舊循環完全沒變，照常放行。</summary>
    [Fact]
    public async Task Upgrade_UnrelatedField_WithExistingLegacyCycle_Applies()
    {
        var res = await UpgradeAsync(["field:swap.c"], aEq: "item", bEq: "a", cLabel: "備註二", afterOpen: db =>
        {
            var fields = db.Set<Field>().ToList().Where(f => f.Config.Lookup != null).ToList();
            var a = fields.Single(f => Zh(f) == "甲");
            var b = fields.Single(f => Zh(f) == "乙");
            a.Config = a.Config with { Lookup = a.Config.Lookup! with { Match = [a.Config.Lookup.Match[0] with { EqFieldId = b.Id }] } };
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    // ---- 舊循環被部分升級重接（#502 第三輪）----

    private static string FieldJson(string code, string label, string? eq) => eq is null
        ? $$"""{ "code": "{{code}}", "type": "text", "label": { "zh-TW": "{{label}}" }, "config": {} }"""
        : $$"""
          { "code": "{{code}}", "type": "text", "label": { "zh-TW": "{{label}}" },
            "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{eq}}" } ], "value": "src.val" } } }
          """;

    /// <summary>ring 模組四個查表欄位 a、b、c、d，各自讀 eq 指定的欄位（item 或另一個欄位）。</summary>
    private static string Ring(string version, string a, string b, string c, string d) => $$"""
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": { "id": "t502-swap", "version": "{{version}}", "name": { "zh-TW": "查表升級" },
            "requires": { "apps": [], "entities": [], "masters": [] } },
          "groups": [],
          "modules": [
            { "code": "src", "key": "t502s-src", "name": { "zh-TW": "對照" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "key", "type": "text", "label": { "zh-TW": "鍵" }, "config": {} },
                { "code": "val", "type": "text", "label": { "zh-TW": "值" }, "config": {} }
              ] } ], "permissions": [] },
            { "code": "ring", "key": "t502s-ring", "name": { "zh-TW": "四欄" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "item", "type": "text", "label": { "zh-TW": "品項" }, "config": {} },
                {{FieldJson("a", "甲", a)}}, {{FieldJson("b", "乙", b)}}, {{FieldJson("c", "丙", c)}}, {{FieldJson("d", "丁", d)}}
              ] } ], "permissions": [] }
          ]
        }
        """;

    /// <summary>
    /// 1.0.0：甲、丙讀品項，乙讀甲、丁讀丙。客戶改成 甲↔乙、丙↔丁 兩個舊環（資料庫直接寫）。
    /// 1.1.0：甲讀丁、丙讀乙，乙、丁讀品項（合法 DAG）。
    /// </summary>
    private async Task<HttpResponseMessage> UpgradeRingAsync(params string[] fields)
    {
        (await Import(Ring("1.0.0", "item", "a", "item", "c"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var all = db.Set<Field>().ToList().Where(f => f.Config.Lookup != null).ToDictionary(f => Zh(f)!);
            void Reads(string from, string to) =>
                all[from].Config = all[from].Config with { Lookup = all[from].Config.Lookup! with { Match = [all[from].Config.Lookup!.Match[0] with { EqFieldId = all[to].Id }] } };
            Reads("甲", "乙");
            Reads("丙", "丁");
            db.SaveChanges();
        }
        var imported = await Import(Ring("1.1.0", "d", "item", "b", "item"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        return await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade",
            new { token = (await JsonOf(preview)).GetProperty("token").GetString(), items = fields.Select(f => $"field:ring.{f}").ToArray() });
    }

    /// <summary>只採甲→丁、丙→乙，保留舊的 乙→甲、丁→丙：兩個舊環被重接成 甲→丁→丙→乙→甲，成員同為四欄，必須拒絕。</summary>
    [Fact]
    public async Task Upgrade_PartialRewiresTwoLegacyCyclesIntoOne_Rejected()
    {
        var res = await UpgradeRingAsync("a", "c");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync()).Should().Contain("形成循環");
    }

    [Fact]
    public async Task Upgrade_AllFour_Applies() =>
        (await UpgradeRingAsync("a", "b", "c", "d")).StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary>只採乙、丁（改讀品項）＝純粹移除相依：兩個舊環都拆掉，放行。</summary>
    [Fact]
    public async Task Upgrade_OnlyRemovesDependencies_Applies() =>
        (await UpgradeRingAsync("b", "d")).StatusCode.Should().Be(HttpStatusCode.OK);
}
