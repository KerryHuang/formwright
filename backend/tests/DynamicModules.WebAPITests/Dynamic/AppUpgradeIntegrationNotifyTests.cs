using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整合事件通知群組的升級三方判斷（v4 修正輪主控裁決 5，X8）：宣告的代號沒變就保留現值（含清空）；變了而客戶沒改就套新的；兩邊都改是衝突。
/// 「客戶沒改」以安裝時登記的群組為準，之後調整群組對應不算客戶改過。其他定義的改動照舊擋下。
/// 虛構套件：nt-src 有單據與明細；nt-job 的整合在單據確認時對每列建作業，不能自動調整時通知 gx。
/// </summary>
[Trait("Category", "Postgres")]
public partial class AppUpgradeIntegrationNotifyTests : IDisposable
{
    internal const string Src = "nt-src", Job = "nt-job", Event = "nt-make";
    private const string ItemId = "integration:fromSrc";
    private readonly SharedMasterRig _rig = new();

    public void Dispose() => _rig.Dispose();

    internal static readonly string SrcPackage = $$"""
        {
          "format": "formwright-app", "formatVersion": 18,
          "manifest": { "id": "{{Src}}", "version": "1.0.0", "name": { "zh-TW": "通知測試來源" } }, "groups": [],
          "modules": [
            { "code": "doc", "key": "nt-doc", "name": { "zh-TW": "單據" }, "kind": "standalone", "titleField": "no",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "no", "type": "text", "label": { "zh-TW": "單號" }, "config": { "required": true } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "confirmed", "label": { "zh-TW": "已確認" } } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ], "permissions": [] },
            { "code": "line", "key": "nt-line", "name": { "zh-TW": "明細" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "doc", "type": "reference", "label": { "zh-TW": "單據" }, "config": { "refTarget": { "kind": "module", "key": "doc" }, "relation": "detail" } },
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } } ] } ], "permissions": [] } ],
          "workflows": [ { "module": "doc", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "confirmed" } ],
            "transitions": [ { "from": "draft", "to": "confirmed", "groups": [] }, { "from": "confirmed", "to": "draft", "groups": [] } ] } ]
        }
        """;

    internal static string JobPackage(string version, string[] notify, string name = "確認建作業", string more = "") => $$"""
        {
          "format": "formwright-app", "formatVersion": 18,
          "manifest": { "id": "{{Job}}", "version": "{{version}}", "name": { "zh-TW": "通知測試" } },
          "groups": [ { "code": "gx", "name": { "zh-TW": "甲組" } }, { "code": "gy", "name": { "zh-TW": "乙組" } }, { "code": "idle", "name": { "zh-TW": "還沒用到的組" } }{{more}} ],
          "integrations": [ { "code": "fromSrc", "name": { "zh-TW": "來源單據" }, "onPartnerClosed": "skip",
            "with": [ { "id": "{{Src}}", "modules": ["doc", "line"] } ],
            "fields": [ { "module": "job", "block": "main", "code": "srcLine", "type": "reference", "label": { "zh-TW": "來源明細" },
              "config": { "relation": "lineTrace", "readOnly": true, "refTarget": { "kind": "module", "app": "{{Src}}", "key": "line" } } } ],
            "events": [ { "code": "{{Event}}", "name": { "zh-TW": "{{name}}" }, "active": true, "source": "{{Src}}/doc",
              "trigger": { "on": "transition", "from": ["draft"], "to": "confirmed" }, "when": null,
              "effects": [ { "code": "create", "kind": "create", "target": "job", "each": "{{Src}}/line",
                "set": [ { "to": "job.srcLine", "from": { "side": "line", "field": "$row" } },
                         { "to": "job.name", "from": { "side": "line", "field": "{{Src}}/line.name" } },
                         { "to": "job.qty", "from": { "side": "line", "field": "{{Src}}/line.qty" } },
                         { "to": "job.status", "const": "opt_draft" } ] } ],
              "amend": { "updateWhen": { "states": ["draft"] }, "set": ["job.qty"],
                "cancelWhenZero": { "field": "{{Src}}/line.qty", "to": "cancelled" }, "notify": { "groups": {{JsonSerializer.Serialize(notify)}} } } } ],
            "checks": [] } ],
          "modules": [
            { "code": "job", "key": "nt-job-doc", "name": { "zh-TW": "作業" }, "kind": "standalone", "titleField": "name",
              "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [
                { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} },
                { "code": "qty", "type": "decimal", "label": { "zh-TW": "數量" }, "config": { "scale": 0 } },
                { "code": "status", "type": "enum", "label": { "zh-TW": "狀態" },
                  "options": [ { "code": "draft", "label": { "zh-TW": "草稿" } }, { "code": "cancelled", "label": { "zh-TW": "已取消" } } ],
                  "config": { "defaultValue": "opt_draft", "required": true } } ] } ],
              "permissions": [ { "group": "gx", "scope": "all", "privileges": {{Read}} }, { "group": "gy", "scope": "all", "privileges": {{Read}} } ] } ],
          "workflows": [ { "module": "job", "statusField": "status", "initial": "draft",
            "states": [ { "option": "draft" }, { "option": "cancelled", "readOnly": true, "cancelled": true } ],
            "transitions": [ { "from": "draft", "to": "cancelled", "groups": [] } ] } ]
        }
        """;

