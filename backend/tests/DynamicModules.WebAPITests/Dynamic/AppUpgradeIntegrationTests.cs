using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using E = DynamicModules.WebAPITests.Dynamic.AppTestPackagesEvents;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 整合的升級（套件更新設計 §9.6.2 整合，pkg1d2：A43–A45、A66、A67）。擁有者 test-shipper 的 toStock 整合連到 test-stock（pb3 設計 TD-02：原本用內建生產積木包的整合）。
/// 做法：匯入舊版擁有者、開啟並啟用（自製套件的整合預設停用），安裝舊版項目；再匯入新版、預覽並套用整合項目
/// （照 IntegrationConversionTests 的 UpgradeOwnerAsync），不讀內建目錄的版號。
/// </summary>
[Trait("Category", "Postgres")]
public partial class AppUpgradeIntegrationTests : IDisposable
{
    private const string Apps = Base + "/apps";
    private const string OldMessage = "舊版的過帳檢查訊息";
    private const string Check = E.ItemCheck, Cancel = E.Undo, Owner = E.Shipper;
    private const string ItemId = $"integration:{E.Integration}";
    private readonly TestApp _app;
    private readonly HttpClient _admin;

    public AppUpgradeIntegrationTests() : this(new TestApp(seedDemoPeople: false)) { }

    private AppUpgradeIntegrationTests(TestApp app)
    {
        _app = app;
        _admin = _app.AsUser();
    }

    public void Dispose() => _app.Dispose();

