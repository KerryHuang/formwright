using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #578：整合登記（ItemsJson）或宣告（IntegrationsJson）損壞。讀取類略過並提示，守衛與權限類明確拒絕，任何一處都不回 500。
/// 這裡只跑代表案例：語法壞掉、清單裡有 null、清單明寫 null、登記被清空、整份宣告不見、宣告少了效果或履約欄位；逐節點的變異在 <c>IntegrationRegistryMutationTests</c>。
/// </summary>
public class CorruptIntegrationRegistrationTests : PartnerEventTestKit
{
    public static readonly TheoryData<string> Damages = new()
        { "items:broken", "items:nullItem", "items:fieldsNull", "items:emptied", "decl:broken", "decl:missing", "decl:noEffects", "decl:noTrace" };

    private void Damage(string kind) => Db(db =>
    {
        var owner = db.Set<App>().Single(a => a.Key == P.X);
        var row = db.Set<AppIntegration>().Single(x => x.AppId == owner.Id && x.Code == P.FromY);
        switch (kind)
        {
            case "items:broken": row.ItemsJson = "{ broken"; break;
            case "items:nullItem": row.ItemsJson = """{ "fields": [ null ], "events": [ null ] }"""; break;
            case "items:fieldsNull": row.ItemsJson = P.Swap(row.ItemsJson, "\"fields\":[", "\"fields\":null,\"was\":["); break;
            case "items:emptied": row.ItemsJson = IntegrationItems.Empty.ToJson(); break;
            case "decl:broken": owner.IntegrationsJson = "[ broken"; break;
            case "decl:nullItem": owner.IntegrationsJson = "[ null ]"; break;
            case "decl:missing": owner.IntegrationsJson = null; break;
            case "decl:empty": owner.IntegrationsJson = "[]"; break;
            case "decl:noEffects": Edit(d => d["events"]![0]!["effects"] = new JsonArray()); break;
            case "decl:noTrace": Edit(d => d["traceTotals"]![0]!.AsObject().Remove("trace").Should().BeTrue()); break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return 0;

        void Edit(Action<JsonNode> change)
        {
            var list = JsonNode.Parse(owner.IntegrationsJson!)!;
            change(list.AsArray().Single(d => d!["code"]!.GetValue<string>() == P.FromY)!);
            owner.IntegrationsJson = list.ToJsonString();
        }
    });

    /// <summary>損壞後狀態碼會變的讀取端點。</summary>
    private static readonly string[] ChangedReads =
    [
        $"/apps/{P.X}/export/warnings 200→409 寫明原因", $"/apps/{P.X}/export 200→409 寫明原因",
        $"/apps/{P.X}/integrations/{P.FromY}/catch-up-candidates?event={P.Make} 200→404 找不到"
    ];

    private static async Task<string> NotServerErrorAsync(HttpResponseMessage res, string what)
    {
        var body = await res.Content.ReadAsStringAsync();
        ((int)res.StatusCode).Should().BeLessThan(500, $"{what}：{body}");
        return body;
    }

    private static async Task<string> RejectedAsync(HttpResponseMessage res, string what)
    {
        var body = await NotServerErrorAsync(res, what);
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, $"{what}：{body}");
        body.Should().Contain("讀不出來", what);
        return body;
    }