    private const string Read = """{ "read": true, "add": false, "edit": false, "delete": false, "printExport": false, "pricing": false, "approve": false }""";

    private long X => _rig.GroupId("planner");
    private long Y => _rig.GroupId("qa");
    private long Other => _rig.GroupId("floor");

    private async Task ImportAsync(string json)
    {
        var res = await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await res.Content.ReadAsStringAsync());
    }

    /// <summary>開兩個套件、啟用整合（自製套件預設停用）；事件通知 gx 對應的群組。</summary>
    private async Task SetupAsync(params string[] notify)
    {
        await ImportAsync(SrcPackage);
        await ImportAsync(JobPackage("1.0.0", notify.Length == 0 ? ["gx"] : notify));
        await _rig.OpenOkAsync(Src, new { groupMap = new Dictionary<string, object>() });
        await _rig.OpenOkAsync(Job, new { groupMap = new Dictionary<string, object> { ["gx"] = new { mode = "map", groupId = X }, ["gy"] = new { mode = "map", groupId = Y }, ["idle"] = new { mode = "map", groupId = Y } } });
        (await _rig.Admin.PutAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/integrations/fromSrc", new { enabled = true })).StatusCode.Should().Be(HttpStatusCode.OK);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
    }

    private AppIntegration Row() => _rig.Db(db => db.Set<AppIntegration>().AsNoTracking().Single(i => i.Code == "fromSrc"));

    private List<long>? Notify() => _rig.Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == Event)).Definition.Amend!.NotifyGroupIds;

    private void Edit(Func<EventDefinition, EventDefinition> change) => _rig.Db(db =>
    {
        var e = db.Set<ModuleEvent>().Single(x => x.Key == Event);
        e.Definition = change(e.Definition);
    });

    private void SetNotify(params long[]? groups) => Edit(d => d with { Amend = d.Amend! with { NotifyGroupIds = groups?.ToList() } });

    private async Task RemapAsync(string code, long group, string app = Job)
    {
        var url = $"{Base}/app-group-maps/{app}";
        var preview = await _rig.Admin.PostAsJsonAsync($"{url}/preview", new { group = code, mode = "map", groupId = group });
        preview.StatusCode.Should().Be(HttpStatusCode.OK, await preview.Content.ReadAsStringAsync());
        var token = (await JsonOf(preview)).GetProperty("token").GetString();
        var res = await _rig.Admin.PutAsJsonAsync($"{url}/{code}", new { mode = "map", groupId = group, token });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    private async Task DeleteGroupAsync(long id) =>
        (await _rig.Admin.DeleteAsync($"{Base}/admin/groups/{id}")).IsSuccessStatusCode.Should().BeTrue();

    private async Task<(JsonElement Preview, JsonElement Item)> PreviewAsync()
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        var preview = await JsonOf(res);
        return (preview, preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == ItemId));
    }

    private async Task UpgradeOkAsync()
    {
        var (preview, item) = await PreviewAsync();
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
    }

    private async Task ConflictAsync()
    {
        var (_, item) = await PreviewAsync();
        item.GetProperty("applicable").GetBoolean().Should().BeFalse(item.ToString());
        item.GetProperty("reason").GetString().Should().Be("integrationConflict");
        item.GetProperty("detail").GetString().Should().Contain(Event);
    }

    // ---- 宣告的代號沒變：現值原樣保留 ----

    public enum Now { Installed, Cleared, Empty, Changed, Remapped }

    [Theory]
    [InlineData(Now.Installed)]
    [InlineData(Now.Cleared)]
    [InlineData(Now.Empty)]
    [InlineData(Now.Changed)]
    [InlineData(Now.Remapped)]
    public async Task SameCodes_KeepTheCurrentValue(Now now)
    {
        await SetupAsync();
        switch (now)
        {
            case Now.Cleared: SetNotify(null); break;
            case Now.Empty: SetNotify([]); break;
            case Now.Changed: SetNotify(Other, Y); break;
            case Now.Remapped: await RemapAsync("gx", Other); break;
        }
        var before = Notify();
        await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));

        await UpgradeOkAsync();

        if (before is null) Notify().Should().BeNull();
        else Notify().Should().Equal(before);
        _rig.Db(db => db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == Event)).NameI18n.Resolve("zh-TW").Should().Be("確認時建作業", "其他部分照新版");
    }

    /// <summary>已刪除的群組不能讓升級失敗。刪群組時管理員確認過會沒有人收到通知（#544），清成空的就維持；舊版沒清、只剩失效的才用宣告現在的對應。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task DeletedGroups_AreDropped(bool anotherRemains, bool leftByOlderVersion)
    {
        await SetupAsync();
        if (anotherRemains) SetNotify(X, Other);
        var y = Y;
        var x = X;
        await RemapAsync("gx", y);
        await DeleteGroupAsync(x);
        if (leftByOlderVersion) SetNotify(x);
        await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));
        var other = Other;

        await UpgradeOkAsync();

        Notify().Should().Equal(anotherRemains ? [other] : leftByOlderVersion ? [y] : Array.Empty<long>());
    }

    /// <summary>刪群組順手清掉通知對象不算客戶改過：新版改了通知對象照樣能套。</summary>
    [Fact]
    public async Task ChangedCodes_AfterTheOnlyGroupWasDeleted_TheNewOnesApply()
    {
        await SetupAsync();
        var y = Y;
        await DeleteGroupAsync(X);
        Notify().Should().BeEmpty();
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await UpgradeOkAsync();

        Notify().Should().Equal(y);
    }

    // ---- 宣告變了 ----

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedCodes_CustomerDidNotChange_TheNewOnesApply(bool remapped)
    {
        await SetupAsync();
        // 開啟後調整過對應：事件還是通知原來的群組，不算客戶改過
        if (remapped) await RemapAsync("gx", Other);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await UpgradeOkAsync();

        Notify().Should().Equal(Y);
        // 登記跟著換：再升一版仍認得出客戶沒改
        await ImportAsync(JobPackage("1.2.0", ["gy", "gx"]));
        await UpgradeOkAsync();
        Notify().Should().BeEquivalentTo([Y, remapped ? Other : X]);
    }

    [Theory]
    [InlineData(Now.Cleared)]
    [InlineData(Now.Changed)]
    public async Task ChangedCodes_CustomerChangedToo_IsAConflict(Now now)
    {
        await SetupAsync();
        if (now == Now.Cleared) SetNotify(null);
        else SetNotify(Other);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await ConflictAsync();

        var version = _rig.Db(db => db.Set<App>().AsNoTracking().Single(a => a.Key == Job).PackageVersion);
        version.Should().Be("1.0.0");
    }

    /// <summary>新版新增、只有整合通知用到的群組：勾了整合就要建出來，不能靜默變成不通知任何人。</summary>
    [Fact]
    public async Task ChangedCodes_ToAGroupAddedByTheNewVersion_CreatesIt()
    {
        await SetupAsync();
        await ImportAsync(JobPackage("1.1.0", ["gx", "gnew"], more: """, { "code": "gnew", "name": { "zh-TW": "新版加的組" } }"""));

        await UpgradeOkAsync();

        var made = _rig.Db(db => db.Set<PermissionGroup>().AsNoTracking().ToList()).Single(g => g.NameI18n.Resolve("zh-TW") == "新版加的組").Id;
        Notify().Should().BeEquivalentTo([X, made]);
    }

    /// <summary>對應的群組刪掉後，新版的整合改成通知它：群組段要列出來讓人重新對應，不能直接當沒有。</summary>
    [Fact]
    public async Task ChangedCodes_ToAGroupWhoseMappingWasDeleted_CanBeMappedAgain()
    {
        await SetupAsync();
        await RemapAsync("idle", Other);
        var y = Y;
        await DeleteGroupAsync(Other);
        await ImportAsync(JobPackage("1.1.0", ["idle"]));
        var body = new Dictionary<string, object> { ["idle"] = new { mode = "map", groupId = y } };
        var preview = await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade/preview", new { groupMap = body }));
        preview.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("code").GetString()).Should().Contain("idle");

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId }, groupMap = body });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Notify().Should().Equal(y);
    }

    /// <summary>
    /// 舊版由第一個事件通知的群組，對應已經失效；新版第一個事件不再通知它、改由新的事件通知。前後兩版整份整合用到的代號一樣，
    /// 但對新的事件來說是新的對象，仍要列出來讓人重新對應，否則那個事件會沒有通知對象（#598）。
    /// </summary>
    [Fact]
    public async Task CodeTakenOverByAnotherEvent_WhoseMappingWasDeleted_IsListed_598()
    {
        await SetupAsync("idle");
        await RemapAsync("idle", Other);
        await DeleteGroupAsync(Other);
        var next = JsonNode.Parse(JobPackage("1.1.0", ["gy"]))!;
        var events = next["integrations"]![0]!["events"]!.AsArray();
        var second = JsonNode.Parse(events[0]!.ToJsonString().Replace(Event, "nt-second"))!;
        second["trigger"] = JsonNode.Parse("""{ "on": "transition", "from": ["confirmed"], "to": "draft" }""");
        second["amend"]!["notify"] = JsonNode.Parse("""{ "groups": ["idle"] }""");
        events.Add(second);
        await ImportAsync(next.ToJsonString());

        var (preview, _) = await PreviewAsync();

        preview.GetProperty("groups").EnumerateArray().Select(g => g.GetProperty("code").GetString()).Should().Contain("idle");
    }

    /// <summary>舊版刪群組留下的失效 Id、又沒有登記：不能當成客戶改過，新版改了通知對象照樣能套。</summary>
    [Fact]
    public async Task OldRowsWithoutTheRecord_LeftoverOfADeletedGroup_IsNotAChange()
    {
        await SetupAsync();
        var (x, y) = (X, Y);
        await DeleteGroupAsync(x);
        SetNotify(x);
        ForgetTheRecord();
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await UpgradeOkAsync();

        Notify().Should().Equal(y);
    }

    private void ForgetTheRecord() => _rig.Db(db =>
    {
        var row = db.Set<AppIntegration>().Single(i => i.Code == "fromSrc");
        var items = JsonNode.Parse(row.ItemsJson!)!.AsObject();
        items.Remove("notifyGroups");
        row.ItemsJson = items.ToJsonString();
    });

    /// <summary>登記是這次才加的：舊資料的 ItemsJson 沒有它，現值等於宣告的對應就當成沒改過。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldRowsWithoutTheRecord_CompareWithTheDeclaration(bool untouched)
    {
        await SetupAsync();
        ForgetTheRecord();
        if (!untouched) SetNotify(Other);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        if (!untouched) { await ConflictAsync(); return; }
        await UpgradeOkAsync();
        Notify().Should().Equal(Y);
    }

    // ---- 通知群組以外的改動照舊擋下 ----

    public enum Change { When, EffectKind, Target, Mapping, AmendStates, AmendSet, AmendCancel }

    [Theory]
    [InlineData(Change.When)]
    [InlineData(Change.EffectKind)]
    [InlineData(Change.Target)]
    [InlineData(Change.Mapping)]
    [InlineData(Change.AmendStates)]
    [InlineData(Change.AmendSet)]
    [InlineData(Change.AmendCancel)]
    public async Task OtherDefinitionChanges_StillBlock_UpgradeAndRetry(Change change)
    {
        await SetupAsync();
        Edit(d => change switch
        {
            Change.When => d with { When = JsonSerializer.SerializeToElement(new { all = Array.Empty<object>() }) },
            Change.EffectKind => d with { Effects = [d.Effects[0] with { Kind = "update" }] },
            Change.Target => d with { Effects = [d.Effects[0] with { TargetModuleKey = "nt-doc" }] },
            Change.Mapping => d with { Effects = [d.Effects[0] with { Set = d.Effects[0].Set!.Skip(1).ToList() }] },
            Change.AmendStates => d with { Amend = d.Amend! with { UpdateWhenStates = [] } },
            Change.AmendSet => d with { Amend = d.Amend! with { SetFieldIds = [] } },
            _ => d with { Amend = d.Amend! with { CancelWhenZero = null } }
        });
        await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));

        await ConflictAsync();
        await _rig.Admin.PostAsync($"{SharedMasterRig.Apps}/{Job}/integrations/fromSrc/retry", null);

        Row().Status.Should().Be(IntegrationStatus.Blocked);
        Row().Reason.Should().Contain("itemConflict").And.Contain(Event);
    }

    // ---- X6 升級預覽的 token 含群組對應 ----

    [Fact]
    public async Task UpgradePreview_IsStale_AfterTheGroupMapChanged()
    {
        await SetupAsync();
        await ImportAsync(JobPackage("1.1.0", ["gy"]));
        var (preview, _) = await PreviewAsync();
        await RemapAsync("gy", Other);

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId } });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        Notify().Should().Equal(X);
    }

    /// <summary>
    /// 現在的內容一模一樣、只有對應變了：idle 在舊版沒有權限也沒有引用，改對應不動任何授權；新版的通知對象卻會解析成另一個群組。
    /// 上一案的群組有權限，現況跟著變，證明不了對應本身有進 token。
    /// </summary>
    [Fact]
    public async Task UpgradePreview_IsStale_WhenOnlyTheMapChanged()
    {
        await SetupAsync();
        await ImportAsync(JobPackage("1.1.0", ["idle"]));
        var (preview, _) = await PreviewAsync();
        await RemapAsync("idle", Other);

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId } });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        Notify().Should().Equal(X);
    }

    /// <summary>一起升級的共用主檔也一樣：主檔的對應在預覽後變了，整份預覽失效。</summary>
    [Fact]
    public async Task UpgradePreview_IsStale_AfterTheMastersGroupMapChanged()
    {
        // 內建的往來對象退成舊版，crm 的升級預覽就會帶它一起升（同 AppUpgradeMasterTests）
        await _rig.OpenOkAsync("crm", CrmMasterTests.CrmBody);
        _rig.Db(db => { db.Set<App>().Single(a => a.Key == "partner").PackageVersion = "1.0.0"; });
        async Task<string?> TokenAsync() => (await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/crm/upgrade/preview", new { }))).GetProperty("token").GetString();
        var token = await TokenAsync();
        (await TokenAsync()).Should().NotBeNull().And.Be(token, "沒有改動時 token 穩定");

        await RemapAsync("steward", Y, "partner");

        (await TokenAsync()).Should().NotBe(token);
        (await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/crm/upgrade", new { token, items = Array.Empty<string>() })).StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    /// <summary>新版新增、只有整合通知用到的群組：預覽就要列出來讓人選（#572），選對應到現有群組時不另建，通知的就是那一個。</summary>
    [Fact]
    public async Task ChangedCodes_ToAGroupAddedByTheNewVersion_IsListed_AndCanBeMappedToAnExistingOne()
    {
        await SetupAsync();
        await ImportAsync(JobPackage("1.1.0", ["gx", "gnew"], more: """, { "code": "gnew", "name": { "zh-TW": "新版加的組" } }"""));
        var (first, _) = await PreviewAsync();
        var row = first.GetProperty("groups").EnumerateArray().Single(g => g.GetProperty("code").GetString() == "gnew");
        row.GetProperty("reason").GetString().Should().Be("new");
        var other = Other;
        var groups = _rig.Db(db => db.Set<PermissionGroup>().Count());
        var body = new Dictionary<string, object> { ["gnew"] = new { mode = "map", groupId = other } };
        var preview = await JsonOf(await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade/preview", new { groupMap = body }));

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId }, groupMap = body });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Notify().Should().BeEquivalentTo([X, other]);
        _rig.Db(db => db.Set<PermissionGroup>().Count()).Should().Be(groups);
    }

    /// <summary>舊資料沒有登記、又先調整了對應（#584）：調整前先照舊對應補記，之後的升級才認得出客戶沒改；真的改過的照樣是衝突。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldRowsWithoutTheRecord_RemappedBeforeTheUpgrade(bool untouched)
    {
        await SetupAsync();
        ForgetTheRecord();
        if (!untouched) SetNotify(Y);
        await RemapAsync("gx", Other);
        await ImportAsync(JobPackage("1.1.0", ["gy", "gx"]));

        if (!untouched) { await ConflictAsync(); return; }
        await UpgradeOkAsync();
        Notify().Should().BeEquivalentTo([Y, Other]);
    }

    /// <summary>舊資料沒有登記，客戶把通知改成 Y，之後代號也剛好改對應到 Y：不能因為兩邊碰巧相同就當成沒改過，被新版蓋掉。</summary>
    [Fact]
    public async Task OldRowsWithoutTheRecord_CustomerValueEqualToTheNewMapping_IsStillAConflict()
    {
        await SetupAsync();
        ForgetTheRecord();
        SetNotify(Y);
        await RemapAsync("gx", Y);
        await RemapAsync("idle", Other);
        await ImportAsync(JobPackage("1.1.0", ["idle"]));

        await ConflictAsync();
        Notify().Should().Equal(Y);
    }

    /// <summary>已經有登記的不因調整對應改寫：客戶改過之後才調整，仍然是衝突。</summary>
    [Fact]
    public async Task Remap_DoesNotOverwriteTheRecord()
    {
        await SetupAsync();
        SetNotify(Y);
        await RemapAsync("gx", Y);
        await RemapAsync("gx", Other);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await ConflictAsync();
    }
}
