using System.Net;
using System.Net.Http.Json;
using System.Text;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 貢獻到共用主檔的欄位升級時也驗最終查表相依（#502）：1.0.0 甲 依 丙、乙 依 甲；1.1.0 甲 依 乙、乙 依 丙。
/// 兩版都是 DAG，全部升級可以；只升甲會留下 甲↔乙，要整批拒絕並回滾（甲的設定仍是舊的）。
/// </summary>
public sealed class LookupOrderContributionUpgradeTests : IDisposable
{
    private const string AppId = "t502-contrib", Master = "partner/partner";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static string Package(string version, string aEq, string bEq) => $$"""
        {
          "format": "formwright-app", "formatVersion": 28,
          "manifest": { "id": "t502-contrib", "version": "{{version}}", "name": { "zh-TW": "貢獻查表升級" },
            "requires": { "masters": [ { "id": "partner", "modules": ["partner"] } ] } },
          "groups": [],
          "modules": [
            { "code": "src", "key": "t502c-src", "name": { "zh-TW": "對照" }, "kind": "standalone", "titleField": "title",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本資料" }, "fields": [
                { "code": "title", "type": "text", "label": { "zh-TW": "標題" }, "config": { "required": true } },
                { "code": "key", "type": "text", "label": { "zh-TW": "鍵" }, "config": {} },
                { "code": "val", "type": "text", "label": { "zh-TW": "值" }, "config": {} }
              ] } ], "permissions": [] }
          ],
          "contributions": [ { "master": "partner", "module": "partner", "block": { "code": "ext", "name": { "zh-TW": "擴充" } },
            "fields": [
              { "code": "c", "type": "text", "label": { "zh-TW": "丙" }, "config": {} },
              { "code": "a", "type": "text", "label": { "zh-TW": "甲" },
                "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{aEq}}" } ], "value": "src.val" } } },
              { "code": "b", "type": "text", "label": { "zh-TW": "乙" },
                "config": { "lookup": { "module": "src", "match": [ { "field": "src.key", "eq": "{{bEq}}" } ], "value": "src.val" } } }
            ] } ]
        }
        """;

    private async Task<HttpResponseMessage> UpgradeAsync(params string[] items)
    {
        await _rig.ImportAsync(Package("1.0.0", "c", "a"));
        await _rig.OpenOkAsync(AppId, new { groupMap = new Dictionary<string, object>() });
        var imported = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(Package("1.1.0", "b", "c"), Encoding.UTF8, "application/json"));
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var preview = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{AppId}/upgrade/preview", new { });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var body = await JsonOf(preview);
        body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetString()).Should().Contain($"field:{Master}.a");
        return await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{AppId}/upgrade", new { token = body.GetProperty("token").GetString(), items });
    }

    private static string? Zh(Field f) => f.LabelI18n.Values.FirstOrDefault(v => v.Key == "zh-TW").Value;

    /// <summary>甲的查表條件讀的是哪個欄位的標籤。</summary>
    private string? AReads() => _rig.Db(db =>
    {
        var fields = db.Set<Field>().ToList();
        var a = fields.Single(f => Zh(f) == "甲" && f.Config.Lookup is not null);
        return Zh(fields.Single(f => f.Id == a.Config.Lookup!.Match[0].EqFieldId));
    });

    [Fact]
    public async Task Upgrade_BothContributedFields_Applies()
    {
        var res = await UpgradeAsync($"field:{Master}.a", $"field:{Master}.b");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        AReads().Should().Be("乙");
    }

    [Fact]
    public async Task Upgrade_OnlyA_LeavesCycle_RejectedAndRolledBack()
    {
        var res = await UpgradeAsync($"field:{Master}.a");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        System.Text.RegularExpressions.Regex.Unescape(await res.Content.ReadAsStringAsync()).Should().Contain("形成循環");
        AReads().Should().Be("丙", "整批回滾，甲的設定還是舊的");
    }
}
