using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.EventService.Manual;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.WebAPITests.Ops;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesPartnerEvent;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #578：整合的宣告讀不出來時，升級到正常的新版是修復的出口；登記少了代號時的歸屬判斷；匯入收得下的宣告裝好之後照常運作。
/// </summary>
public class DamagedDeclarationRecoveryTests : PartnerEventTestKit
{
    private App Owner() => Db(db => db.Set<App>().AsNoTracking().Single(a => a.Key == P.X));

    private AppIntegrationReading Now(string code) => new(IntegrationRegistry.Read(Owner(), Integration(code)), Integration(code));
    private sealed record AppIntegrationReading(IntegrationReading Read, AppIntegration Row);

    private void DamageDeclaration(string kind) => Db(db =>
    {
        var owner = db.Set<App>().Single(a => a.Key == P.X);
        if (kind is "broken" or "missing") { owner.IntegrationsJson = kind == "broken" ? "[ broken" : null; return 0; }
        var list = JsonNode.Parse(owner.IntegrationsJson!)!;
        var mine = list.AsArray().Single(d => d!["code"]!.GetValue<string>() == P.FromY)!;
        if (kind == "noEffects") mine["events"]![0]!["effects"] = new JsonArray();
        else mine["traceTotals"]![0]!["target"] = $"{P.Y}/req-line";
        owner.IntegrationsJson = list.ToJsonString();
        return 0;
    });

