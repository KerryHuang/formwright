using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 客戶指定的通知群組不會不見、也不會改錯對象（#576、#586 審查必修 5～10）：事件補建照登記還原、清單與寫入同一個歸屬判斷、
/// 過期的畫面不能覆寫、新版拿掉通知後仍管得到、預覽就看得出衝突，而且預覽之後改過要重新預覽。
/// </summary>
public partial class AppUpgradeIntegrationNotifyTests
{
    // ---- 必修 5：歸屬 ----

    public enum Foreign { OtherSource, NotInstalled, NotRegistered, EventGone }

    /// <summary>不是這個整合裝的就不列、也改不到：同代號但來源是別的模組、整合沒安裝、登記裡沒有、事件已刪除。</summary>
    [Theory]
    [InlineData(Foreign.OtherSource)]
    [InlineData(Foreign.NotInstalled)]
    [InlineData(Foreign.NotRegistered)]
    [InlineData(Foreign.EventGone)]
    public async Task EventNotOwnedByTheIntegration_IsNeitherListedNorWritable_576(Foreign how)
    {
        await SetupAsync();
        var token = await NotifyTokenAsync() ?? "t";
        if (how == Foreign.EventGone) await DeleteEventAsync();
        _rig.Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(i => i.Code == "fromSrc");
            if (how == Foreign.OtherSource) db.Set<ModuleEvent>().Single(e => e.Key == Event).SourceModuleId = db.Set<Module>().Single(m => m.Key == "nt-line").Id;
            if (how == Foreign.NotInstalled) (row.Installed, row.Status) = (false, IntegrationStatus.Waiting);
            if (how != Foreign.NotRegistered) return;
            var items = JsonNode.Parse(row.ItemsJson!)!;
            items["events"] = new JsonArray();
            (row.ItemsJson, row.Enabled, row.Status) = (items.ToJsonString(), false, IntegrationStatus.Disabled);
        });
        var before = Row().ItemsJson;

        (await IntegrationOfAsync()).GetProperty("notifyEvents").GetArrayLength().Should().Be(0);
        (await PutNotifyAsync(new { groupIds = new[] { Other }, token })).StatusCode.Should().Be(HttpStatusCode.NotFound);

        if (how != Foreign.EventGone) Notify().Should().Equal(X);
        Row().ItemsJson.Should().Be(before);
    }

    /// <summary>已安裝但沒在運作：停用、夥伴關閉（暫停）、受阻都照樣列出、可以調整，恢復後照新的。</summary>
    [Theory]
    [InlineData(IntegrationStatus.Disabled)]
    [InlineData(IntegrationStatus.Suspended)]
    [InlineData(IntegrationStatus.Blocked)]
    public async Task InstalledButNotRunning_CanStillBeAdjusted_576(string status)
    {
        await SetupAsync();
        if (status == IntegrationStatus.Disabled) await EnableAsync(false);
        else if (status == IntegrationStatus.Suspended) await PartnerAsync(open: false);
        else _rig.Db(db => { var row = db.Set<AppIntegration>().Single(i => i.Code == "fromSrc"); (row.Status, row.Reason) = (IntegrationStatus.Blocked, "itemConflict: x"); });
        Row().Status.Should().Be(status);

        await AdjustAsync(Other);

        if (status == IntegrationStatus.Disabled) await EnableAsync(true);
        else if (status == IntegrationStatus.Suspended) await PartnerAsync(open: true);
        else await RetryAsync();
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        Notify().Should().Equal(Other);
        Chosen().Should().Equal(Other);
    }

    // ---- 必修 6：版本權杖 ----

    public enum Meanwhile { AnotherAdmin, AnotherAdminSameGroups, Designer, Remapped, GroupDeleted, Rebuilt }

    /// <summary>打開畫面之後，通知對象、標記、宣告的對應或事件本身變了：舊畫面送出是 409，什麼都不寫；拿新的權杖才能存。</summary>
    [Theory]
    [InlineData(Meanwhile.AnotherAdmin)]
    [InlineData(Meanwhile.AnotherAdminSameGroups)]
    [InlineData(Meanwhile.Designer)]
    [InlineData(Meanwhile.Remapped)]
    [InlineData(Meanwhile.GroupDeleted)]
    [InlineData(Meanwhile.Rebuilt)]
    public async Task StaleScreen_409_NothingOverwritten_576(Meanwhile what)
    {
        await SetupAsync();
        var (y, other) = (Y, Other);
        if (what == Meanwhile.AnotherAdminSameGroups) await RemapAsync("gx", other);   // 現值 X 不等於目前對應，存一次 X 只會多出標記
        var token = await NotifyTokenAsync();
        switch (what)
        {
            case Meanwhile.AnotherAdmin: await AdjustAsync(y); break;
            case Meanwhile.AnotherAdminSameGroups: await AdjustAsync(X); break;
            case Meanwhile.Designer: SetNotify(y); break;
            case Meanwhile.Remapped: await RemapAsync("gx", y); break;
            case Meanwhile.GroupDeleted: await DeleteGroupAsync(X); break;
            default: await DeleteEventAsync(); await RetryAsync(); break;
        }
        var (notify, items) = (Notify(), Row().ItemsJson);

        var res = await PutNotifyAsync(new { groupIds = new[] { other }, token });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("integrationNotifyStale");
        Notify().Should().BeEquivalentTo(notify);
        Row().ItemsJson.Should().Be(items);
        await AdjustAsync(other);
    }

    /// <summary>不相干的改動不讓畫面過期：重讀、別的群組新增或刪除、停用整合。</summary>
    [Fact]
    public async Task Token_IsStable_AcrossUnrelatedChanges_576()
    {
        await SetupAsync();
        var token = await NotifyTokenAsync();
        token.Should().NotBeNullOrWhiteSpace();

        await DeleteGroupAsync(Other);
        await EnableAsync(false);

        (await NotifyTokenAsync()).Should().Be(token);
    }

    // ---- 必修 7：補建照登記還原 ----

    public enum Path { Retry, DisabledThenRetry, Upgrade, UpgradeWhilePartnerClosed }

    /// <summary>事件被刪後補建：客戶指定的照登記還原、扣掉已刪除的群組，標記留著；結果是空的就維持不通知，不改回宣告的群組。</summary>
    [Theory]
    [MemberData(nameof(Rebuilds))]
    public async Task DeletedEvent_IsRebuilt_WithTheCustomersGroups_586(Path path, string[] picked, string[] deleted, string[] expected)
    {
        await SetupAsync();
        var ids = new Dictionary<string, long> { ["x"] = X, ["y"] = Y, ["other"] = Other };
        await AdjustAsync([.. picked.Select(p => ids[p])]);
        await DeleteEventAsync();
        foreach (var d in deleted) await DeleteGroupAsync(ids[d]);
        Edited().Should().Equal(Event);

        switch (path)
        {
            case Path.Retry: await RetryAsync(); break;
            case Path.DisabledThenRetry: await EnableAsync(false); await EnableAsync(true); await RetryAsync(); break;
            case Path.Upgrade:
                await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));
                await UpgradeOkAsync();
                break;
            default:
                await PartnerAsync(open: false);
                await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));
                var (preview, _) = await PreviewAsync();
                (await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId } }))
                    .StatusCode.Should().Be(HttpStatusCode.OK);
                Edited().Should().Equal(Event);
                await PartnerAsync(open: true);
                await RetryAsync();
                break;
        }

        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        Notify().Should().BeEquivalentTo(expected.Select(e => ids[e]));
        Chosen().Should().BeEquivalentTo(expected.Select(e => ids[e]));
    }

    public static TheoryData<Path, string[], string[], string[]> Rebuilds()
    {
        var data = new TheoryData<Path, string[], string[], string[]>();
        foreach (var path in Enum.GetValues<Path>())
        {
            data.Add(path, [], [], []);
            data.Add(path, ["other"], [], ["other"]);
            data.Add(path, ["other", "x"], ["other"], ["x"]);
            data.Add(path, ["other"], ["other"], []);
        }
        return data;
    }

    /// <summary>沒有標記的補建照宣告裝。</summary>
    [Fact]
    public async Task DeletedEvent_WithoutTheMark_IsRebuiltAsDeclared_586()
    {
        await SetupAsync();
        SetNotify(Other);
        await DeleteEventAsync();

        await RetryAsync();

        Notify().Should().Equal(X);
        Edited().Should().BeEmpty();
    }

    /// <summary>刪群組：登記裡客戶指定的也一起拿掉，之後重用同一個 Id 的群組不會收到通知；標記本身不動，沒有標記的也不補。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeletingAGroup_RemovesItFromTheRecord_WithoutTouchingTheMark_586(bool marked)
    {
        await SetupAsync();
        if (marked) await AdjustAsync(Other, Y);
        var (x, y, gone) = (X, Y, marked ? Other : X);

        await DeleteGroupAsync(gone);

        if (marked) Chosen().Should().Equal(y);
        else Edited().Should().BeEmpty();
        JsonNode.Parse(Row().ItemsJson!)!["notifyGroups"]![Event]!.AsArray().Select(g => g!.GetValue<long>()).Should().Equal(marked ? [x] : Array.Empty<long>());
    }

    // ---- 必修 8：新版拿掉通知的宣告 ----

    /// <param name="name">事件名稱；和舊版相同就是只拿掉通知。</param>
    private static string WithoutNotify(string version, bool withAmend = true, string name = "確認時建作業")
    {
        var job = JsonNode.Parse(JobPackage(version, [], name: name))!;
        var ev = job["integrations"]![0]!["events"]![0]!.AsObject();
        if (withAmend) ev["amend"]!.AsObject().Remove("notify").Should().BeTrue();
        else ev.Remove("amend").Should().BeTrue();
        return job.ToJsonString();
    }

    /// <summary>舊版宣告（有群組、空的、損壞）→ 新版沒有宣告通知：有標記的保留、仍列得出來也改得了，不算衝突；之後加回通知也不覆蓋。</summary>
    [Theory]
    [InlineData("gx", false)]
    [InlineData("", false)]
    [InlineData("gx", true)]
    public async Task DeclarationDropped_MarkedOnesStayAdjustable_586(string declared, bool damaged)
    {
        await SetupWithAsync(declared.Length == 0 ? [] : [declared]);
        await AdjustAsync(Other);
        if (damaged) DamageTheDeclaration();
        await ImportAsync(WithoutNotify("1.1.0"));

        await UpgradeOkAsync();

        Notify().Should().Equal(Other);
        Edited().Should().Equal(Event);
        await AdjustAsync(Y);
        await RetryAsync();
        Notify().Should().Equal(Y);
        await AdjustAsync();
        Edited().Should().Equal(Event);
        (await NotifyTokenAsync()).Should().NotBeNull("清空後仍列得出來");
        await ImportAsync(JobPackage("1.2.0", ["gy"]));
        await UpgradeOkAsync();
        Notify().Should().BeEmpty("原本就沒有宣告，新版加上的不蓋掉客戶的決定");
    }

    /// <summary>
    /// 沒有標記的，新版沒有宣告通知就是不通知、不再列出：舊宣告有沒有、讀不讀得出來都一樣（第三輪必修 3）；
    /// 事件現在是空清單也要換成沒有通知，就算這次只拿掉通知、其他都沒變（第三輪必修 4）：空清單會讓變更歷程提示沒有通知對象。
    /// </summary>
    [Theory]
    [MemberData(nameof(Dropped))]
    public async Task DeclarationDropped_UnmarkedOnesFollowTheNewVersion_586(string declared, string now, bool damaged, bool renamed)
    {
        await SetupWithAsync(declared.Length == 0 ? [] : [declared]);
        if (now == "empty") SetNotify([]);
        if (now == "designer") SetNotify(Other);
        if (damaged) DamageTheDeclaration();
        await ImportAsync(WithoutNotify("1.1.0", name: renamed ? "確認時建作業" : "確認建作業"));

        await UpgradeOkAsync();

        Notify().Should().BeNull();
        Edited().Should().BeEmpty();
        (await NotifyTokenAsync()).Should().BeNull();
    }

    public static TheoryData<string, string, bool, bool> Dropped()
    {
        var data = new TheoryData<string, string, bool, bool>();
        foreach (var declared in new[] { "gx", "" })
            foreach (var now in new[] { "installed", "empty", "designer" })
                foreach (var damaged in new[] { false, true })
                    foreach (var renamed in new[] { false, true })
                        data.Add(declared, now, damaged, renamed);
        return data;
    }

    /// <summary>最後一個通知群組被刪掉而變成空清單的，新版只拿掉通知時一樣換成沒有通知。</summary>
    [Fact]
    public async Task DeclarationDropped_AfterTheLastGroupWasDeleted_LeavesNoEmptyList_586()
    {
        await SetupAsync("idle");
        await RemapAsync("idle", Other);
        SetNotify(Other);
        await DeleteGroupAsync(Other);
        Notify().Should().NotBeNull().And.BeEmpty();
        await ImportAsync(WithoutNotify("1.1.0", name: "確認建作業"));

        await UpgradeOkAsync();

        Notify().Should().BeNull();
    }

    /// <summary>從來沒有宣告過通知、管理員自己在設計器加的收件人，沒有標記：更新時一樣照新版，不通知（第三輪必修 3 的裁決）。</summary>
    [Fact]
    public async Task NeverDeclared_UnmarkedRecipientsAreClearedByTheUpgrade_586()
    {
        await SetupPackageAsync(WithoutNotify("1.0.0", name: "確認建作業"));
        SetNotify(Other);
        await ImportAsync(WithoutNotify("1.1.0"));

        await UpgradeOkAsync();

        Notify().Should().BeNull();
    }

    /// <summary>反過來：舊版沒有宣告通知，新版宣告了空清單，也要寫成空清單。</summary>
    [Fact]
    public async Task DeclaringAnEmptyList_IsWritten_586()
    {
        await SetupWithAsync([]);
        await ImportAsync(WithoutNotify("1.1.0"));
        await UpgradeOkAsync();
        Notify().Should().BeNull();
        await ImportAsync(JobPackage("1.2.0", [], name: "確認時建作業"));

        await UpgradeOkAsync();

        Notify().Should().NotBeNull().And.BeEmpty();
    }

    /// <summary>整個變更調和都拿掉就沒有通知可言：不列；客戶指定的留在登記，之後的版本加回來時還原。</summary>
    [Fact]
    public async Task AmendDroppedThenRestored_TheCustomersGroupsComeBack_586()
    {
        await SetupAsync();
        await AdjustAsync(Other);
        await ImportAsync(WithoutNotify("1.1.0", withAmend: false));
        await UpgradeOkAsync();
        (await NotifyTokenAsync()).Should().BeNull();
        Chosen().Should().Equal(Other);

        await ImportAsync(JobPackage("1.2.0", ["gx"]));
        await UpgradeOkAsync();

        Notify().Should().Equal(Other);
    }

    // ---- 必修 9：預覽就看得出衝突 ----

    /// <summary>新版事件引用這次才新增的欄位、預覽時還解析不到：通知衝突照樣在預覽列為不能勾，不會勾了才 400。沒有衝突的照樣能套。</summary>
    [Theory]
    [InlineData("marked", true)]
    [InlineData("designer", true)]
    [InlineData("deletedEvent", true)]
    [InlineData("untouched", false)]
    public async Task ConflictIsKnownInThePreview_EvenWhenTheEventUsesANewField_586(string how, bool conflict)
    {
        await SetupAsync();
        if (how is "marked" or "deletedEvent") await AdjustAsync(Other);
        if (how == "designer") SetNotify(Other);
        if (how == "deletedEvent") await DeleteEventAsync();
        var next = JsonNode.Parse(JobPackage("1.1.0", ["gy"]))!;
        next["modules"]![0]!["blocks"]![0]!["fields"]!.AsArray().Add(JsonNode.Parse("""{ "code": "extra", "type": "text", "label": { "zh-TW": "新欄位" }, "config": {} }"""));
        next["integrations"]![0]!["events"]![0]!["effects"]![0]!["set"]!.AsArray()
            .Add(JsonNode.Parse($$"""{ "to": "job.extra", "from": { "side": "line", "field": "{{Src}}/line.name" } }"""));
        await ImportAsync(next.ToJsonString());

        if (conflict) { await ConflictAsync(); return; }
        var (preview, item) = await PreviewAsync();
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        var all = new[] { ItemId }.Concat(item.GetProperty("dependsOn").EnumerateArray().Select(d => d.GetString()!)).ToArray();
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token = preview.GetProperty("token").GetString(), items = all });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Notify().Should().Equal(Y);
    }

    // ---- 必修 10：升級權杖 ----

    /// <summary>通知對象改了代號的更新：預覽後自訂、恢復宣告、清空、刪掉事件，套用都是 409 要重新預覽，不是 400。</summary>
    [Theory]
    [InlineData("customize")]
    [InlineData("restore")]
    [InlineData("clear")]
    [InlineData("designer")]
    [InlineData("deleteEvent")]
    public async Task UpgradePreview_IsStale_AfterTheNotifyGroupsChanged_586(string how)
    {
        await SetupAsync();
        if (how is "restore" or "deleteEvent") await AdjustAsync(Other);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));
        var token = (await PreviewAsync()).Preview.GetProperty("token").GetString();
        (await PreviewAsync()).Preview.GetProperty("token").GetString().Should().Be(token);
        switch (how)
        {
            case "customize": await AdjustAsync(Other); break;
            case "restore": await AdjustAsync(X); break;
            case "clear": await AdjustAsync(); break;
            case "designer": SetNotify(Other); break;
            default: await DeleteEventAsync(); break;
        }

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token, items = new[] { ItemId } });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("upgradeStale");
    }

    /// <summary>新版沒有改通知對象：客戶怎麼調整都保留，結果不受影響，預覽不因此過期。刪掉不相干的群組也不過期。</summary>
    [Fact]
    public async Task UpgradePreview_StaysValid_WhenTheNotificationIsNotPartOfTheChange_586()
    {
        await SetupAsync();
        await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));
        var token = (await PreviewAsync()).Preview.GetProperty("token").GetString();
        await AdjustAsync(Y);
        await DeleteGroupAsync(Other);

        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Job}/upgrade", new { token, items = new[] { ItemId } });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Notify().Should().Equal(Y);
    }

    // ---- 必修 11：正常流程不會自己產生壞的登記 ----

    /// <summary>新版拿掉有標記的事件：標記跟著取消登記，登記仍然可信。</summary>
    [Fact]
    public async Task UpgradeDroppingTheEvent_DropsTheMarkToo_586()
    {
        await SetupAsync();
        await AdjustAsync(Other);
        var next = JsonNode.Parse(JobPackage("1.1.0", ["gx"]))!;
        next["integrations"]![0]!["events"] = new JsonArray();
        await ImportAsync(next.ToJsonString());

        await UpgradeOkAsync();

        Edited().Should().BeEmpty();
        await RetryAsync();
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
    }

    // ---- 準備資料 ----

    private async Task DeleteEventAsync() => (await _rig.Admin.DeleteAsync($"{Base}/events/{Event}")).StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary>關閉或重開來源套件：整合跟著暫停、恢復。</summary>
    private async Task PartnerAsync(bool open)
    {
        var res = await _rig.Admin.PostAsJsonAsync($"{SharedMasterRig.Apps}/{Src}/{(open ? "reopen" : "close")}", new { cascade = false });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
    }

    /// <summary>同 <see cref="SetupAsync"/>，但可以宣告「通知、但沒有群組」（空清單）。</summary>
    private async Task SetupWithAsync(string[] notify)
    {
        if (notify.Length > 0) { await SetupAsync(notify); return; }
        await ImportAsync(SrcPackage);
        await ImportAsync(JobPackage("1.0.0", []));
        await _rig.OpenOkAsync(Src, new { groupMap = new Dictionary<string, object>() });
        await _rig.OpenOkAsync(Job, new { groupMap = new Dictionary<string, object> { ["gx"] = new { mode = "map", groupId = X }, ["gy"] = new { mode = "map", groupId = Y }, ["idle"] = new { mode = "map", groupId = Y } } });
        await EnableAsync(true);
        Notify().Should().BeEmpty();
    }

    private void DamageTheDeclaration() => _rig.Db(db =>
    {
        var app = db.Set<App>().Single(a => a.Key == Job);
        var list = JsonNode.Parse(app.IntegrationsJson!)!;
        list[0]!["events"]![0]!["effects"] = new JsonArray();
        app.IntegrationsJson = list.ToJsonString();
    });
}
