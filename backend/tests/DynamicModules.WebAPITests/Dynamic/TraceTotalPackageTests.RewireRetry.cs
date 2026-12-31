using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using P = DynamicModules.WebAPITests.Dynamic.AppTestPackagesTraceTotal;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #574：升級時沒接完的整合，之後重試、啟用或重新開啟要接到新欄位，接不上就維持受阻並說明原因；不能變回啟用卻仍讀已取消登記的舊欄位。
/// 欄位 extra 從 cSource 搬到 dSource（同 <c>TraceTotalPackageTests.Rewire.cs</c>）。
/// </summary>
public partial class TraceTotalPackageTests
{
    private string NewFormula(string code, int times) => $"{{{RegisteredField("dSource", "hand", "extra")}}} * {times}";

    /// <summary>夾具：thrice 被履約來源當合計用，改公式會被設計器規則擋下。</summary>
    private void LockThrice()
    {
        var locked = RegisteredField(Referrer, "hand", "thrice");
        Db(db =>
        {
            db.Set<TraceTotalSource>().Add(new TraceTotalSource
            {
                TargetFieldId = locked, TargetModuleId = 0, AppId = db.Set<App>().Single(a => a.Key == P.Owner).Id, IntegrationCode = "fixture",
                SourceModuleId = 0, TraceFieldId = locked, SumFieldId = locked, StatesMode = TraceTotalSource.NonCancelled, States = [], StateModuleId = 0
            });
            return 0;
        });
    }

    private void UnlockThrice() => Db(db => { db.Set<TraceTotalSource>().RemoveRange(db.Set<TraceTotalSource>().Where(s => s.IntegrationCode == "fixture")); return 0; });

    private async Task<List<string>> RetryAsync(string app, string code) => await WarningsAsync(await _admin.PostAsync($"{Apps}/{app}/integrations/{code}/retry", null));

    private async Task<List<string>> SwitchAsync(string app, string code, bool enabled) =>
        await WarningsAsync(await _admin.PutAsJsonAsync($"{Apps}/{app}/integrations/{code}", new { enabled }));

    private async Task<List<string>> MoveExtraAsync(string version = "1.1.0", string onPartnerClosed = "skip") =>
        await WarningsAsync((await UpgradeAppAsync(P.Partner, FormulaPartner(moved: true, version, onPartnerClosed))).Res);

    private void ShouldFollowTheNewField()
    {
        var row = IntegrationRow(Referrer);
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        (Formula("twice"), Formula("thrice")).Should().Be((NewFormula("twice", 2), NewFormula("thrice", 3)));
        IntegrationItems.TryParse(row.ItemsJson)!.Rewire.Should().BeNull("接完就不再留著");
    }

    /// <summary>失敗後重試：原因還在就維持受阻並說明；排除後重試接到新欄位，記錄跟著重算。</summary>
    [Fact]
    public async Task Retry_AfterRewireFailed_FollowsTheNewField_OrStaysBlocked_574()
    {
        var hand = await OpenFormulaAsync();
        var old = (Formula("twice"), Formula("thrice"));
        LockThrice();
        await MoveExtraAsync();

        await RetryAsync(P.Partner, Referrer);

        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked);
        IntegrationRow(Referrer).Reason.Should().Contain("thrice");
        (Formula("twice"), Formula("thrice")).Should().Be(old, "不留寫一半的");

        UnlockThrice();
        (await RetryAsync(P.Partner, Referrer)).Should().BeEmpty();