    /// <summary>讀取類：清單、單一積木包、事件、記錄、計畫與預檢都讀得出來；積木包頁把那個整合標成被阻擋並寫明原因。</summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task Reads_NeverServerError_AndTellTheAdmin_578(string damage)
    {
        await SetupAsync(withZ: false);
        var req = (await ReqAsync("D-1", (await KindAsync("甲", "建"), 1))).Id;
        (await SetStatusAsync(P.Req, req, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        var job = Rows(P.Job).Single().Id;
        // 整合停用期間核准的：啟用後可以補連動（損壞前真的補得到，損壞後才看得出是被擋下）
        var missed = (await ReqAsync("D-1b", (await KindAsync("甲", "建", "K2"), 1))).Id;
        await SetIntegrationAsync(P.X, P.FromY, false);
        (await SetStatusAsync(P.Req, missed, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        await SetIntegrationAsync(P.X, P.FromY, true);
        Rows(P.Job).Should().ContainSingle();
        (await RecordAsync(missed)).GetProperty("catchUp").GetRawText().Should().Contain(P.Make);

        var urls = new[]
                 {
                     "/apps", $"/apps/{P.X}", $"/apps/{P.Y}", "/apps/packages", $"/apps/packages/{P.X}", $"/events", $"/events/{P.Make}", $"/events?sourceModuleKey={P.Req}",
                     $"/records/{req}", $"/records/{job}", $"/records/{req}/conversions", $"/modules/{P.Job}", $"/modules/{P.Job}/schema",
                     $"/modules/{P.Job}/records/paged", $"/apps/{P.X}/export/warnings", $"/apps/{P.Y}/export/warnings", $"/apps/{P.X}/export", $"/apps/{P.Y}/export",
                     $"/apps/{P.X}/delete-check", $"/apps/{P.Y}/delete-check", $"/apps/{P.X}/integrations/{P.FromY}/catch-up-candidates?event={P.Make}",
                     $"/app-group-maps/{P.X}"
                 };
        foreach (var url in urls)
        {
            var res = await Admin.GetAsync(Base + url);
            var body = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.OK, $"{url}：{body}");
            body.Should().NotContain("讀不出來", url);
        }
        (await (await Admin.GetAsync($"{Base}/apps/{P.X}/integrations/{P.FromY}/catch-up-candidates?event={P.Make}")).Content.ReadAsStringAsync()).Should().Contain("D-1b");
        var facts = Facts(P.Make);
        Damage(damage);

        var changed = new List<string>();
        foreach (var url in urls)
        {
            var res = await Admin.GetAsync(Base + url);
            var body = await NotServerErrorAsync(res, url);
            if (res.StatusCode != HttpStatusCode.OK) changed.Add($"{url} 200→{(int)res.StatusCode} {(body.Contains("讀不出來") ? "寫明原因" : body.Contains("找不到可補連動的自動動作") ? "找不到" : body)}");
        }
        changed.Should().BeEquivalentTo(ChangedReads, "讀取類照常回內容，只有匯出與補連動候選會明確拒絕");
        (await (await Admin.GetAsync($"{Base}/apps")).Content.ReadAsStringAsync()).Should().Contain(P.X).And.Contain(P.Y);

        // 補連動不列、補了也不會建
        (await RecordAsync(missed)).TryGetProperty("catchUp", out var offered).Should().BeFalse($"沒有可補的就不帶這一欄：{offered}");
        var catchUp = await Admin.PostAsJsonAsync($"{Base}/records/{missed}/catch-up", new { @event = P.Make });
        catchUp.IsSuccessStatusCode.Should().BeFalse(await NotServerErrorAsync(catchUp, "catch-up"));
        Rows(P.Job).Select(r => r.Id).Should().Equal(job);
        Facts(P.Make).Should().Be(facts);

        var shown = (await JsonOf(await Admin.GetAsync($"{Apps}/{P.X}"))).GetProperty("integrations").EnumerateArray()
            .Single(i => i.GetProperty("code").GetString() == P.FromY);
        shown.GetProperty("status").GetString().Should().Be(IntegrationStatus.Blocked);
        shown.GetProperty("reason").GetString().Should().Contain("讀不出來");
    }

    /// <summary>入口守衛：會觸發整合的寫入一律擋下，資料不動；和整合無關的模組照常寫。</summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task Guard_RejectsTriggeringWrite_WritesNothing_578(string damage)
    {
        await SetupAsync(withZ: false);
        var kind = await KindAsync("甲", "建");
        var req = (await ReqAsync("D-2", (kind, 1))).Id;
        Damage(damage);

        await RejectedAsync(await SetStatusAsync(P.Req, req, "已核准"), "核准申請單");

        Rows(P.Job).Should().BeEmpty();
        Facts(P.Make).Should().Be(0);
        (await RecordAsync(req)).GetProperty("values").GetProperty(await KeyAsync(P.Req, "status")).ToString()
            .Should().Contain((await OptionAsync(P.Req, "status", "草稿"))[4..]);
        await KindAsync("乙", "買", "照常");
    }

    /// <summary>整合停用之後登記才損壞、或客戶把事件停用：都不能因此放行（分不出會不會漏掉連動）。</summary>
    [Theory]
    [InlineData("items:broken", "event")]
    [InlineData("decl:broken", "event")]
    [InlineData("items:broken", "eventDeleted")]
    [InlineData("decl:broken", "eventDeleted")]
    [InlineData("items:broken", "disabled")]
    [InlineData("decl:broken", "disabled")]
    public async Task Guard_StillRejects_WhenEventOrIntegrationIsOff_578(string damage, string off)
    {
        await SetupAsync(withZ: false);
        var req = (await ReqAsync("D-3", (await KindAsync("甲", "建"), 1))).Id;
        if (off == "disabled") await SetIntegrationAsync(P.X, P.FromY, false);
        else
            Db(db =>
            {
                var ev = db.Set<ModuleEvent>().Single(e => e.Key == P.Make);
                if (off == "event") ev.Active = false;
                else db.Remove(ev);
                return 0;
            });
        Damage(damage);

        await RejectedAsync(await SetStatusAsync(P.Req, req, "已核准"), off);
        Rows(P.Job).Should().BeEmpty();
    }

    /// <summary>整合建立的可手選欄位：登記讀不出來就不給候選（不知道欄位是不是它的）。</summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task LineOptions_Rejected_578(string damage)
    {
        await SetupAsync(withZ: false);
        await ReqAsync("D-4", (await KindAsync("甲", "建"), 1));
        var pick = (await KeyAsync(P.Job, "來源申請明細"))[2..];
        (await Admin.GetAsync($"{Base}/fields/{pick}/line-options")).StatusCode.Should().Be(HttpStatusCode.OK);
        Damage(damage);
        await RejectedAsync(await Admin.GetAsync($"{Base}/fields/{pick}/line-options"), "line-options");
    }

    /// <summary>
    /// 手動動作與排程（審查必修 1）：不經入口守衛，和守衛共用同一道檢查。損壞時不列按鈕、不執行，目標單據、事件事實與履約量都不變；
    /// 排程記下原因，同一輪的其他自動動作照跑。調和把整合標成受阻之後也一樣。
    /// </summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task ManualAndScheduledEvents_NotExecuted_OthersStillRun_578(string damage)
    {
        await SetupAsync(withZ: false);
        var kind = await KindAsync("甲", "建");
        void Trigger(string on) => Db(db =>
        {
            var ev = db.Set<ModuleEvent>().Single(e => e.Key == P.Make);
            ev.Definition = ev.Definition with { Trigger = ev.Definition.Trigger with { On = on, FromStates = [ev.Definition.Trigger.ToState ?? ev.Definition.Trigger.FromStates![0]], ToState = null, At = on == EventTrigger.ScheduleOn ? "00:00" : null } };
            return 0;
        });
        Task<HttpResponseMessage> RunAsync(long id) => Admin.PostAsync($"{Base}/records/{id}/actions/{P.Make}", null);
        async Task<bool> OfferedAsync(long id) => (await RecordAsync(id)).TryGetProperty("actions", out var a) && a.GetRawText().Contains(P.Make);
        string Got() => string.Join("|", Rows(P.ReqLine).Select(r => r.Values.GetRawText()));

        // 改成已核准的單據才能手動執行（核准本身不再觸發）
        Trigger(EventTrigger.ActionOn);
        var (ok, _) = await ReqAsync("D-6", (kind, 1));
        var (req, _) = await ReqAsync("D-7", (kind, 2));
        foreach (var id in new[] { ok, req }) (await SetStatusAsync(P.Req, id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows(P.Job).Should().BeEmpty();
        (await OfferedAsync(ok)).Should().BeTrue();
        var ran = await RunAsync(ok);
        ran.StatusCode.Should().Be(HttpStatusCode.OK, await ran.Content.ReadAsStringAsync());
        var (jobs, facts, got) = (Rows(P.Job).Select(r => r.Id).ToList(), Facts(P.Make), Got());
        jobs.Should().ContainSingle();
        void NothingHappened(string step) =>
            (string.Join(",", Rows(P.Job).Select(r => r.Id)), Facts(P.Make), Got()).Should().Be((string.Join(",", jobs), facts, got), step);

        Damage(damage);
        foreach (var step in new[] { "剛損壞", "調和之後" })
        {
            await RejectedAsync(await RunAsync(req), step);
            (await OfferedAsync(req)).Should().BeFalse(step);
            NothingHappened(step);
            await NotServerErrorAsync(await Admin.PostAsync($"{Apps}/{P.X}/integrations/{P.FromY}/retry", null), "retry");
            Integration(P.FromY).Status.Should().Be(IntegrationStatus.Blocked);
        }

        // 排程：客戶自己的另一個自動動作（同一個來源、同一時間）照跑
        const string mine = "zz-mine";
        Trigger(EventTrigger.ScheduleOn);
        Db(db =>
        {
            var ev = db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == P.Make);
            db.Set<ModuleEvent>().Add(new ModuleEvent
            {
                Key = mine, NameI18n = ev.NameI18n, Active = true, SourceModuleId = ev.SourceModuleId,
                Definition = ev.Definition with { Effects = [ev.Definition.Effects[0] with { Set = [.. ev.Definition.Effects[0].Set!.Skip(1)] }] }
            });
            return 0;
        });
        var runner = SchedulerTestKit.Runner(App, new ManualClock(DateTimeOffset.UtcNow), [App.Services.GetServices<IScheduledJob>().Single(j => j.Key == "event.schedule")]);
        await runner.EnsureJobsAsync(CancellationToken.None);
        await runner.TickAsync(CancellationToken.None);

        var runs = Db(db => db.Set<EventScheduleRun>().AsNoTracking().ToList().ToDictionary(r => r.EventKey));
        (runs[P.Make].Result, runs[P.Make].Processed).Should().Be((EventScheduleRun.FailedResult, 0));
        runs[P.Make].LastError.Should().Contain("讀不出來");
        (Facts(P.Make), Got()).Should().Be((facts, got));
        (runs[mine].Result, runs[mine].Processed, runs[mine].LastError).Should().Be((EventScheduleRun.Succeeded, 2, null));
        Rows(P.Job).Should().HaveCount(jobs.Count + 2);
    }

    /// <summary>建議 3：同一個積木包裡別的整合登記壞了（裝過或從沒裝過），宣告說得出這個欄位不是它的，就不擋。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LineOptions_AnotherIntegrationDamaged_NotBlocked_578(bool installed)
    {
        await SetupAsync();
        var pick = (await KeyAsync(P.Job, "來源申請明細"))[2..];
        Db(db =>
        {
            var other = db.Set<AppIntegration>().Single(x => x.Code == P.ToZ);
            (other.ItemsJson, other.Installed) = ("{ broken", installed);
            return 0;
        });
        var res = await Admin.GetAsync($"{Base}/fields/{pick}/line-options");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
    }

    /// <summary>由整合計算的履約欄位：登記讀不出來時仍不能人工改基準量。</summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task TraceTotalBaseline_StaysLocked_578(string damage)
    {
        await SetupAsync(withZ: false);
        var (req, lines) = await ReqAsync("D-5", (await KindAsync("甲", "建"), 5));
        var got = await KeyAsync(P.ReqLine, "got");
        async Task<HttpResponseMessage> SetGotAsync()
        {
            var rec = await RecordAsync(req);
            var line = rec.GetProperty("details").GetProperty(P.ReqLine).EnumerateArray().Single();
            return await Admin.PutAsJsonAsync($"{Base}/records/{req}", new
            {
                values = new { }, rowVersion = rec.GetProperty("rowVersion").GetString(),
                details = new Dictionary<string, object[]>
                {
                    [P.ReqLine] = [new { id = lines[0], rowVersion = line.GetProperty("rowVersion").GetString(), values = new Dictionary<string, object> { [got] = 3 } }]
                }
            });
        }
        var before = await SetGotAsync();
        before.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await before.Content.ReadAsStringAsync()).Should().Contain("自動計算");
        var untouched = Rows(P.ReqLine).Single().Values.GetRawText();
        Damage(damage);
        var after = await SetGotAsync();
        var body = await NotServerErrorAsync(after, "手填履約量");
        // 登記壞：宣告還讀得出來，知道這次寫入不會觸發事件，由履約鎖擋（400）；宣告壞：分不出會不會觸發，入口守衛先擋（409）
        (after.StatusCode, body.Contains(damage.StartsWith("decl:", StringComparison.Ordinal) ? "讀不出來" : "自動計算")).Should()
            .Be((damage.StartsWith("decl:", StringComparison.Ordinal) ? HttpStatusCode.Conflict : HttpStatusCode.BadRequest, true), body);
        Rows(P.ReqLine).Single().Values.GetRawText().Should().Be(untouched);
    }

    /// <summary>管理操作：關閉、重開、停用、啟用、重試都不回 500，登記原封不動留著，並寫明哪個整合讀不出來。</summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task AdminActions_NeverServerError_KeepRegistration_578(string damage)
    {
        await SetupAsync(withZ: false);
        Damage(damage);
        var (items, decl) = (Integration(P.FromY).ItemsJson, Db(db => db.Set<App>().Single(a => a.Key == P.X).IntegrationsJson));

        foreach (var enabled in new[] { false, true })
        {
            var set = await Admin.PutAsJsonAsync($"{Apps}/{P.X}/integrations/{P.FromY}", new { enabled });
            (await NotServerErrorAsync(set, $"enabled={enabled}")).Should().Contain("讀不出來");
            Integration(P.FromY).Status.Should().Be(IntegrationStatus.Blocked);
        }
        (await NotServerErrorAsync(await Admin.PostAsync($"{Apps}/{P.X}/integrations/{P.FromY}/retry", null), "retry")).Should().Contain("讀不出來");
        // 登記讀不出來時，整合欄位會被當成一般參照：夥伴要連帶關閉，不會默默關掉
        await NotServerErrorAsync(await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/close", new { cascade = false }), "close Y");
        await NotServerErrorAsync(await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/close", new { cascade = true }), "close Y cascade");
        foreach (var app in new[] { P.Y, P.X })
            (await Admin.PostAsync($"{Apps}/{app}/reopen", null)).StatusCode.Should().Be(HttpStatusCode.OK, app);
        (await NotServerErrorAsync(await Admin.DeleteAsync($"{Apps}/{P.X}?purged=0"), "delete X")).Should().NotBeEmpty();

        var row = Integration(P.FromY);
        (row.ItemsJson, Db(db => db.Set<App>().Single(a => a.Key == P.X).IntegrationsJson)).Should().Be((items, decl));
        (row.Installed, row.Status).Should().Be((true, IntegrationStatus.Blocked));
    }

    /// <summary>
    /// 升級：自己的登記讀不出來時預覽寫明不能套用的原因，套用擋下、版本不動；只有宣告讀不出來的可以套用重建（<see cref="DamagedDeclarationRecoveryTests"/>）。
    /// 別的積木包的登記損壞不影響夥伴升級的預覽。
    /// </summary>
    [Theory, MemberData(nameof(Damages))]
    public async Task Upgrade_PreviewExplains_ApplyRejected_578(string damage)
    {
        await SetupAsync(withZ: false);
        // 已開啟的積木包匯入新版回 200，不是 ImportOkAsync 要的 201
        async Task NewVersionAsync(string json)
        {
            var imported = await ImportAsync(json);
            imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        }
        await NewVersionAsync(P.Swap(P.XPackage(toZ: false, version: "1.1.0"), "\"zh-TW\": \"due\"", "\"zh-TW\": \"到期\""));
        await NewVersionAsync(P.Swap(P.YPackage(version: "1.1.0"), "\"zh-TW\": \"note\"", "\"zh-TW\": \"備註\""));
        Damage(damage);

        var res = await Admin.PostAsJsonAsync($"{Apps}/{P.X}/upgrade/preview", new { });
        (await NotServerErrorAsync(res, "preview X")).Should().Contain(damage.StartsWith("decl:", StringComparison.Ordinal) ? "integrationRebuilt" : "讀不出來");
        var preview = await JsonOf(res);
        var rebuildable = damage.StartsWith("decl:", StringComparison.Ordinal);
        preview.GetProperty("canApply").GetBoolean().Should().Be(rebuildable);
        if (!rebuildable)
        {
            var apply = await Admin.PostAsJsonAsync($"{Apps}/{P.X}/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() });
            apply.IsSuccessStatusCode.Should().BeFalse(await NotServerErrorAsync(apply, "apply X"));
            Db(db => db.Set<App>().Single(a => a.Key == P.X).PackageVersion).Should().Be("1.0.0");
        }

        var partner = await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/upgrade/preview", new { });
        await NotServerErrorAsync(partner, "preview Y");
        var y = await JsonOf(partner);
        var applied = await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/upgrade", new { token = y.GetProperty("token").GetString(), items = new[] { "field:req.note" } });
        (await NotServerErrorAsync(applied, "apply Y")).Should().NotBeEmpty();
        applied.StatusCode.Should().Be(HttpStatusCode.OK, "別的積木包的登記損壞不影響這次升級");
        (await FieldsByLabel(Admin, P.Req)).Should().ContainKey("備註");
    }

    /// <summary>範本不能當整合夥伴：有積木包的整合宣告讀不出來，就不能確認沒有人用這個代號，匯入範本要擋下。</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("decl:broken")]
    [InlineData("decl:nullItem")]
    [InlineData("decl:missing")]
    [InlineData("decl:empty")]
    public async Task ImportTemplate_Rejected_WhenDeclarationsUnreadable_578(string? damage)
    {
        await SetupAsync(withZ: false);
        if (damage is not null) Damage(damage);
        var res = await ImportAsync("""
            { "format": "formwright-app", "formatVersion": 17,
              "manifest": { "id": "test-corrupt-template", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "範本" } },
              "groups": [], "modules": [ { "code": "note", "key": "corrupt-note", "name": { "zh-TW": "便條" }, "kind": "standalone", "titleField": "name",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} } ] } ] } ] }
            """);
        var body = await NotServerErrorAsync(res, "匯入範本");
        if (damage is null)
        {
            res.StatusCode.Should().Be(HttpStatusCode.Created, body);
            return;
        }
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("讀不出來");
    }
}
