using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using FluentAssertions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

// 第三輪：事件換來源、同代號重建、升級會用到的群組對應（#576、#586）。
public partial class AppUpgradeIntegrationNotifyTests
{
    // ---- 必修 2：來源有沒有改變，比新舊宣告 ----

    /// <param name="modules">套件自己有沒有「計畫」與它的明細。</param>
    /// <param name="moved">事件改由「計畫」觸發，通知的代號不變。</param>
    private static string PlanPackage(string version, bool modules, bool moved)
    {
        var job = JsonNode.Parse(JobPackage(version, ["gx"]))!;
        if (modules)
        {
            var src = JsonNode.Parse(SrcPackage.Replace("\"doc\"", "\"plan\"", StringComparison.Ordinal).Replace("\"line\"", "\"planline\"", StringComparison.Ordinal)
                .Replace("nt-doc", "nt-plan", StringComparison.Ordinal).Replace("nt-line", "nt-planline", StringComparison.Ordinal))!;
            foreach (var m in src["modules"]!.AsArray()) job["modules"]!.AsArray().Add(m!.DeepClone());
            foreach (var w in src["workflows"]!.AsArray()) job["workflows"]!.AsArray().Add(w!.DeepClone());
        }
        if (!moved) return job.ToJsonString();
        var ev = job["integrations"]![0]!["events"]![0]!;
        ev["source"] = "plan";
        ev["effects"]![0]!["each"] = "planline";
        ev["effects"]![0]!["set"] = JsonNode.Parse("""
            [ { "to": "job.name", "from": { "side": "line", "field": "planline.name" } },
              { "to": "job.qty", "from": { "side": "line", "field": "planline.qty" } }, { "to": "job.status", "const": "opt_draft" } ]
            """);
        ev["amend"]!["cancelWhenZero"]!["field"] = "planline.qty";
        return job.ToJsonString();
    }

    private async Task SetupPackageAsync(string job)
    {
        await ImportAsync(SrcPackage);
        await ImportAsync(job);
        await _rig.OpenOkAsync(Src, new { groupMap = new Dictionary<string, object>() });
        await _rig.OpenOkAsync(Job, new { groupMap = new Dictionary<string, object> { ["gx"] = new { mode = "map", groupId = X }, ["gy"] = new { mode = "map", groupId = Y }, ["idle"] = new { mode = "map", groupId = Y } } });
        await EnableAsync(true);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
    }

