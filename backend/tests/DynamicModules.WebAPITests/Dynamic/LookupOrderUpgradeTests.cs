using System.Net;
using System.Net.Http.Json;
using System.Text;
using FluentAssertions;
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

    private static string Package(string version, string aEq, string bEq) => $$"""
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
                  "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{bEq}}" } ], "value": "src.val" } } }
              ] } ], "permissions": [] }
          ]
        }
        """;

    private Task<HttpResponseMessage> Import(string json) =>
        _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    private async Task<HttpResponseMessage> UpgradeAsync(params string[] items)
    {
        (await Import(Package("1.0.0", "item", "a"))).StatusCode.Should().Be(HttpStatusCode.Created);
        var opened = await _admin.PostAsJsonAsync($"{Apps}/packages/{AppId}/open", new { groupMap = new Dictionary<string, object>() });
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var imported = await Import(Package("1.1.0", "b", "item"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade/preview", new { });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var token = (await JsonOf(preview)).GetProperty("token").GetString();
        return await _admin.PostAsJsonAsync($"{Apps}/{AppId}/upgrade", new { token, items });
    }

    [Fact]
    public async Task Upgrade_DependencyDirectionSwaps_BothVersionsValid_Applies()
    {
        var res = await UpgradeAsync("field:swap.a", "field:swap.b");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Upgrade_FinalSettingHasCycle_Rejected()
    {
        // 只升甲：甲 依 乙、乙（舊版）依 甲 → 最終設定真有循環
        var res = await UpgradeAsync("field:swap.a");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync()).Should().Contain("形成循環");
    }
}
