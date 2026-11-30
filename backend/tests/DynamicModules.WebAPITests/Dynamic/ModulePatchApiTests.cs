using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>模組設定部分更新（#162，並行存檔設計 MSC-01～05、10、11）：沒送的鍵不改、送 null 清除；守衛與 PUT 同一套。</summary>
[Trait("Category", "Postgres")]
public class ModulePatchApiTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly HttpClient _admin = app.AsUser();

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static Dictionary<string, string> Zh(string s) => new() { ["zh-TW"] = s };

    private Task<HttpResponseMessage> Patch(string key, string json, HttpClient? client = null) =>
        (client ?? _admin).PatchAsync($"{Base}/modules/{key}", Body(json));

    private async Task<JsonElement> ModuleOf(string key) => await GetOkAsync(app, _admin, $"{Base}/modules/{key}");

    /// <summary>MSC 的 msc-a：草稿模組，名稱「設備」、圖示 build、分區「維護」、任務開關 true。</summary>
    private async Task<string> Equipment()
    {
        var key = await CreateModule(_admin);
        (await _admin.PutAsJsonAsync($"{Base}/modules/{key}", new
        {
            name = Zh("設備"), icon = "build", section = Zh("維護"), titleFieldId = long.Parse((await TitleKey(_admin, key))[2..]), tasksEnabled = true,
        })).EnsureSuccessStatusCode();
        return key;
    }

    private sealed record Titled(string Key, long TitleFieldId, long NoFieldId);

    /// <summary>啟用中、有一筆記錄的模組：預設標題欄位加一個「編號」；closed 為 true 時啟用後關閉。</summary>
    private async Task<Titled> WithRecord(bool closed = false)
    {
        var key = await CreateModule(_admin);
        var titleKey = await TitleKey(_admin, key);
        var no = await AddField(_admin, key, "text");
        await Activate(_admin, key);
        (await _admin.PostAsJsonAsync($"{Base}/modules/{key}/records",
            new { values = new Dictionary<string, object> { [titleKey] = "甲號車床", [no.Key] = "EQ-01" } })).EnsureSuccessStatusCode();
        if (closed)
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<Module>().Single(m => m.Key == key).Status = ModuleStatus.Closed;
            db.SaveChanges();
        }
        return new Titled(key, long.Parse(titleKey[2..]), no.Id);
    }

    private int UpdateAudits(string key)
    {
        using var scope = app.Services.CreateScope();
        return scope.ServiceProvider.GetRequiredService<DynamicDbContext>()
            .Set<AuditLogEntry>().Count(a => a.Action == "module.update" && a.TargetId == key);
    }

    private static async Task<string> ErrorOf(HttpResponseMessage res, string errorKey)
    {
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("errors").GetProperty(errorKey)[0].GetString()!;
    }

    private static bool Has(JsonElement module, string property) =>
        module.TryGetProperty(property, out var v) && v.ValueKind != JsonValueKind.Null;

    // MSC-01
    [Fact]
    public async Task Patch_ChangesOnlyTheSentKeys_AndBumpsVersionAndAudit()
    {
        var key = await Equipment();
        var before = await ModuleOf(key);
        var audits = UpdateAudits(key);

        var res = await Patch(key, """{"icon":"settings"}""");

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("version").GetInt32().Should().Be(before.GetProperty("version").GetInt32() + 1);
        var after = await ModuleOf(key);
        after.GetProperty("icon").GetString().Should().Be("settings");
        after.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("設備");
        after.GetProperty("section").GetProperty("zh-TW").GetString().Should().Be("維護");
        after.GetProperty("tasksEnabled").GetBoolean().Should().BeTrue();
        after.GetProperty("titleFieldId").GetInt64().Should().Be(before.GetProperty("titleFieldId").GetInt64());
        UpdateAudits(key).Should().Be(audits + 1);
    }

    [Fact]
    public async Task TwoPatches_OnDifferentKeys_BothStay()
    {
        var key = await Equipment();

        (await Patch(key, """{"icon":"settings"}""")).EnsureSuccessStatusCode();
        (await Patch(key, """{"name":{"zh-TW":"設備主檔"}}""")).EnsureSuccessStatusCode();
        (await Patch(key, """{"section":"生產"}""")).EnsureSuccessStatusCode();
        (await Patch(key, """{"tasksEnabled":false}""")).EnsureSuccessStatusCode();

        var got = await ModuleOf(key);
        got.GetProperty("icon").GetString().Should().Be("settings");
        got.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("設備主檔");
        got.GetProperty("section").GetProperty("zh-TW").GetString().Should().Be("生產", "分區也收字串（只有繁中）");
        got.GetProperty("tasksEnabled").GetBoolean().Should().BeFalse();
    }

    /// <summary>兩個請求同時送（寫入照正式站序列化）：檔案型 SQLite 或 PostgreSQL，多跑幾輪讓先後順序有變化。</summary>
    [Fact]
    public async Task ConcurrentPatches_OnDifferentKeys_BothStay()
    {
        using var own = new TestApp(fileDatabase: true);
        own.Settings["Logging:LogLevel:Default"] = "Warning"; // console 的鎖會把請求排成一列，蓋掉真正的併發
        var admin = own.AsUser();
        var other = own.AsUser();
        var key = await CreateModule(admin);
        (await Patch(key, """{"icon":"build"}""", admin)).EnsureSuccessStatusCode();

        for (var round = 0; round < 10; round++)
        {
            var results = await Task.WhenAll(
                Patch(key, $$"""{"icon":"icon-{{round}}"}""", admin),
                Patch(key, JsonSerializer.Serialize(new { name = Zh($"名稱{round}") }), other));

            foreach (var res in results)
                res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + ServerErrors(own));
            var got = await GetOkAsync(own, admin, $"{Base}/modules/{key}");
            got.GetProperty("icon").GetString().Should().Be($"icon-{round}");
            got.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be($"名稱{round}");
        }
    }

    /// <summary>
    /// 不靠寫入序列化也不互蓋（D-03）：無鎖模式下讓兩個請求都讀完舊值、都走到存檔才放行，
    /// 各自只更新自己那幾欄，兩項都留下。
    /// </summary>
    [PostgresFact]
    public async Task Postgres_InterleavedPatches_BothReadBeforeEitherWrites_BothStay()
    {
        var barrier = new ModuleSaveBarrier(2);
        using var own = new TestApp { WithoutWriteSerialization = true };
        own.Interceptors.Add(barrier);
        var admin = own.AsUser();
        var other = own.AsUser();
        var key = await CreateModule(admin);
        (await Patch(key, """{"icon":"build"}""", admin)).EnsureSuccessStatusCode();
        barrier.Arm();

        var results = await Task.WhenAll(
            Patch(key, """{"icon":"settings"}""", admin),
            Patch(key, """{"name":{"zh-TW":"設備主檔"}}""", other));

        foreach (var res in results)
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync() + ServerErrors(own));
        barrier.Arrived.Should().Be(2, "兩個請求要在任一個寫入前都讀完模組");
        var got = await GetOkAsync(own, admin, $"{Base}/modules/{key}");
        got.GetProperty("icon").GetString().Should().Be("settings");
        got.GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("設備主檔");
    }

    /// <summary>啟用後，要存模組的請求等到齊了才一起寫；等不到（代表請求被排成一列）10 秒後丟例外。</summary>
    private sealed class ModuleSaveBarrier(int parties) : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private volatile bool _armed;
        private int _arrived;

        public int Arrived => _arrived;

        public void Arm() => _armed = true;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            if (_armed && eventData.Context!.ChangeTracker.Entries<Module>().Any(e => e.State == EntityState.Modified))
            {
                if (Interlocked.Increment(ref _arrived) == parties) _all.SetResult();
                await _all.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            }
            return result;
        }
    }

    // MSC-02
    [Fact]
    public async Task Patch_NullClears_ButNameAndTasksEnabledCannotBeNull()
    {
        var key = await Equipment();

        var cleared = await Patch(key, """{"section":null,"icon":null}""");

        cleared.StatusCode.Should().Be(HttpStatusCode.OK, await cleared.Content.ReadAsStringAsync());
        var got = await ModuleOf(key);
        Has(got, "section").Should().BeFalse();
        Has(got, "icon").Should().BeFalse();
        (await ErrorOf(await Patch(key, """{"name":null}"""), "name")).Should().Be("name 的格式不正確");
        (await ErrorOf(await Patch(key, """{"tasksEnabled":null}"""), "tasksEnabled")).Should().Be("tasksEnabled 的格式不正確");
        (await ModuleOf(key)).GetProperty("name").GetProperty("zh-TW").GetString().Should().Be("設備");
    }

    [Theory]
    [InlineData("""{"name":{"en-US":""}}""", "name")]
    [InlineData("""{"name":{"zh_TW":"x"}}""", "name")]
    [InlineData("""{"name":{"en-US":"Only English"}}""", "name")]
    [InlineData("""{"section":{"en-US":"Sales"}}""", "section")]
    [InlineData("""{"titleFieldId":99999999}""", "titleFieldId")]
    public async Task Patch_InvalidValue_400_WithLowercaseKey(string json, string errorKey)
    {
        var key = await Equipment();
        var version = (await ModuleOf(key)).GetProperty("version").GetInt32();

        (await ErrorOf(await Patch(key, json), errorKey)).Should().NotBeEmpty();

        (await ModuleOf(key)).GetProperty("version").GetInt32().Should().Be(version);
    }

    // MSC-03
    [Fact]
    public async Task Patch_UnknownKeyOrNonObject_400_AndEmptyObjectChangesNothing()
    {
        var key = await Equipment();
        var version = (await ModuleOf(key)).GetProperty("version").GetInt32();
        var audits = UpdateAudits(key);

        (await ErrorOf(await Patch(key, """{"icn":"settings"}"""), "icn")).Should().Be("不認得的設定：icn");
        (await ErrorOf(await Patch(key, "[]"), "body")).Should().Be("請求內容必須是物件");
        (await ErrorOf(await Patch(key, """{"icon":"settings","Icon":"x"}"""), "Icon")).Should().Be("不認得的設定：Icon");
        var empty = await Patch(key, "{}");

        empty.StatusCode.Should().Be(HttpStatusCode.OK, await empty.Content.ReadAsStringAsync());
        (await JsonOf(empty)).GetProperty("version").GetInt32().Should().Be(version);
        var got = await ModuleOf(key);
        got.GetProperty("version").GetInt32().Should().Be(version);
        got.GetProperty("icon").GetString().Should().Be("build");
        UpdateAudits(key).Should().Be(audits);
    }

    [Fact]
    public async Task Patch_UnknownModule_404() =>
        (await Patch("nope-nope", """{"icon":"x"}""")).StatusCode.Should().Be(HttpStatusCode.NotFound);

    // MSC-04
    [Fact]
    public async Task Patch_Guards_ActiveNeedsTitle_ClosedKeepsRecordTitles_RenameStillAllowed()
    {
        var active = await WithRecord();
        (await ErrorOf(await Patch(active.Key, """{"titleFieldId":null}"""), "titleFieldId")).Should().Be("啟用中的模組必須有記錄標題欄位");

        var closed = await WithRecord(closed: true);
        var rewrite = await Patch(closed.Key, $$"""{"titleTemplate":"{{{closed.NoFieldId}}}"}""");
        rewrite.StatusCode.Should().Be(HttpStatusCode.Conflict, await rewrite.Content.ReadAsStringAsync());
        (await rewrite.Content.ReadAsStringAsync()).Should().Contain("積木包已關閉");
        var rename = await Patch(closed.Key, """{"name":{"zh-TW":"新名稱"}}""");
        rename.StatusCode.Should().Be(HttpStatusCode.OK, await rename.Content.ReadAsStringAsync());
        (await ModuleOf(closed.Key)).GetProperty("titleFieldId").GetInt64().Should().Be(closed.TitleFieldId);
    }

    [Fact]
    public async Task Patch_TitleTemplate_RewritesRecordTitles_AndClearingRestoresThem()
    {
        var m = await WithRecord();
        async Task<string[]> Titles() => (await GetOkAsync(app, _admin, $"{Base}/modules/{m.Key}/records/light?keyword="))
            .GetProperty("items").EnumerateArray().Select(i => i.GetProperty("title").GetString()!).ToArray();

        (await Patch(m.Key, $$"""{"titleTemplate":"{{{m.NoFieldId}}} {{{m.TitleFieldId}}}"}""")).EnsureSuccessStatusCode();
        (await Titles()).Should().Equal("EQ-01 甲號車床");
        // 只換標題欄位：樣板沒送就沿用目前的，標題照樣板
        (await Patch(m.Key, $$"""{"titleFieldId":{{m.NoFieldId}}}""")).EnsureSuccessStatusCode();
        (await Titles()).Should().Equal("EQ-01 甲號車床");

        (await Patch(m.Key, """{"titleTemplate":null}""")).EnsureSuccessStatusCode();
        (await Titles()).Should().Equal("EQ-01");
    }

    /// <summary>同一個守衛，PATCH 與 PUT 回同樣的狀態碼與訊息（只差錯誤鍵大小寫）。</summary>
    [Theory]
    [InlineData(false, "clearTitle")]
    [InlineData(false, "missingTitle")]
    [InlineData(false, "badTemplate")]
    [InlineData(true, "closedTemplate")]
    [InlineData(true, "closedClearTitle")]
    public async Task PatchAndPut_SameGuard_SameStatusAndMessage(bool closed, string change)
    {
        var m = await WithRecord(closed);
        long? titleFieldId = change is "clearTitle" or "closedClearTitle" ? null : change == "missingTitle" ? 99999999 : m.TitleFieldId;
        var template = change == "badTemplate" ? "{99999999}" : change == "closedTemplate" ? $"{{{m.NoFieldId}}}" : null;
        var patchBody = change is "badTemplate" or "closedTemplate" ? new Dictionary<string, object?> { ["titleTemplate"] = template }
            : new Dictionary<string, object?> { ["titleFieldId"] = titleFieldId };

        var put = await _admin.PutAsJsonAsync($"{Base}/modules/{m.Key}", new { name = Zh("測試模組"), titleFieldId, titleTemplate = template });
        var patch = await Patch(m.Key, JsonSerializer.Serialize(patchBody));

        patch.StatusCode.Should().Be(put.StatusCode, await patch.Content.ReadAsStringAsync());
        put.IsSuccessStatusCode.Should().BeFalse();
        var (p, q) = (await JsonOf(put), await JsonOf(patch));
        if (put.StatusCode == HttpStatusCode.Conflict)
        {
            q.GetProperty("message").GetString().Should().Be(p.GetProperty("message").GetString());
            return;
        }
        var putError = p.GetProperty("errors").EnumerateObject().Single();
        var patchError = q.GetProperty("errors").EnumerateObject().Single();
        patchError.Name.Should().Be(char.ToLowerInvariant(putError.Name[0]) + putError.Name[1..]);
        patchError.Value.ToString().Should().Be(putError.Value.ToString());
    }

    // MSC-05
    [Fact]
    public async Task Patch_WithoutDesignerEdit_403()
    {
        var key = await Equipment();
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege { UserId = "planner01", ProgramCode = "DYN00000", CanRead = true });
            db.SaveForTests();
        }

        (await Patch(key, """{"icon":"x"}""", app.AsUser("planner01"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await Patch(key, "{}", app.AsUser("floor01"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await ModuleOf(key)).GetProperty("icon").GetString().Should().Be("build");
    }

    // MSC-05 步驟 2：共用主檔的設計限系統管理員
    [Fact]
    public async Task Patch_SharedMaster_NeedsSystemAdmin()
    {
        using var rig = new SharedMasterRig();
        await rig.ImportAllAsync();
        await rig.OpenOkAsync("crmx");
        rig.Db(db => { db.Set<UserProgramPrivilege>().Add(new UserProgramPrivilege
        {
            UserId = "planner01", ProgramCode = "DYN00000", CanRead = true, CanAdd = true, CanEdit = true, CanDelete = true
        }); });
        const string partner = "master-bp-partner";
        var before = await JsonOf(await rig.Admin.GetAsync($"{Base}/modules/{partner}"));

        (await Patch(partner, """{"icon":"x"}""", rig.App.AsUser("planner01"))).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await JsonOf(await rig.Admin.GetAsync($"{Base}/modules/{partner}"))).GetProperty("version").GetInt32()
            .Should().Be(before.GetProperty("version").GetInt32());
    }

    // MSC-10
    [Fact]
    public async Task Put_StillReplacesEverything()
    {
        var key = await Equipment();
        var titleId = (await TitleKey(_admin, key))[2..];
        (await Patch(key, $$"""{"titleTemplate":"{{{titleId}}}"}""")).EnsureSuccessStatusCode();

        var put = await _admin.PutAsJsonAsync($"{Base}/modules/{key}", new { name = Zh("設備") });

        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());
        var got = await ModuleOf(key);
        foreach (var cleared in new[] { "icon", "section", "titleTemplate", "titleFieldId" })
            Has(got, cleared).Should().BeFalse(cleared);
        got.GetProperty("tasksEnabled").GetBoolean().Should().BeTrue("PUT 沒帶任務開關代表不改");
    }

    // MSC-11
    [Theory]
    [InlineData("en-US", "Unknown setting: icn")]
    [InlineData("th", "ไม่รู้จักการตั้งค่า: icn")]
    [InlineData("vi", "Không nhận ra cài đặt: icn")]
    public async Task Patch_ErrorMessage_FollowsLocale(string locale, string expected)
    {
        var key = await Equipment();
        var request = new HttpRequestMessage(HttpMethod.Patch, $"{Base}/modules/{key}") { Content = Body("""{"icn":"settings"}""") };
        request.Headers.Add("X-Locale", locale);

        (await ErrorOf(await _admin.SendAsync(request), "icn")).Should().Be(expected)
            .And.Be(MessageText.Get(locale, MessageText.ModulePatchUnknownKey, "icn"));
    }
}