    /// <summary>
    /// 新版把事件換成另一個來源模組（本來就有的，或這次才新增、預覽時還沒有 ID 的）。事件還在：預覽就列為衝突，不會勾了才 400。
    /// 事件已經刪掉：當成新事件照新版安裝，客戶原本為舊來源指定的收件人不帶過去，標記也不留。
    /// </summary>
    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)]
    [InlineData(false, true, false)]
    [InlineData(false, false, false)]
    public async Task SourceChanged_IsKnownInThePreview_AndNeverCarriesTheRecipientsOver_586(bool eventExists, bool sourceExists, bool marked)
    {
        await SetupPackageAsync(PlanPackage("1.0.0", sourceExists, moved: false));
        if (marked) await AdjustAsync(Other);
        if (!eventExists) await DeleteEventAsync();
        await ImportAsync(PlanPackage("1.1.0", modules: true, moved: true));

        if (eventExists) { await ConflictAsync(); return; }
        var (preview, item) = await PreviewAsync();
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        var all = preview.GetProperty("items").EnumerateArray().Where(i => i.GetProperty("applicable").GetBoolean()).Select(i => i.GetProperty("id").GetString()!).ToArray();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = all });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());

        Notify().Should().Equal(X);
        Edited().Should().BeEmpty();
        await RetryAsync();
        Notify().Should().Equal(X);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
    }

    // ---- 裁決：同代號、同來源另外建的事件，以它現在的設定為準 ----

    /// <summary>
    /// 客戶清空通知後刪掉事件，再用同一個代號、同一個來源自己建一個並指定收件人：那是同一批有權限的管理員剛指定的，
    /// 照樣列得出來，重試與更新都保留，登記跟著它走。
    /// </summary>
    [Fact]
    public async Task RecreatedWithTheSameCodeAndSource_TheLatestRecipientsWin_586()
    {
        await SetupAsync();
        await AdjustAsync();
        var node = JsonNode.Parse(await _rig.Admin.GetStringAsync($"{Base}/events/{Event}"))!;
        var ev = (node is JsonArray list ? list[0] : node)!.DeepClone().AsObject();
        ev.Remove("warnings");
        ev.Remove("integrationApp");
        ev["definition"]!["amend"]!["notifyGroupIds"] = new JsonArray(Other);
        await DeleteEventAsync();
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/events", ev);
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());

        (await NotifyTokenAsync()).Should().NotBeNull();
        await RetryAsync();
        Notify().Should().Equal(Other);
        Chosen().Should().Equal(Other);

        await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));
        await UpgradeOkAsync();
        Notify().Should().Equal(Other);
    }

    // ---- 必修 5：這次會用到的群組對應進權杖 ----

    private async Task<long> NewGroupAsync(string name)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{Base}/admin/groups", new { name, locale = "zh-TW" });
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private async Task<HttpResponseMessage> UpgradeWithAsync(string? token) =>
        await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token, items = new[] { ItemId } });

    /// <summary>
    /// 預覽後刪掉新版要通知的群組：不能默默改成建一個沒有成員的新群組，套用是 409 要重新預覽。
    /// changed：通知換成另一個代號；marked：客戶指定過、舊版沒有宣告通知（保留客戶的，但那個群組照樣會被建出來）；deletedEvent：代號沒變，事件被刪、這次照宣告補建。
    /// </summary>
    [Theory]
    [InlineData("changed")]
    [InlineData("marked")]
    [InlineData("deletedEvent")]
    public async Task UpgradePreview_IsStale_AfterTheTargetGroupWasDeleted_586(string how)
    {
        await SetupPackageAsync(how switch { "marked" => WithoutNotify("1.0.0"), "deletedEvent" => JobPackage("1.0.0", ["idle"]), _ => JobPackage("1.0.0", ["gx"]) });
        await RemapAsync("idle", Other);
        if (how == "marked") MarkInTheRegistry(Y);
        if (how == "deletedEvent") await DeleteEventAsync();
        await ImportAsync(JobPackage("1.1.0", ["idle"], name: "新名稱"));
        var token = (await PreviewAsync()).Preview.GetProperty("token").GetString();
        (await PreviewAsync()).Preview.GetProperty("token").GetString().Should().Be(token);
        await DeleteGroupAsync(Other);
        var groups = _rig.Db(db => db.Set<Domain.Entities.Dynamic.PermissionGroup>().Count());

        var res = await UpgradeWithAsync(token);

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("upgradeStale");
        _rig.Db(db => db.Set<Domain.Entities.Dynamic.PermissionGroup>().Count()).Should().Be(groups);
    }

    /// <summary>不相干的群組：新增一個、刪掉沒有對應的、刪掉這次用不到的代號對應的，預覽都不過期。</summary>
    [Theory]
    [InlineData("added")]
    [InlineData("deleted")]
    [InlineData("deletedOtherCode")]
    public async Task UpgradePreview_StaysValid_WhenUnrelatedGroupsChange_586(string how)
    {
        const string more = """, { "code": "spare", "name": { "zh-TW": "備用組" } }""";
        var spare = await NewGroupAsync("備用");
        await ImportAsync(SrcPackage);
        await ImportAsync(JobPackage("1.0.0", ["gx"], more: more));
        await _rig.OpenOkAsync(Src, new { groupMap = new Dictionary<string, object>() });
        await _rig.OpenOkAsync(Job, new
        {
            groupMap = new Dictionary<string, object>
            {
                ["gx"] = new { mode = "map", groupId = X }, ["gy"] = new { mode = "map", groupId = Y }, ["idle"] = new { mode = "map", groupId = Other },
                ["spare"] = how == "deletedOtherCode" ? new { mode = "map", groupId = spare } : new { mode = "skip" }
            }
        });
        await EnableAsync(true);
        await ImportAsync(JobPackage("1.1.0", ["idle"], more: more));
        var token = (await PreviewAsync()).Preview.GetProperty("token").GetString();
        if (how == "added") await NewGroupAsync("新群組");
        else await DeleteGroupAsync(spare);

        var res = await UpgradeWithAsync(token);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Notify().Should().Equal(Other);
    }

    /// <summary>事件沒有宣告通知、客戶指定過（舊版宣告過又拿掉的結果）。</summary>
    private void MarkInTheRegistry(long group)
    {
        SetNotify(group);
        _rig.Db(db =>
        {
            var row = db.Set<Domain.Entities.Dynamic.AppIntegration>().Single(i => i.Code == "fromSrc");
            var items = JsonNode.Parse(row.ItemsJson!)!;
            items["notifyEdited"] = new JsonObject { [Event] = new JsonArray(group) };
            row.ItemsJson = items.ToJsonString();
        });
        Edited().Should().Equal(Event);
    }
}