        ShouldFollowTheNewField();
        // 新欄位是空的，公式算出來也要是空的，不再是舊欄位的 5 × 2
        JsonDocument.Parse(RecordRow(hand).Values).RootElement.TryGetProperty($"f_{RegisteredField(Referrer, "hand", "twice")}", out var twice).Should().Be(twice.ValueKind != JsonValueKind.Undefined);
        (twice.ValueKind is JsonValueKind.Number ? twice.GetDecimal() : 0).Should().NotBe(10);
    }

    /// <summary>欄位搬到全新、預設停用的整合：引用方先受阻，啟用新整合後重試就接上。</summary>
    [Fact]
    public async Task Retry_AfterTheNewSourceIsEnabled_FollowsTheNewField_574()
    {
        await OpenFormulaAsync(installNewSource: false);
        await MoveExtraAsync();
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked);
        await RetryAsync(P.Partner, Referrer);
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked, "新的來源還沒安裝");
        IntegrationRow(Referrer).Reason.Should().NotBeNullOrEmpty();

        await EnableInAsync(P.Partner, "dSource");
        await RetryAsync(P.Partner, Referrer);

        ShouldFollowTheNewField();
    }

    /// <summary>引用方停用中：升級時新來源還沒裝，之後才啟用引用方。</summary>
    [Fact]
    public async Task Enable_AfterTheSourceMovedWhileDisabled_FollowsTheNewField_574()
    {
        await OpenFormulaAsync(installNewSource: false);
        await SwitchAsync(P.Partner, Referrer, enabled: false);
        await MoveExtraAsync();
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Disabled);
        await EnableInAsync(P.Partner, "dSource");

        await SwitchAsync(P.Partner, Referrer, enabled: true);

        ShouldFollowTheNewField();
    }

    /// <summary>停用中改接失敗：啟用時接著做；還是接不上就受阻並說明原因，之後重試照樣接得上。</summary>
    [Fact]
    public async Task Enable_AfterRewireFailedWhileDisabled_FollowsTheNewField_OrIsBlocked_574()
    {
        await OpenFormulaAsync();
        await SwitchAsync(P.Partner, Referrer, enabled: false);
        LockThrice();
        await MoveExtraAsync();

        (await SwitchAsync(P.Partner, Referrer, enabled: true)).Should().ContainSingle(w => w.Contains("thrice"));
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked);

        UnlockThrice();
        await RetryAsync(P.Partner, Referrer);
        ShouldFollowTheNewField();
    }

    /// <summary>沒接完又升一版（宣告沒再變）：舊對照不能被洗掉。</summary>
    [Fact]
    public async Task UpgradeAgain_WhilePending_KeepsTheOldWiring_574()
    {
        await OpenFormulaAsync();
        LockThrice();
        await MoveExtraAsync();
        await MoveExtraAsync("1.2.0");
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked);

        UnlockThrice();
        await RetryAsync(P.Partner, Referrer);

        ShouldFollowTheNewField();
    }

    /// <summary>客戶改過的公式：補接時一樣保留現值並警告，其他的照換。</summary>
    [Fact]
    public async Task Retry_CustomizedFormulaIsKeptAndWarned_574()
    {
        await OpenFormulaAsync();
        var mine = $"{{{RegisteredField("cSource", "hand", "extra")}}} * 20";
        var id = RegisteredField(Referrer, "hand", "twice");
        Db(db => { var f = db.Set<Field>().Single(x => x.Id == id); f.Config = f.Config with { Formula = mine }; return 0; });
        LockThrice();
        await MoveExtraAsync();
        UnlockThrice();

        (await RetryAsync(P.Partner, Referrer)).Should().ContainSingle(w => w.Contains("twice"));

        Formula("twice").Should().Be(mine);
        Formula("thrice").Should().Be(NewFormula("thrice", 3));
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Active);
    }

    /// <summary>事件：目標模組關閉時改接失敗，重新打開後重試不能判成「定義被改過」。</summary>
    [Fact]
    public async Task Retry_EventWhoseTargetWasClosed_FollowsTheNewField_574()
    {
        await OpenWatchAsync();
        void SetPlan(ModuleStatus status) => Db(db => { db.Set<Module>().Single(m => m.Key == P.Plan).Status = status; return 0; });
        SetPlan(ModuleStatus.Closed);
        await WarningsAsync((await UpgradeAppAsync(P.Partner, WatchedPartner("1.1.0", moved: true))).Res);
        IntegrationRow(Watch).Status.Should().Be(IntegrationStatus.Blocked);
        SetPlan(ModuleStatus.Active);

        await RetryAsync(P.Owner, Watch);

        IntegrationRow(Watch).Status.Should().Be(IntegrationStatus.Active, IntegrationRow(Watch).Reason);
        JsonSerializer.Serialize(WatchEvent().Definition).Should().Contain(RegisteredField("dSource", "hand", "extra").ToString());
    }

    /// <summary>引用方的積木包關閉中：升級時不能改它，重新開啟時接上。</summary>
    [Fact]
    public async Task Reopen_AfterTheSourceMovedWhileTheOwnerWasClosed_FollowsTheNewField_574()
    {
        await OpenWatchAsync();
        await CloseAsync(P.Owner);
        await WarningsAsync((await UpgradeAppAsync(P.Partner, WatchedPartner("1.1.0", moved: true))).Res);

        (await ReopenAsync(P.Owner)).StatusCode.Should().Be(HttpStatusCode.OK);

        IntegrationRow(Watch).Status.Should().Be(IntegrationStatus.Active, IntegrationRow(Watch).Reason);
        JsonSerializer.Serialize(WatchEvent().Definition).Should().Contain(RegisteredField("dSource", "hand", "extra").ToString());
    }

    /// <summary>
    /// 舊版留下的資料：改接失敗時沒有記下待改接，重試會變回啟用、公式卻仍讀舊欄位。分不出是客戶改的還是沒接到，所以不覆寫，
    /// 但要說是哪個整合的哪個欄位；客戶改成別的算式的不算（#598）。
    /// </summary>
    [Theory]
    [InlineData("retry")]
    [InlineData("switch")]
    [InlineData("reopen")]
    public async Task Resume_FailedRewireWithoutARecord_WarnsThatTheFormulaStillReadsTheOldField_598(string path)
    {
        await OpenFormulaAsync();
        LockThrice();
        await MoveExtraAsync();
        UnlockThrice();
        var old = RegisteredField(Referrer, "hand", "twice");
        Db(db =>
        {
            var row = db.Set<AppIntegration>().Single(r => r.Code == Referrer);
            row.ItemsJson = (IntegrationItems.TryParse(row.ItemsJson)! with { Rewire = null }).ToJson();
            var field = db.Set<Field>().Single(x => x.Id == old);
            field.Config = field.Config with { Formula = field.Config.Formula + " + 1" };
            return 0;
        });
        var before = (Formula("twice"), Formula("thrice"));

        List<string> warnings;
        switch (path)
        {
            case "retry": warnings = await RetryAsync(P.Partner, Referrer); break;
            case "switch":
                await SwitchAsync(P.Partner, Referrer, enabled: false);
                (await NoticesAsync(Referrer)).Should().ContainSingle("停用中公式照樣讀舊欄位");
                warnings = await SwitchAsync(P.Partner, Referrer, enabled: true);
                break;
            default:
                // 受阻的重開後仍受阻，要先重試恢復；之後每次恢復都再說一次
                await RetryAsync(P.Partner, Referrer);
                await CloseAsync(P.Partner);
                warnings = await WarningsAsync(await ReopenAsync(P.Partner));
                break;
        }

        warnings.Should().ContainSingle(w => w.Contains("公式引用方") && w.Contains("thrice")).And.NotContain(w => w.Contains("twice"));
        (Formula("twice"), Formula("thrice")).Should().Be(before, "不覆寫");
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Active);

        // 離開之後再看詳細頁還在（審查必修 10）；管理員把公式改接好就不再提示
        (await NoticesAsync(Referrer)).Should().ContainSingle(w => w.Contains("thrice"));
        (await NoticesAsync("cSource")).Should().BeEmpty();
        var thrice = RegisteredField(Referrer, "hand", "thrice");
        Db(db => { var f = db.Set<Field>().Single(x => x.Id == thrice); f.Config = f.Config with { Formula = NewFormulaOf(db, 3) }; return 0; });
        (await NoticesAsync(Referrer)).Should().BeEmpty();
    }

    private static string NewFormulaOf(DynamicModules.Domain.Data.DynamicDbContext db, int times) =>
        $"{{{IntegrationItems.TryParse(db.Set<AppIntegration>().Single(r => r.Code == "dSource").ItemsJson)!.Fields.Single(f => f.Code == "extra").FieldId}}} * {times}";

    private async Task<List<string>> NoticesAsync(string code) =>
        (await JsonOf(await _admin.GetAsync($"{Apps}/{P.Partner}"))).GetProperty("integrations").EnumerateArray().Single(i => i.GetProperty("code").GetString() == code)
            is var shown && shown.TryGetProperty("notices", out var notices) ? notices.EnumerateArray().Select(n => n.GetString()!).ToList() : [];

    /// <summary>夥伴關閉時改成擋住來源的整合（block）：改接失敗後夥伴關閉，重試、停用再啟用、夥伴重開都不能略過待改接直接恢復。</summary>
    [Fact]
    public async Task HeldIntegration_WithAPendingRewire_StaysBlocked_UntilItIsRewired_574()
    {
        await OpenWatchAsync(onPartnerClosed: "block");
        void SetPlan(ModuleStatus status) => Db(db => { db.Set<Module>().Single(m => m.Key == P.Plan).Status = status; return 0; });
        void ShouldStayBlocked(string step)
        {
            var row = IntegrationRow(Watch);
            row.Status.Should().Be(IntegrationStatus.Blocked, step);
            row.Reason.Should().Contain(WatchPost, step);
            IntegrationItems.TryParse(row.ItemsJson)!.Rewire.Should().NotBeNull(step);
            WatchEvent().Active.Should().BeFalse(step);
        }
        SetPlan(ModuleStatus.Closed);
        await WarningsAsync((await UpgradeAppAsync(P.Partner, WatchedPartner("1.1.0", moved: true))).Res);
        ShouldStayBlocked("改接失敗");

        await CloseAsync(P.Partner);
        await RetryAsync(P.Owner, Watch);
        ShouldStayBlocked("夥伴關閉後重試");
        await SwitchAsync(P.Owner, Watch, enabled: false);
        (await SwitchAsync(P.Owner, Watch, enabled: true)).Should().ContainSingle(w => w.Contains(WatchPost));
        ShouldStayBlocked("停用再啟用");
        (await ReopenAsync(P.Partner)).StatusCode.Should().Be(HttpStatusCode.OK);
        ShouldStayBlocked("夥伴重開");

        SetPlan(ModuleStatus.Active);
        await RetryAsync(P.Owner, Watch);
        IntegrationRow(Watch).Status.Should().Be(IntegrationStatus.Active, IntegrationRow(Watch).Reason);
        WatchEvent().Active.Should().BeTrue();
        JsonSerializer.Serialize(WatchEvent().Definition).Should().Contain(RegisteredField("dSource", "hand", "extra").ToString());
    }

    /// <summary>夥伴關閉中就接得上：接完才恢復成等夥伴（Held），不留待改接。</summary>
    [Fact]
    public async Task HeldIntegration_WhoseRewireSucceeds_IsHeldWithTheNewField_574()
    {
        await OpenFormulaAsync(onPartnerClosed: "block");
        LockThrice();
        await MoveExtraAsync(onPartnerClosed: "block");
        await CloseAsync(P.Owner);
        await RetryAsync(P.Partner, Referrer);
        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Blocked);
        IntegrationRow(Referrer).Reason.Should().Contain("thrice");
        UnlockThrice();

        await RetryAsync(P.Partner, Referrer);

        IntegrationRow(Referrer).Status.Should().Be(IntegrationStatus.Held, IntegrationRow(Referrer).Reason);
        (Formula("twice"), Formula("thrice")).Should().Be((NewFormula("twice", 2), NewFormula("thrice", 3)));
        IntegrationItems.TryParse(IntegrationRow(Referrer).ItemsJson)!.Rewire.Should().BeNull();
        (await ReopenAsync(P.Owner)).StatusCode.Should().Be(HttpStatusCode.OK);
        ShouldFollowTheNewField();
    }
}
