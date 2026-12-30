using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 積木包自己的事件（不是整合）改變通知群組的升級（#585）：只有這裡用到的群組也要列得出來、建得出來，不能靜默變成不通知任何人。
/// 虛構套件 ne-job：單據確認時對每列建作業，不能自動調整時通知 gx。
/// </summary>
public sealed class AppUpgradeEventNotifyTests : IDisposable
{
    private const string Job = "ne-job", Event = "ne-make", ItemId = "event:ne-make";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    private static string Package(string version, string[] notify, string more = "") => $$"""
        {
          "format": "formwright-app", "formatVersion": 18,
          "manifest": { "id": "{{Job}}", "version": "{{version}}", "name": { "zh-TW": "事件通知測試" } },
          "groups": [ { "code": "gx", "name": { "zh-TW": "甲組" } }, { "code": "idle", "name": { "zh-TW": "還沒用到的組" } }{{more}} ],
          "modules": [
            { "code": "doc", "key": "ne-doc", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "confirmed", "label": { "zh-TW": "已確認" } } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ],
              "permissions": [ { "group": "gx", "scope": "all", "privileges": { "read": true, "add": false, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false } } ] },
            { "code": "line", "key": "ne-line", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" } },
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } } ] } ], "permissions": [] },
            { "code": "job", "key": "ne-job-doc", "name": { "zh-TW": "作業" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "srcLine", "type": "reference", "label": { "zh-TW": "來源明細" }, "config": { "relation": "lineTrace", "readOnly": true, "refTarget": { "kind": "module", "key": "line" } } },
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "cancelled", "label": { "zh-TW": "已取消" } } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ], "permissions": [] } ],
          "workflows": [
            { "module": "doc", "statusField": "status", "initial": "draft", "states": [ { "option": "draft" }, { "option": "confirmed" } ],
              "transitions": [ { "from": "draft", "to": "confirmed", "groups": [] }, { "from": "confirmed", "to": "draft", "groups": [] } ] },
            { "module": "job", "statusField": "status", "initial": "draft", "states": [ { "option": "draft" }, { "option": "cancelled", "readOnly": true, "cancelled": true } ],
              "transitions": [ { "from": "draft", "to": "cancelled", "groups": [] } ] } ],
          "events": [ { "code": "{{Event}}", "name": { "zh-TW": "確認建作業" }, "active": true, "source": "doc",
            "trigger": { "on": "transition", "from": ["draft"], "to": "confirmed" }, "when": null,
            "effects": [ { "code": "create", "kind": "create", "target": "job", "each": "line",
              "set": [ { "to": "job.srcLine", "from": { "side": "line", "field": "$row" } }, { "to": "job.name", "from": { "side": "line", "field": "line.name" } },
                       { "to": "job.qty", "from": { "side": "line", "field": "line.qty" } }, { "to": "job.status", "const": "opt_draft" } ] } ],
            "amend": { "updateWhen": { "states": ["draft"] }, "set": ["job.qty"], "cancelWhenZero": { "field": "line.qty", "to": "cancelled" },
              "notify": { "groups": {{JsonSerializer.Serialize(notify)}} } } } ]
        }
        """;

    private const string NewGroup = """, { "code": "gnew", "name": { "zh-TW": "新版加的組" } }""";

    private long X => _rig.GroupId("planner");
    private long Other => _rig.GroupId("floor");

    private List<long>? Notify() => _rig.Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == Event)).Definition.Amend!.NotifyGroupIds;

    private List<string> Groups() => _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().ToList()).Select(g => g.NameI18n.Resolve("zh-TW")).ToList();

    private async Task ImportAsync(string json)
    {
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await res.Content.ReadAsStringAsync());
    }

    /// <summary>idle 在開啟時略過。</summary>
    private async Task SetupAsync()
    {
        await ImportAsync(Package("1.0.0", ["gx"]));
        await _rig.OpenOkAsync(Job, new { groupMap = new Dictionary<string, object> { ["gx"] = new { mode = "map", groupId = X }, ["idle"] = new { mode = "skip" } } });
        Notify().Should().Equal(X);
    }

    private async Task<JsonElement> PreviewAsync(object? groupMap = null)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade/preview", new { groupMap = groupMap ?? new { } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return await JsonOf(res);
    }

    private async Task ApplyAsync(JsonElement preview, object? groupMap = null, params string[] items)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items, groupMap = groupMap ?? new { } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedToANewGroup_CreatesOrMapsIt(bool mapToExisting)
    {
        await SetupAsync();
        await ImportAsync(Package("1.1.0", ["gx", "gnew"], NewGroup));
        var other = Other;
        object map = new Dictionary<string, object> { ["gnew"] = mapToExisting ? new { mode = "map", groupId = other } : new { mode = "create" } };
        var preview = await PreviewAsync(map);
        preview.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("code").GetString()).Should().Contain("gnew");

        await ApplyAsync(preview, map, ItemId);

        var expected = mapToExisting ? other : _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().ToList()).Single(g => g.NameI18n.Resolve("zh-TW") == "新版加的組").Id;
        Notify().Should().BeEquivalentTo([X, expected]);
    }

    /// <summary>沒勾這個事件就不建群組，也不改通知對象。</summary>
    [Fact]
    public async Task NotSelected_CreatesNoGroup()
    {
        await SetupAsync();
        await ImportAsync(Package("1.1.0", ["gx", "gnew"], NewGroup));

        await ApplyAsync(await PreviewAsync());

        Groups().Should().NotContain("新版加的組");
        Notify().Should().Equal(X);
    }

    /// <summary>開啟時略過的群組，新版的事件才開始通知它：群組段要列出來讓人對應，和整合的通知一致。</summary>
    [Fact]
    public async Task ChangedToASkippedGroup_IsListed()
    {
        await SetupAsync();
        await ImportAsync(Package("1.1.0", ["gx", "idle"]));
        var map = new Dictionary<string, object> { ["idle"] = new { mode = "map", groupId = Other } };
        var preview = await PreviewAsync(map);
        preview.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("code").GetString()).Should().Contain("idle");

        await ApplyAsync(preview, map, ItemId);

        Notify().Should().BeEquivalentTo([X, Other]);
    }

    /// <summary>只更新事件的其他屬性：通知對象照舊，包括客戶自己加的群組。現況的群組代號是客戶群組自己的，不是積木包的代號。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OtherPropertiesChanged_KeepsTheRecipients(bool customized)
    {
        await SetupAsync();
        if (customized) _rig.Db(db =>
        {
            var e = db.Set<ModuleEvent>().Single(x => x.Key == Event);
            e.Definition = e.Definition with { Amend = e.Definition.Amend! with { NotifyGroupIds = [X, Other] } };
        });
        await ImportAsync(Package("1.1.0", ["gx"]).Replace("確認建作業", "確認後建作業"));

        await ApplyAsync(await PreviewAsync(), null, ItemId);

        _rig.Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == Event)).NameI18n.Resolve("zh-TW").Should().Be("確認後建作業");
        Notify().Should().BeEquivalentTo(customized ? [X, Other] : new[] { X });
    }
}
