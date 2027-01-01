using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 調整整合的通知群組（#576）與「客戶改過」的標記（#586）：只有這個入口寫標記，刪群組順手清掉的不寫。
/// 有標記的保留現值，新版改了通知對象時當成兩邊都改過；存的值等於宣告目前對應的群組就清標記，空的保留標記。
/// </summary>
public partial class AppUpgradeIntegrationNotifyTests
{
    private const string Integration = $"{SharedMasterRig.Apps}/{Job}/integrations/fromSrc";

    private static string NotifyUrl(string app = Job, string code = "fromSrc", string ev = Event) => $"{SharedMasterRig.Apps}/{app}/integrations/{code}/events/{ev}/notify";

    private Task<HttpResponseMessage> PutNotifyAsync(object body, HttpClient? client = null, string? url = null) =>
        (client ?? _rig.Admin).PutAsJsonAsync(url ?? NotifyUrl(), body);

    private async Task AdjustAsync(params long[] groups)
    {
        var res = await PutNotifyAsync(new { groupIds = groups, token = await NotifyTokenAsync() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        Notify().Should().BeEquivalentTo(groups.Distinct());
    }

    /// <summary>有「客戶改過」標記的事件；順便確認登記仍然可信（標記一定在登記的事件裡，必修 11）。</summary>
    private List<string> Edited()
    {
        IntegrationItems.TryParse(Row().ItemsJson).Should().NotBeNull("正常流程不會產生讀不出來的登記");
        return JsonNode.Parse(Row().ItemsJson!)!["notifyEdited"] is JsonObject marks ? marks.Select(m => m.Key).ToList() : [];
    }

    /// <summary>登記裡客戶指定的群組；沒有標記是 null。</summary>
    private List<long>? Chosen() => JsonNode.Parse(Row().ItemsJson!)!["notifyEdited"]?[Event]?.AsArray().Select(x => x!.GetValue<long>()).ToList();

    /// <summary>詳細頁上這個事件的版本權杖；沒有列出是 null。</summary>
    private async Task<string?> NotifyTokenAsync() => (await IntegrationOfAsync()).GetProperty("notifyEvents").EnumerateArray()
        .Where(e => e.GetProperty("event").GetString() == Event).Select(e => e.TryGetProperty("token", out var t) ? t.GetString() : null).SingleOrDefault();

    private async Task EnableAsync(bool on) => (await _rig.Admin.PutAsJsonAsync(Integration, new { enabled = on })).StatusCode.Should().Be(HttpStatusCode.OK);

    private async Task RetryAsync() => (await _rig.Admin.PostAsync($"{Integration}/retry", null)).StatusCode.Should().Be(HttpStatusCode.OK);

    private async Task<JsonElement> IntegrationOfAsync()
    {
        var res = await _rig.Admin.GetAsync($"{SharedMasterRig.Apps}/{Job}");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + _rig.LastError());
        return (await JsonOf(res)).GetProperty("integrations").EnumerateArray().Single();
    }

    // ---- 標記：保留、清除 ----

    /// <summary>刪群組清空 → 指定新群組：停用再啟用、重試、更新（代號沒變）都還在；空清單也一樣。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Adjusted_SurvivesDisableEnableRetryAndUpgrade_576(bool empty)
    {
        await SetupAsync();
        long[] picked = empty ? [] : [Other];
        await DeleteGroupAsync(X);
        Notify().Should().BeEmpty();
        Edited().Should().BeEmpty("刪群組不算客戶改過");
        await AdjustAsync(picked);

        await EnableAsync(false);
        Notify().Should().Equal(picked);
        await EnableAsync(true);
        Notify().Should().Equal(picked);
        await RetryAsync();
        Notify().Should().Equal(picked);
        await ImportAsync(JobPackage("1.1.0", ["gx"], name: "確認時建作業"));
        await UpgradeOkAsync();

        Notify().Should().Equal(picked);
        Edited().Should().Equal(Event);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
    }

    /// <summary>停用中也能調整，恢復後照新的。</summary>
    [Fact]
    public async Task Adjusted_WhileDisabled_IsKeptAfterEnabling_576()
    {
        await SetupAsync();
        await EnableAsync(false);
        await AdjustAsync(Other, Y);

        await EnableAsync(true);

        Notify().Should().BeEquivalentTo([Other, Y]);
        Edited().Should().Equal(Event);
    }

    /// <summary>
    /// 客戶清空後，當初裝的群組也刪了：光比現值和登記（扣掉已刪除的）都是空的，分不出來；有標記才知道是客戶不要通知，新版改代號不能蓋掉。
    /// </summary>
    [Fact]
    public async Task CustomerCleared_ThenAnotherGroupDeleted_NewCodesDoNotOverwrite_586()
    {
        await SetupAsync();
        await AdjustAsync();
        await DeleteGroupAsync(X);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await ConflictAsync();

        Notify().Should().BeEmpty();
    }

    /// <summary>客戶指定的群組後來刪了：清空的是刪群組，但對象是客戶挑的，新版改代號照樣不蓋。停用再啟用、重試之後標記還在。</summary>
    [Fact]
    public async Task CustomerPicked_ThenThatGroupDeleted_NewCodesDoNotOverwrite_586()
    {
        await SetupAsync();
        await AdjustAsync(Other);
        await DeleteGroupAsync(X);
        await DeleteGroupAsync(Other);
        await EnableAsync(false);
        await EnableAsync(true);
        await RetryAsync();
        await ImportAsync(JobPackage("1.1.0", ["gy"]));

        await ConflictAsync();

        Notify().Should().BeEmpty();
        Edited().Should().Equal(Event);
    }

    /// <summary>改回宣告目前對應的群組：標記清掉，之後新版改代號照套；調整過對應的以現在的對應為準。衝突時這樣存一次就能更新。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackToTheDeclaredGroups_ClearsTheMark_586(bool remapped)
    {
        await SetupAsync();
        if (remapped) await RemapAsync("gx", Y);
        await AdjustAsync(Other);
        Edited().Should().Equal(Event);
        await ImportAsync(JobPackage("1.1.0", ["idle"]));
        await ConflictAsync();

        await AdjustAsync(remapped ? Y : X);

        Edited().Should().BeEmpty();
        await RemapAsync("idle", Other);
        await UpgradeOkAsync();
        Notify().Should().Equal(Other);
    }

    /// <summary>宣告對應的群組已經不在：存空的和「目前對應」一樣是空的，仍然是客戶決定不通知，標記要留著。</summary>
    [Fact]
    public async Task Empty_KeepsTheMark_EvenWhenTheDeclaredMappingIsGone_586()
    {
        await SetupAsync();
        await DeleteGroupAsync(X);

        await AdjustAsync();

        Edited().Should().Equal(Event);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));
        await ConflictAsync();
    }

    /// <summary>舊資料的登記沒有這個鍵：讀成沒改過，仍然可信；調整後補上。</summary>
    [Fact]
    public async Task OldRowsWithoutTheMark_ReadAsNotEdited_586()
    {
        await SetupAsync();
        _rig.Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(i => i.Code == "fromSrc");
            var items = JsonNode.Parse(row.ItemsJson!)!.AsObject();
            items.Remove("notifyEdited").Should().BeTrue();
            items.Remove("notifyGroups").Should().BeTrue();
            row.ItemsJson = items.ToJsonString();
        });
        Edited().Should().BeEmpty();

        await AdjustAsync(Other);

        Edited().Should().Equal(Event);
        await ImportAsync(JobPackage("1.1.0", ["gy"]));
        await ConflictAsync();
    }

    /// <summary>舊版宣告損壞、用新版換掉恢復（#578）：看不出代號有沒有變，客戶改過的值留著，不擋恢復。</summary>
    [Fact]
    public async Task DamagedDeclaration_RebuiltByTheUpgrade_KeepsTheAdjustedValue_586()
    {
        await SetupAsync();
        await AdjustAsync(Other);
        _rig.Db(db =>
        {
            var app = db.Set<App>().Single(a => a.Key == Job);
            var list = JsonNode.Parse(app.IntegrationsJson!)!;
            list[0]!["events"]![0]!["effects"] = new JsonArray();
            app.IntegrationsJson = list.ToJsonString();
        });
        await ImportAsync(JobPackage("1.1.0", ["gx"]));

        await UpgradeOkAsync();

        Notify().Should().Equal(Other);
        Edited().Should().Equal(Event);
    }

    // ---- 讀取 ----

    /// <summary>積木包詳細頁列出有宣告通知的事件與現在的群組；清空後照列、群組是空的。</summary>
    [Fact]
    public async Task Detail_ListsTheNotifyingEvents_576()
    {
        await SetupAsync();
        var row = (await IntegrationOfAsync()).GetProperty("notifyEvents").EnumerateArray().Single();
        row.GetProperty("event").GetString().Should().Be(Event);
        row.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("確認建作業");
        var group = row.GetProperty("groups").EnumerateArray().Single();
        group.GetProperty("id").GetInt64().Should().Be(X);
        group.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be(_rig.Db(db => db.Set<PermissionGroup>().Single(g => g.Key == "planner").NameI18n.Resolve("zh-TW")));

        await AdjustAsync();

        (await IntegrationOfAsync()).GetProperty("notifyEvents").EnumerateArray().Single().GetProperty("groups").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task Detail_EventWithoutADeclaredNotification_IsNotListed_AndCannotBeAdjusted_576()
    {
        var job = JsonNode.Parse(JobPackage("1.0.0", ["gx"]))!;
        job["integrations"]![0]!["events"]![0]!["amend"]!.AsObject().Remove("notify").Should().BeTrue();
        await ImportAsync(SrcPackage);
        await ImportAsync(job.ToJsonString());
        await _rig.OpenOkAsync(Src, new { groupMap = new Dictionary<string, object>() });
        await _rig.OpenOkAsync(Job, new { groupMap = new Dictionary<string, object> { ["gx"] = new { mode = "map", groupId = X }, ["gy"] = new { mode = "skip" }, ["idle"] = new { mode = "skip" } } });
        await EnableAsync(true);

        (await IntegrationOfAsync()).GetProperty("notifyEvents").GetArrayLength().Should().Be(0);
        (await PutNotifyAsync(new { groupIds = new[] { X }, token = "t" })).StatusCode.Should().Be(HttpStatusCode.NotFound);
        Notify().Should().BeNullOrEmpty();
    }

    // ---- 拒絕 ----

    /// <summary>群組不存在、沒帶 groupIds 或 token、寫成 null 都是 400，什麼都不寫：漏帶欄位不能當成清空，也不能略過版本比對。</summary>
    [Theory]
    [InlineData("""{ "groupIds": [ 999999 ], "token": "$" }""", "groupIds")]
    [InlineData("""{ "token": "$" }""", "groupIds")]
    [InlineData("""{ "groupIds": null, "token": "$" }""", "groupIds")]
    [InlineData("""{ "groupIds": "1", "token": "$" }""", null)]
    [InlineData("""{ "groupIds": [] }""", "token")]
    [InlineData("""{ "groupIds": [], "token": null }""", "token")]
    [InlineData("""{ "groupIds": [], "token": " " }""", "token")]
    public async Task InvalidGroups_400_NothingWritten_576(string body, string? key)
    {
        await SetupAsync();
        var before = Row().ItemsJson;

        var res = await _rig.Admin.PutAsync(NotifyUrl(), new StringContent(body.Replace("$", await NotifyTokenAsync()), Encoding.UTF8, "application/json"));

        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, text);
        if (key is not null) text.Should().Contain(key);
        Notify().Should().Equal(X);
        Row().ItemsJson.Should().Be(before);
    }

    /// <summary>有一個群組不存在就整批不寫；重複的只算一次。</summary>
    [Fact]
    public async Task MixedGroups_AreAllOrNothing_AndDuplicatesCollapse_576()
    {
        await SetupAsync();
        (await PutNotifyAsync(new { groupIds = new[] { Other, 999999 }, token = await NotifyTokenAsync() })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        Notify().Should().Equal(X);

        await AdjustAsync(Other, Other, Y);

        Notify().Should().HaveCount(2);
    }

    [Fact]
    public async Task UnknownAppIntegrationOrEvent_404_576()
    {
        await SetupAsync();
        foreach (var url in new[] { NotifyUrl(app: "nope"), NotifyUrl(code: "nope"), NotifyUrl(ev: "nope"), NotifyUrl(app: Src) })
            (await PutNotifyAsync(new { groupIds = new[] { Other }, token = "t" }, url: url)).StatusCode.Should().Be(HttpStatusCode.NotFound, url);
        Notify().Should().Equal(X);
    }

    /// <summary>權限同整合啟停：要系統管理員。只有設計器權限的 403。</summary>
    [Fact]
    public async Task DesignerWithoutSystemAdmin_403_576()
    {
        await SetupAsync();
        _rig.Db(db =>
        {
            db.Set<AppUser>().Add(new AppUser { UserId = "designer-only", DisplayName = "設計者" });
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
                { UserId = "designer-only", ProgramCode = SystemProgramCodes.Designer, CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true });
        });

        (await PutNotifyAsync(new { groupIds = new[] { Other }, token = "t" }, _rig.App.AsUser("designer-only"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        Notify().Should().Equal(X);
    }

    /// <summary>登記或宣告讀不出來：明確拒絕，不猜；詳細頁不列事件。標記指到沒登記的事件也算（必修 11），重試不會把它洗掉。</summary>
    [Theory]
    [InlineData("items")]
    [InlineData("decl")]
    [InlineData("""{ "": [] }""")]
    [InlineData("""{ "nt-other": [] }""")]
    [InlineData("""{ "nt-make": null }""")]
    [InlineData("""{ "nt-make": [ 0 ] }""")]
    [InlineData("""{ "nt-make": [ "1" ] }""")]
    [InlineData("""[ "nt-make" ]""")]
    [InlineData("null")]
    public async Task Damaged_409_AndNotListed_576(string part)
    {
        await SetupAsync();
        _rig.Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(i => i.Code == "fromSrc");
            if (part == "decl") db.Set<App>().Single(a => a.Key == Job).IntegrationsJson = "[ null ]";
            else if (part == "items") row.ItemsJson = "{ broken";
            else
            {
                var items = JsonNode.Parse(row.ItemsJson!)!;
                items["notifyEdited"] = JsonNode.Parse(part);
                row.ItemsJson = items.ToJsonString();
            }
        });

        var res = await PutNotifyAsync(new { groupIds = new[] { Other }, token = "t" });

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("讀不出來");
        Notify().Should().Equal(X);
        (await IntegrationOfAsync()).GetProperty("notifyEvents").GetArrayLength().Should().Be(0);
        if (part is "decl" or "items") return;
        var damaged = Row().ItemsJson;
        await RetryAsync();
        Row().Status.Should().Be(IntegrationStatus.Blocked);
        Row().ItemsJson.Should().Be(damaged);
    }

    /// <summary>稽核記下哪個事件、改之前與之後的群組。</summary>
    [Fact]
    public async Task Adjust_WritesAudit_576()
    {
        await SetupAsync();
        await AdjustAsync(Other);

        var entry = _rig.Db(db => db.Set<AuditLogEntry>().AsNoTracking().Single(a => a.Action == "app.integrationNotify"));

        entry.TargetId.Should().Be($"{Job}:fromSrc");
        var summary = JsonNode.Parse(entry.SummaryJson!)!.ToJsonString();
        summary.Should().Contain($"\"event\":\"{Event}\"").And.Contain($"\"before\":[{X}]").And.Contain($"\"after\":[{Other}]");
    }
}