    private async Task<JsonElement> PreviewAsync(string json)
    {
        var imported = await ImportAsync(json);
        imported.StatusCode.Should().Be(HttpStatusCode.OK, await imported.Content.ReadAsStringAsync());
        var res = await Admin.PostAsJsonAsync($"{Apps}/{P.X}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static List<JsonElement> Items(JsonElement preview) => preview.GetProperty("items").EnumerateArray().ToList();
    private static string IdOf(JsonElement item) => item.GetProperty("id").GetString()!;

    private async Task ApplyAsync(JsonElement preview, IEnumerable<string> items)
    {
        var res = await Admin.PostAsJsonAsync($"{Apps}/{P.X}/upgrade", new { token = preview.GetProperty("token").GetString(), items = items.ToArray() });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        Owner().PackageVersion.Should().Be("1.1.0");
    }

    /// <summary>
    /// 宣告不可信、登記還完整：預覽說明會用新版重建、預設勾選，套用後恢復運作，原本的欄位、自動動作與資料沿用；沒壞的整合不受影響。
    /// 調和已經把它標成受阻的也一樣。
    /// </summary>
    [Theory]
    [InlineData("broken", false)]
    [InlineData("broken", true)]
    [InlineData("missing", true)]
    [InlineData("noEffects", true)]
    [InlineData("noTrace", false)]
    public async Task Upgrade_RebuildsUnreadableDeclaration_KeepsWhatWasInstalled_578(string kind, bool blocked)
    {
        await SetupAsync();
        var type = await KindAsync("甲", "建");
        var (first, _) = await ReqAsync("R-1", (type, 1));
        var (second, _) = await ReqAsync("R-2", (type, 2));
        (await SetStatusAsync(P.Req, first, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        var before = (Items: Integration(P.FromY).ItemsJson, Event: Db(db => db.Set<ModuleEvent>().Single(e => e.Key == P.Make).Id), Jobs: Rows(P.Job).Select(r => r.Values.GetRawText()).ToList());
        DamageDeclaration(kind);
        if (blocked)
        {
            await Admin.PostAsync($"{Apps}/{P.X}/integrations/{P.FromY}/retry", null);
            Integration(P.FromY).Status.Should().Be(IntegrationStatus.Blocked);
        }
        (await SetStatusAsync(P.Req, second, "已核准")).StatusCode.Should().Be(HttpStatusCode.Conflict);

        var preview = await PreviewAsync(P.XPackage(version: "1.1.0"));

        preview.GetProperty("canApply").GetBoolean().Should().BeTrue(preview.GetRawText());
        var item = Items(preview).Single(i => IdOf(i) == $"integration:{P.FromY}");
        (item.GetProperty("applicable").GetBoolean(), item.GetProperty("defaultSelected").GetBoolean()).Should().Be((true, true), item.GetRawText());
        item.GetProperty("impacts").EnumerateArray().Select(x => x.GetProperty("code").GetString()).Should().Contain("integrationRebuilt");
        await ApplyAsync(preview, Items(preview).Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean()).Select(IdOf));

        foreach (var code in new[] { P.FromY, P.ToZ })
        {
            var (read, row) = Now(code);
            (read.Damage, row.Status, row.Reason).Should().Be((null, IntegrationStatus.Active, null), code);
        }
        IntegrationRegistry.Items(Integration(P.FromY))!.Fields.Should().BeEquivalentTo(IntegrationItems.TryParse(before.Items)!.Fields);
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == P.Make).Id).Should().Be(before.Event);
        Rows(P.Job).Select(r => r.Values.GetRawText()).Should().Equal(before.Jobs);
        var approved = await SetStatusAsync(P.Req, second, "已核准");
        approved.StatusCode.Should().Be(HttpStatusCode.OK, await approved.Content.ReadAsStringAsync());
        Rows(P.Job).Should().HaveCount(before.Jobs.Count + 1);
    }

    /// <summary>沒勾重建：壞掉的宣告原文照留、照舊擋下，不會被改寫成「沒有宣告」；別的項目照常套用。</summary>
    [Fact]
    public async Task Upgrade_NotSelected_DamagedDeclarationStaysDamaged_578()
    {
        await SetupAsync();
        var req = (await ReqAsync("R-3", (await KindAsync("甲", "建"), 1))).Id;
        DamageDeclaration("noEffects");
        var preview = await PreviewAsync(P.Swap(P.XPackage(version: "1.1.0"), "\"zh-TW\": \"入帳倉\"", "\"zh-TW\": \"入帳倉別\""));
        await ApplyAsync(preview, [$"integration:{P.ToZ}"]);

        Now(P.FromY).Read.Damage.Should().Be(DynamicModules.Application.Common.MessageText.IntegrationDeclarationUnreadable);
        IntegrationRegistry.Damaged(Owner())!.Select(d => d.Code).Should().Equal(P.FromY);
        IntegrationRegistry.Declaration(Owner(), P.ToZ)!.Fields.Single().Label.Resolve("zh-TW").Should().Be("入帳倉別");
        (await SetStatusAsync(P.Req, req, "已核准")).StatusCode.Should().Be(HttpStatusCode.Conflict);
        Rows(P.Job).Should().BeEmpty();
    }

    /// <summary>新版沒有這個整合、或登記也讀不出來（分不出哪些欄位與自動動作是它的）：不能靠升級修，預覽寫明原因、不能套用。</summary>
    [Theory]
    [InlineData("gone")]
    [InlineData("items")]
    [InlineData("misplaced")]
    public async Task Upgrade_CannotRebuild_ExplainsAndBlocks_578(string why)
    {
        await SetupAsync();
        DamageDeclaration("noEffects");
        if (why == "items") Db(db => { db.Set<AppIntegration>().Single(x => x.Code == P.FromY).ItemsJson = "{ broken"; return 0; });
        if (why == "misplaced") Misplace(P.FromY, "reqLine");
        var next = JsonNode.Parse(P.XPackage(version: "1.1.0"))!;
        if (why == "gone") next["integrations"]!.AsArray().RemoveAt(0);

        var preview = await PreviewAsync(next.ToJsonString());

        preview.GetProperty("canApply").GetBoolean().Should().BeFalse();
        preview.GetRawText().Should().Contain("讀不出來");
        (await Admin.PostAsJsonAsync($"{Apps}/{P.X}/upgrade", new { token = preview.GetProperty("token").GetString(), items = Array.Empty<string>() })).IsSuccessStatusCode.Should().BeFalse();
        Owner().PackageVersion.Should().Be("1.0.0");
    }

    /// <summary>登記的欄位 id 換成別的模組裡真的存在的欄位。</summary>
    private void Misplace(string integration, string code) => Db(db =>
    {
        var other = db.Set<Module>().Include(m => m.Blocks).ThenInclude(b => b.Fields).Single(m => m.Key == P.Kind).Blocks.SelectMany(b => b.Fields).First().Id;
        var row = db.Set<AppIntegration>().Single(x => x.Code == integration);
        var items = JsonNode.Parse(row.ItemsJson)!;
        items["fields"]!.AsArray().Single(f => (string)f!["code"]! == code)!["fieldId"] = other;
        row.ItemsJson = items.ToJsonString();
        return 0;
    });

    /// <summary>
    /// 匯入收得下的 201 字檢查訊息（必修 1）：放在還沒安裝的整合上，開啟、讀取、匯出、另一個正常整合的寫入與升級都照常。
    /// </summary>
    [Fact]
    public async Task LongCheckMessage_OnUninstalledIntegration_EverythingWorks_578()
    {
        var check = $$"""
            { "code": "pe-long", "name": { "zh-TW": "長訊息" }, "active": true, "module": "job", "groupBy": ["job.no"], "function": "count", "field": null,
              "where": { "all": [ { "field": "job.note", "op": "isEmpty" } ] }, "assert": { "op": "lte", "limit": { "const": 9 } }, "message": { "zh-TW": "{{new string('長', 201)}}" } }
            """;
        await ImportOkAsync(P.YPackage());
        await ImportOkAsync(P.XPackage(extraChecks: check));
        await OpenAsync(P.Y);
        await OpenAsync(P.X);
        await SetIntegrationAsync(P.X, P.FromY, true);
        Grant(P.Kind, P.Req, P.ReqLine, P.Job, P.Rep);
        Integration(P.ToZ).Installed.Should().BeFalse();
        IntegrationRegistry.Damaged(Owner()).Should().BeNull();

        var type = await KindAsync("甲", "建");
        var (first, _) = await ReqAsync("L-1", (type, 1));
        (await SetStatusAsync(P.Req, first, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows(P.Job).Should().ContainSingle();
        foreach (var url in new[] { $"/apps/{P.X}", $"/apps/{P.X}/export", $"/apps/{P.X}/export/warnings", $"/fields/{(await KeyAsync(P.Job, "來源申請明細"))[2..]}/line-options" })
            (await Admin.GetAsync(Base + url)).StatusCode.Should().Be(HttpStatusCode.OK, url);
        (await (await Admin.GetAsync($"{Apps}/{P.X}")).Content.ReadAsStringAsync()).Should().NotContain("讀不出來");

        var preview = await PreviewAsync(P.XPackage(version: "1.1.0", extraChecks: check));
        preview.GetProperty("canApply").GetBoolean().Should().BeTrue(preview.GetRawText());
        await ApplyAsync(preview, Items(preview).Where(i => i.GetProperty("applicable").GetBoolean()).Select(IdOf));
        (Integration(P.FromY).Status, IntegrationRegistry.Damaged(Owner())).Should().Be((IntegrationStatus.Active, null));
    }

    private void MakeTrigger(string on) => Db(db =>
    {
        var ev = db.Set<ModuleEvent>().Single(e => e.Key == P.Make);
        ev.Definition = ev.Definition with { Trigger = ev.Definition.Trigger with { On = on, FromStates = [ev.Definition.Trigger.ToState ?? ev.Definition.Trigger.FromStates![0]], ToState = null, At = on == EventTrigger.ScheduleOn ? "00:00" : null } };
        return 0;
    });

    private JobRunner Scheduler() =>
        SchedulerTestKit.Runner(App, new ManualClock(DateTimeOffset.UtcNow), [App.Services.GetServices<IScheduledJob>().Single(j => j.Key == "event.schedule")]);

    /// <summary>
    /// 登記剛好少了這個自動動作的代號（必修 6）：宣告讀不出來、或整合受阻時，少了代號不代表它不是整合的，手動、排程與存檔都擋；
    /// 客戶自建的自動動作查得出不是整合的，照跑。
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EventMissingFromRegistration_StillRejected_CustomersOwnStillRuns_578(bool declarationDamaged)
    {
        await SetupAsync(withZ: false);
        var type = await KindAsync("甲", "建");
        var (draft, _) = await ReqAsync("E-0", (type, 1));
        MakeTrigger(EventTrigger.ActionOn);
        var (req, _) = await ReqAsync("E-1", (type, 1));
        (await SetStatusAsync(P.Req, req, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(x => x.Code == P.FromY);
            var items = JsonNode.Parse(row.ItemsJson)!;
            items["events"] = new JsonArray();
            (row.ItemsJson, row.Status, row.Reason) = (items.ToJsonString(), IntegrationStatus.Blocked, "先前受阻");
            var ev = db.Set<ModuleEvent>().AsNoTracking().Single(e => e.Key == P.Make);
            db.Set<ModuleEvent>().Add(new ModuleEvent
            {
                Key = "zz-mine", NameI18n = ev.NameI18n, Active = true, SourceModuleId = ev.SourceModuleId,
                Definition = ev.Definition with { Effects = [ev.Definition.Effects[0] with { Set = [.. ev.Definition.Effects[0].Set!.Skip(1)] }] }
            });
            return 0;
        });
        if (declarationDamaged) DamageDeclaration("broken");

        var manual = await Admin.PostAsync($"{Base}/records/{req}/actions/{P.Make}", null);
        manual.StatusCode.Should().Be(HttpStatusCode.Conflict, await manual.Content.ReadAsStringAsync());
        (Rows(P.Job).Count, Facts(P.Make)).Should().Be((0, 0));
        if (declarationDamaged)
            (await SetStatusAsync(P.Req, draft, "已核准")).StatusCode.Should().Be(HttpStatusCode.Conflict, "存檔入口也不能只看登記");
        var mine = await Admin.PostAsync($"{Base}/records/{req}/actions/zz-mine", null);
        mine.StatusCode.Should().Be(HttpStatusCode.OK, await mine.Content.ReadAsStringAsync());
        Rows(P.Job).Should().ContainSingle();

        MakeTrigger(EventTrigger.ScheduleOn);
        var runner = Scheduler();
        await runner.EnsureJobsAsync(CancellationToken.None);
        await runner.TickAsync(CancellationToken.None);
        var run = Db(db => db.Set<EventScheduleRun>().AsNoTracking().Single(r => r.EventKey == P.Make));
        (run.Result, run.Processed, Facts(P.Make)).Should().Be((EventScheduleRun.FailedResult, 0, 0));
        Rows(P.Job).Should().ContainSingle();
    }

    /// <summary>逐筆執行之前才讀不出來（建議 2）：候選已經選出來，靠交易內再查一次擋下；記錄、事件事實與履約量都不變。</summary>
    [Fact]
    public async Task DamagedBetweenSelectionAndExecution_ScheduleRejectsInsideTheTransaction_578()
    {
        await SetupAsync(withZ: false);
        var type = await KindAsync("甲", "建");
        MakeTrigger(EventTrigger.ActionOn);
        foreach (var no in new[] { "S-1", "S-2" })
            (await SetStatusAsync(P.Req, (await ReqAsync(no, (type, 1))).Id, "已核准")).StatusCode.Should().Be(HttpStatusCode.OK);
        MakeTrigger(EventTrigger.ScheduleOn);
        var before = (Facts(P.Make), string.Join("|", Rows(P.ReqLine).Select(r => r.Values.GetRawText())));
        _beforeEach.Action = () => Db(db => { db.Set<AppIntegration>().Single(x => x.Code == P.FromY).ItemsJson = "{ broken"; return 0; });

        var runner = Scheduler();
        await runner.EnsureJobsAsync(CancellationToken.None);
        await runner.TickAsync(CancellationToken.None);

        _beforeEach.Calls.Should().Be(2, "兩筆都選出來、都走到逐筆執行");
        var run = Db(db => db.Set<EventScheduleRun>().AsNoTracking().Single(r => r.EventKey == P.Make));
        (run.Result, run.Processed, run.Failed).Should().Be((EventScheduleRun.FailedResult, 2, 2));
        run.LastError.Should().Contain("讀不出來");
        Rows(P.Job).Should().BeEmpty();
        (Facts(P.Make), string.Join("|", Rows(P.ReqLine).Select(r => r.Values.GetRawText()))).Should().Be(before);
    }

    private readonly BeforeEach _beforeEach;

    public DamagedDeclarationRecoveryTests() : this(new BeforeEach()) { }

    private DamagedDeclarationRecoveryTests(BeforeEach hook)
        : base(app => app.ExtraServices = s => s.Insert(0, ServiceDescriptor.Singleton<IPipelineBehavior<RunScheduledEventRequest, ServiceResult>>(hook))) => _beforeEach = hook;

    /// <summary>排程逐筆執行的請求送出後、進交易之前跑一次；排在所有管線行為的最外層。</summary>
    private sealed class BeforeEach : IPipelineBehavior<RunScheduledEventRequest, ServiceResult>
    {
        public Action? Action { get; set; }
        public int Calls { get; private set; }

        public Task<ServiceResult> Handle(RunScheduledEventRequest request, RequestHandlerDelegate<ServiceResult> next, CancellationToken ct)
        {
            Calls++;
            Action?.Invoke();
            return next();
        }
    }
}