    private async Task ImportAsync(string json)
    {
        var res = await _admin.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));
        res.StatusCode.Should().BeOneOf([HttpStatusCode.OK, HttpStatusCode.Created], await res.Content.ReadAsStringAsync());
    }

    private async Task OpenAsync(string id)
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/packages/{id}/open", new { groupMap = new Dictionary<string, object>() });
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    /// <summary>
    /// 舊版擁有者：整合內檢查的訊息是舊的（新版改了它）；dropCheck 時舊版沒有那個檢查（新版新增）；dropCancel 時舊版沒有沖銷事件（新版新增）。
    /// </summary>
    private static string OldShipper(bool dropCheck = false, bool dropCancel = false, bool legacyEvent = false) =>
        E.ShipperPackage(version: "1.0.0", checkMessage: OldMessage, dropCheck: dropCheck, dropUndo: dropCancel, legacyEvent: legacyEvent);

    /// <summary>匯入兩個套件（擁有者是舊版），開擁有者並啟用整合；openStock 時夥伴也開（整合安裝舊版項目、Active）。</summary>
    private async Task SetupAsync(string? oldShipper = null, bool openStock = true)
    {
        await ImportAsync(E.StockPackage());
        await ImportAsync(oldShipper ?? OldShipper());
        if (openStock) await OpenAsync(E.Stock);
        await OpenAsync(Owner);
        await SetEnabledAsync(true);
    }

    /// <summary>匯入新版擁有者（升級來源）。</summary>
    private Task ImportNewAsync() => ImportAsync(E.ShipperPackage(version: "1.1.0"));

    private T Db<T>(Func<DynamicDbContext, T> body)
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var result = body(db);
        db.SaveForTests();
        return result;
    }

    private AppIntegration Row() => Db(db =>
    {
        var appId = db.Set<App>().Single(a => a.Key == Owner).Id;
        return db.Set<AppIntegration>().Single(x => x.AppId == appId && x.Code == E.Integration);
    });

    private async Task<JsonElement> PreviewAsync()
    {
        var res = await _admin.PostAsJsonAsync($"{Apps}/{Owner}/upgrade/preview", new { });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private static JsonElement Item(JsonElement preview, string id) =>
        preview.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetString() == id);

    private async Task<JsonElement> ApplyIntegrationAsync()
    {
        var preview = await PreviewAsync();
        var item = Item(preview, ItemId);
        item.GetProperty("applicable").GetBoolean().Should().BeTrue(item.ToString());
        var res = await _admin.PostAsJsonAsync($"{Apps}/{Owner}/upgrade",
            new { token = preview.GetProperty("token").GetString(), items = new[] { ItemId } });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        return await JsonOf(res);
    }

    private string CheckMessage() => Db(db => db.Set<ModuleCheck>().Single(c => c.Key == Check).Definition.Message.Resolve("zh-TW"));

    private async Task SetEnabledAsync(bool enabled) =>
        (await _admin.PutAsJsonAsync($"{Apps}/{Owner}/integrations/{E.Integration}", new { enabled })).StatusCode.Should().Be(HttpStatusCode.OK);

    /// <summary>A43：整合在跑、客戶沒改，新版加一個檢查。套用後檢查建立並登記，調和後仍是 Active（沒有 codeConflict），宣告換成新版。</summary>
    [Fact]
    public async Task ActiveIntegration_NewCheck_IsCreatedAndRegistered_A43()
    {
        await SetupAsync(OldShipper(dropCheck: true));
        Row().Status.Should().Be(IntegrationStatus.Active);
        await ImportNewAsync();

        Item(await PreviewAsync(), ItemId).GetProperty("category").GetString().Should().Be("newOnly");
        await ApplyIntegrationAsync();

        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        IntegrationItems.TryParse(row.ItemsJson)!.Checks.Should().Contain(Check);
        Db(db => db.Set<ModuleCheck>().Single(c => c.Key == Check).Active).Should().BeTrue();
        Db(db => db.Set<App>().Single(a => a.Key == Owner).IntegrationsJson).Should().Contain(Check);
    }

    /// <summary>A44（Q24）：客戶改過整合安裝出來的事件，預覽把整合標 integrationConflict、不能勾。</summary>
    [Fact]
    public async Task CustomerChangedAnInstalledEvent_IsIntegrationConflict_A44()
    {
        await SetupAsync();
        Db(db =>
        {
            var e = db.Set<ModuleEvent>().Single(x => x.Key == E.Post);
            e.Definition = e.Definition with { Trigger = e.Definition.Trigger with { Watch = [-1] } };
            return 0;
        });
        await ImportNewAsync();

        var item = Item(await PreviewAsync(), ItemId);
        item.GetProperty("applicable").GetBoolean().Should().BeFalse();
        item.GetProperty("reason").GetString().Should().Be("integrationConflict");
        item.GetProperty("detail").GetString().Should().StartWith($"itemConflict: 事件 {E.Post}");

        // #100：英文請求的 detail 是英文
        _admin.DefaultRequestHeaders.Add("X-Locale", "en-US");
        Item(await PreviewAsync(), ItemId).GetProperty("detail").GetString()
            .Should().Be($"Event {E.Post} differs from the integration declaration");
    }

    /// <summary>A45：夥伴沒開過（啟用後是 Waiting、沒安裝過），套用只換宣告；之後開啟夥伴照新宣告安裝。</summary>
    [Fact]
    public async Task NeverInstalled_OnlyTheDeclarationChanges_ThenInstallsTheNewOne_A45()
    {
        await SetupAsync(openStock: false);
        Row().Status.Should().Be(IntegrationStatus.Waiting, Row().Reason);
        Row().Installed.Should().BeFalse();
        await ImportNewAsync();

        await ApplyIntegrationAsync();
        Row().Installed.Should().BeFalse();
        Db(db => db.Set<App>().Single(a => a.Key == Owner).IntegrationsJson).Should().NotContain(OldMessage);

        await OpenAsync(E.Stock);
        Row().Status.Should().Be(IntegrationStatus.Active, Row().Reason);
        CheckMessage().Should().NotBe(OldMessage);
    }

    /// <summary>
    /// A66 前兩格（T40）：整合已安裝、目前停用或暫停；新版改了它安裝的檢查並新增一個事件。套用時已改安裝項目、新事件登記，
    /// 恢復後調和通過、整合 Active，沒有 itemConflict、itemMissing。
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InstalledButNotRunning_ItemsAreUpgraded_AndResumeIsActive_A66(bool suspended)
    {
        await SetupAsync(OldShipper(dropCancel: true));
        if (suspended) (await _admin.PostAsJsonAsync($"{Apps}/{E.Stock}/close", new { cascade = false })).StatusCode.Should().Be(HttpStatusCode.OK);
        else await SetEnabledAsync(false);
        Row().Status.Should().Be(suspended ? IntegrationStatus.Suspended : IntegrationStatus.Disabled);
        await ImportNewAsync();

        await ApplyIntegrationAsync();
        CheckMessage().Should().NotBe(OldMessage, "套用時就改了安裝出來的檢查");
        if (!suspended)
        {
            IntegrationItems.TryParse(Row().ItemsJson)!.Events.Should().Contain(Cancel);
            Db(db => db.Set<ModuleEvent>().Single(e => e.Key == Cancel).Active).Should().BeFalse("整合沒在跑，新事件建成停用、不改整合的開關");
        }
        else Db(db => db.Set<ModuleEvent>().Any(e => e.Key == Cancel)).Should().BeFalse("夥伴不在，新事件等恢復時由調和補建");

        if (suspended) (await _admin.PostAsync($"{Apps}/{E.Stock}/reopen", null)).StatusCode.Should().Be(HttpStatusCode.OK);
        else await SetEnabledAsync(true);
        var row = Row();
        row.Status.Should().Be(IntegrationStatus.Active, row.Reason);
        IntegrationItems.TryParse(row.ItemsJson)!.Events.Should().Contain(Cancel);
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == Cancel).Active).Should().BeTrue();
    }

    /// <summary>
    /// 審查 S5：舊版宣告的「倉別」參照的是異動（安裝出來的欄位也是），新版改回參照倉別。客戶沒改過，但新版改了參照對象，
    /// 套用必定 itemConflict；預覽要先用新宣告試走同一份判斷，標 integrationConflict、不能勾。
    /// </summary>
    [Fact]
    public async Task NewDeclarationChangesAnInstalledFieldsTarget_IsIntegrationConflictInThePreview_S5()
    {
        await SetupAsync();
        Db(db =>
        {
            var owner = db.Set<App>().Single(a => a.Key == Owner);
            void Swap(JsonNode decl)
            {
                var field = decl["fields"]!.AsArray().Single(f => (string?)f!["code"] == "stockBin")!;
                field["config"]!["refTarget"]!["key"] = "s-move";
            }
            var list = JsonNode.Parse(owner.IntegrationsJson!)!.AsArray();
            Swap(list.Single(d => (string?)d!["code"] == E.Integration)!);
            owner.IntegrationsJson = list.ToJsonString();
            var baseline = db.Set<AppBaseline>().Single(b => b.AppId == owner.Id);
            var node = JsonNode.Parse(baseline.PackageJson)!;
            Swap(node["integrations"]!.AsArray().Single(d => (string?)d!["code"] == E.Integration)!);
            baseline.PackageJson = node.ToJsonString();
            var items = IntegrationItems.TryParse(db.Set<AppIntegration>().Single(x => x.AppId == owner.Id && x.Code == E.Integration).ItemsJson)!;
            var binId = items.Fields.Single(f => f.Code == "stockBin").FieldId;
            var field = db.Set<Field>().Single(f => f.Id == binId);
            field.Config = field.Config with { RefTarget = field.Config.RefTarget! with { Key = E.Move } };
            return 0;
        });
        await ImportNewAsync();

        var row = Item(await PreviewAsync(), ItemId);
        row.GetProperty("applicable").GetBoolean().Should().BeFalse(row.ToString());
        row.GetProperty("reason").GetString().Should().Be("integrationConflict");
        _admin.DefaultRequestHeaders.Add("X-Locale", "en-US");
        Item(await PreviewAsync(), ItemId).GetProperty("detail").GetString()
            .Should().StartWith("Field ").And.NotContain("欄位");
    }

    /// <summary>
    /// 審查 S7（主控裁決待使用者確認）：舊版多登記一個事件（已安裝、啟用），新版宣告拿掉它。預覽的影響說明列出它；
    /// 套用後它取消登記並停用（不刪），不會和新事件一起觸發。
    /// </summary>
    [Fact]
    public async Task EventDroppedByTheNewDeclaration_IsDeactivated_S7()
    {
        const string Legacy = E.Legacy;
        await SetupAsync(OldShipper(legacyEvent: true));
        IntegrationItems.TryParse(Row().ItemsJson)!.Events.Should().Contain(Legacy);
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == Legacy).Active).Should().BeTrue();
        await ImportNewAsync();

        var impacts = Item(await PreviewAsync(), ItemId).GetProperty("impacts").EnumerateArray().ToList();
        impacts.Should().Contain(i => i.GetProperty("code").GetString() == "integrationItemsRetired" && i.GetProperty("detail").GetString()!.Contains(Legacy));
        await ApplyIntegrationAsync();
        IntegrationItems.TryParse(Row().ItemsJson)!.Events.Should().NotContain(Legacy);
        Db(db => db.Set<ModuleEvent>().Single(e => e.Key == Legacy).Active).Should().BeFalse("宣告拿掉的事件停用、不刪");
    }

    /// <summary>A66 第三格（T51）：夥伴已開，新版宣告引用夥伴還沒有的模組 → integrationUnbound、detail 是夥伴代號、不能勾。</summary>
    [Fact]
    public async Task PartnerLacksAModuleOfTheNewDeclaration_IsIntegrationUnbound_A66()
    {
        await SetupAsync();
        // 夥伴「舊版」：還沒有異動模組（拿掉應用程式的模組成員，新宣告的 with 解析不到）
        Db(db =>
        {
            var stock = db.Set<App>().Single(a => a.Key == E.Stock);
            db.Set<AppModule>().Remove(db.Set<AppModule>().Single(m => m.AppId == stock.Id && m.Code == "s-move"));
            return 0;
        });
        await ImportNewAsync();

        var item = Item(await PreviewAsync(), ItemId);
        item.GetProperty("applicable").GetBoolean().Should().BeFalse();
        item.GetProperty("reason").GetString().Should().Be("integrationUnbound");
        item.GetProperty("detail").GetString().Should().Be(E.Stock);
    }

    /// <summary>
    /// A67（T52）：套用時調和失敗 → 200、warnings 帶失敗，版號、基準、略過紀錄已換成新版。
    /// 造法（設計 A67 表後二選一）：ReconcileAsync 改成 virtual，注入只在套用時丟例外的替身。
    /// 審查 S4：替身丟例外前先寫一筆（整合列的原因），每次調和包在 savepoint 裡，這筆半套的寫入要回滾掉。
    /// </summary>
    [Fact]
    public async Task ReconcileFails_ApplyStillSucceeds_WithAWarning_A67()
    {
        using var app = new TestApp(seedDemoPeople: false) { ExtraServices = s => s.AddScoped<IntegrationReconciler, FailingReconciler>() };
        var test = new AppUpgradeIntegrationTests(app);
        await test.SetupAsync();
        await test.ImportNewAsync();

        FailingReconciler.Armed = true;
        try
        {
            var response = await test.ApplyIntegrationAsync();
            response.GetProperty("warnings").EnumerateArray().Select(w => w.GetString()).Should().Contain(w => w!.Contains("reconcile failed"));
        }
        finally { FailingReconciler.Armed = false; }
        var version = test.Db(db => db.Set<App>().Single(a => a.Key == Owner).PackageVersion);
        version.Should().NotBe("1.0.0", "調和在最後一次 CommitAsync 之後，版號已換新");
        test.Db(db => db.Set<AppBaseline>().Single(b => b.AppId == db.Set<App>().Single(a => a.Key == Owner).Id).PackageJson).Should().NotContain(OldMessage);
        test.Db(db => db.Set<AppIntegration>().Any(r => r.Reason == FailingReconciler.HalfDone)).Should().BeFalse("調和失敗回滾到 savepoint（審查 S4）");
    }

    private sealed class FailingReconciler(
        IAppRepository apps, IModuleRepository modules, IEventRepository events, ICheckRepository checks, ISender sender,
        IUnitOfWork uow, IWorkSavepoints savepoints, ICurrentUser user, IBusinessTime time, RequestLocale requestLocale,
        DynamicModules.Application.Common.Localization.IMessageCatalog messages, IConversionRepository conversions,
        DynamicModules.Application.Dynamic.ConversionService.ConversionLedger ledger, ITraceTotalRepository traceTotals, IServiceProvider services)
        : IntegrationReconciler(apps, modules, events, checks, sender, uow, savepoints, user, time, requestLocale, messages, conversions, ledger, traceTotals, services)
    {
        public static volatile bool Armed;
        public const string HalfDone = "half-done";
        private readonly IAppRepository _apps = apps;
        private readonly IUnitOfWork _uow = uow;

        public override async Task<List<string>> ReconcileAsync(CancellationToken ct, (string AppKey, string Code)? only = null, bool retry = false)
        {
            if (!Armed) return await base.ReconcileAsync(ct, only, retry);
            (await _apps.ListIntegrationsAsync(ct)).First().Reason = HalfDone;
            await _uow.CommitAsync(ct);
            throw new InvalidOperationException("reconcile failed");
        }
    }
}
