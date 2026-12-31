using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #578：整合登記（ItemsJson）或宣告（IntegrationsJson）損壞。讀取類略過並提示，守衛與權限類明確拒絕，任何一處都不回 500。
/// 損壞種類：語法壞掉、清單裡有 null、整份是 null、整份是空字串。
/// </summary>
public class CorruptIntegrationRegistrationTests : PartnerEventTestKit
{
    public static readonly TheoryData<string> Damages = new() { "items:broken", "items:null", "items:nullItem", "items:blank", "decl:broken", "decl:nullItem", "decl:missing" };

    private void Damage(string kind) => Db(db =>
    {
        var owner = db.Set<App>().Single(a => a.Key == P.X);
        var row = db.Set<AppIntegration>().Single(x => x.AppId == owner.Id && x.Code == P.FromY);
        switch (kind)
        {
            case "items:broken": row.ItemsJson = "{ broken"; break;
            case "items:null": row.ItemsJson = "null"; break;
            case "items:nullItem": row.ItemsJson = """{ "fields": [ null ], "events": [ null ] }"""; break;
            case "items:blank": row.ItemsJson = ""; break;
            case "decl:broken": owner.IntegrationsJson = "[ broken"; break;
            case "decl:nullItem": owner.IntegrationsJson = "[ null ]"; break;
            case "decl:missing": owner.IntegrationsJson = null; break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
        return 0;
    });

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
        Damage(damage);

        foreach (var url in new[]
                 {
                     "/apps", $"/apps/{P.X}", $"/apps/{P.Y}", "/apps/packages", $"/apps/packages/{P.X}", $"/events", $"/events/{P.Make}", $"/events?sourceModuleKey={P.Req}",
                     $"/records/{req}", $"/records/{job}", $"/records/{req}/conversions", $"/modules/{P.Job}", $"/modules/{P.Job}/schema",
                     $"/modules/{P.Job}/records/paged", $"/apps/{P.X}/export/warnings", $"/apps/{P.Y}/export/warnings", $"/apps/{P.X}/export", $"/apps/{P.Y}/export",
                     $"/apps/{P.X}/delete-check", $"/apps/{P.Y}/delete-check", $"/apps/{P.X}/integrations/{P.FromY}/catch-up-candidates?event={P.Make}",
                     $"/app-group-maps/{P.X}"
                 })
            await NotServerErrorAsync(await Admin.GetAsync(Base + url), url);

        // 補連動不列、補了也不會建
        (await RecordAsync(req)).TryGetProperty("catchUp", out var offered).Should().BeFalse($"沒有可補的就不帶這一欄：{offered}");
        var catchUp = await Admin.PostAsJsonAsync($"{Base}/records/{req}/catch-up", new { @event = P.Make });
        catchUp.IsSuccessStatusCode.Should().BeFalse(await NotServerErrorAsync(catchUp, "catch-up"));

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

    /// <summary>升級：自己的登記讀不出來時預覽寫明不能套用的原因，套用擋下、版本不動；別的積木包的登記損壞不影響夥伴升級的預覽。</summary>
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
        (await NotServerErrorAsync(res, "preview X")).Should().Contain("讀不出來");
        var preview = await JsonOf(res);
        preview.GetProperty("canApply").GetBoolean().Should().BeFalse();
        var apply = await Admin.PostAsJsonAsync($"{Apps}/{P.X}/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() });
        apply.IsSuccessStatusCode.Should().BeFalse(await NotServerErrorAsync(apply, "apply X"));
        Db(db => db.Set<App>().Single(a => a.Key == P.X).PackageVersion).Should().Be("1.0.0");

        var partner = await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/upgrade/preview", new { });
        await NotServerErrorAsync(partner, "preview Y");
        var y = await JsonOf(partner);
        var applied = await Admin.PostAsJsonAsync($"{Apps}/{P.Y}/upgrade", new { token = y.GetProperty("token").GetString(), items = new[] { "field:req.note" } });
        await NotServerErrorAsync(applied, "apply Y");
    }

    /// <summary>範本不能當整合夥伴：有積木包的整合宣告讀不出來，就不能確認沒有人用這個代號，匯入範本要擋下。</summary>
    [Theory]
    [InlineData("decl:broken")]
    [InlineData("decl:nullItem")]
    public async Task ImportTemplate_Rejected_WhenDeclarationsUnreadable_578(string damage)
    {
        await SetupAsync(withZ: false);
        Damage(damage);
        var res = await ImportAsync("""
            { "format": "formwright-app", "formatVersion": 17,
              "manifest": { "id": "test-corrupt-template", "kind": "template", "version": "1.0.0", "name": { "zh-TW": "範本" } },
              "groups": [], "modules": [ { "code": "note", "key": "corrupt-note", "name": { "zh-TW": "便條" }, "kind": "standalone", "titleField": "name",
                "blocks": [ { "code": "main", "label": { "zh-TW": "基本" }, "fields": [ { "code": "name", "type": "text", "label": { "zh-TW": "名稱" }, "config": {} } ] } ] } ] }
            """);
        var body = await NotServerErrorAsync(res, "匯入範本");
        res.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("讀不出來");
    }
}
