using System.Reflection;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.CheckService;
using DynamicModules.Application.Dynamic.EventService;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using FluentAssertions.Execution;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// 事件階段與檢查階段共用「夥伴是範本的整合」盤點（範本套件設計 §7.5）：同一筆寫入只讀一次整合與應用程式清單，下一筆寫入重新讀。
/// </summary>
[Trait("Category", "Postgres")]
public class TemplatePartnerScanTests : EffectsTestBase
{
    private bool _scopePerRequest = true;
    protected override bool ScopePerRequest => _scopePerRequest;

    private readonly Dictionary<string, int> _reads = [];

    /// <summary>包住真實 repository，只數寫入後階段期間（日誌已標出輸入界線之後）的呼叫。</summary>
    public class CountingProxy : DispatchProxy
    {
        public IAppRepository Inner = null!;
        public Action<string> OnCall = _ => { };

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            OnCall(targetMethod!.Name);
            try { return targetMethod.Invoke(Inner, args); }
            catch (TargetInvocationException e) { throw e.InnerException!; }
        }
    }

    protected override void ConfigureServices(IServiceCollection services)
    {
        var descriptor = services.Single(d => d.ServiceType == typeof(IAppRepository));
        services.Remove(descriptor);
        services.AddScoped<IAppRepository>(sp =>
        {
            var proxy = DispatchProxy.Create<IAppRepository, CountingProxy>();
            var p = (CountingProxy)(object)proxy;
            p.Inner = (IAppRepository)ActivatorUtilities.CreateInstance(sp, descriptor.ImplementationType!);
            var journal = sp.GetRequiredService<IWriteJournal>();
            p.OnCall = name => { if (journal.InputSeqEnd > 0) _reads[name] = _reads.GetValueOrDefault(name) + 1; };
            return proxy;
        });
    }

    /// <summary>T-IM01：夥伴是範本的整合事件執行時會略過，匯入預覽不提示「會觸發自動動作」。</summary>
    [Fact]
    public async Task TIM01_import_preview_ignores_events_whose_partner_is_a_template()
    {
        var s = await BuildLinked("tpi");
        var preview = await Send(new Application.Dynamic.ImportService.Commands.ImportRecords.PreviewImportRequest(
            s.Move, System.Text.Encoding.UTF8.GetBytes($"{K(s.MoveTitle)}\r\na\r\n")));
        preview.IsSuccess.Should().BeTrue(preview.Message);
        ((Application.Dynamic.ImportService.Data.ImportPreviewResponse)preview.Data!).TriggersEvents.Should().BeFalse();
    }

    /// <summary>
    /// 異動模組上掛一個事件（建立異動就建一張單據）與一個檢查（數量合計不得小於 0），兩者都登記在一個已安裝整合底下，
    /// 整合的夥伴是範本。直接寫資料庫造出來（正常匯入進不來）。
    /// </summary>
    private async Task<Stock> BuildLinked(string p)
    {
        var s = await BuildStock(p);
        var where = J($$"""{"all":[{"field":{{s.MoveWhere}},"op":"eq","value":"w1"}]}""");
        (await Send(new CreateEventRequest(Event($"{p}-ev", s.Move, new EventTrigger("create", null, null, null),
            Create("x", s.Doc, null, Const(s.DocMemo, "\"m\"")))))).IsCreated.Should().BeTrue();
        (await Send(new CreateCheckRequest(new CheckInput($"{p}-min", Text("min"), s.Move, true,
            new CheckDefinition([s.MoveItem], "sum", s.MoveQty, where, new CheckAssert("gte", new CheckLimit(0, null, null)), Text("不足"))))))
            .IsCreated.Should().BeTrue();

        var owner = NewApp($"{p}-owner", AppKind.App);
        // 宣告要和登記對得起來，否則整合算損壞（#578）；代號在積木包內的寫法，實際的事件與檢查上面已經建好
        owner.IntegrationsJson = $$$"""
            [{"code":"link","name":{"zh-TW":"串接"},"with":[{"id":"partner","modules":["item"]}],
              "events":[{"code":"{{{p}}}-ev","name":{"zh-TW":"建單"},"active":true,"source":"move","trigger":{"on":"create"},
                "effects":[{"code":"x","kind":"create","target":"doc","set":[{"to":"doc.memo","const":"m"}]}]}],
              "checks":[{"code":"{{{p}}}-min","name":{"zh-TW":"min"},"active":true,"module":"move","groupBy":["move.item"],"function":"sum","field":"move.qty",
                "assert":{"op":"gte","limit":{"const":0}},"message":{"zh-TW":"不足"}}]}]
            """;
        Db.Context.Set<App>().AddRange(owner, NewApp("partner", AppKind.Template));
        await Db.Context.SaveChangesAsync();
        Db.Context.Set<AppIntegration>().Add(new AppIntegration
        {
            AppId = owner.Id, Code = "link", Enabled = true, Installed = true, Status = IntegrationStatus.Active,
            ItemsJson = new IntegrationItems([], [$"{p}-ev"], [$"{p}-min"]).ToJson()
        });
        await Db.Context.SaveChangesAsync();
        return s;
    }

    private static App NewApp(string key, AppKind kind) => new()
    {
        Key = key, Kind = kind, NameI18n = new I18nText([KeyValuePair.Create("zh-TW", key)]), PackageVersion = "1.0.0",
        FormatVersion = 8, Source = "imported", Status = AppStatus.Open, RowVersion = Guid.NewGuid().ToString()
    };

    private async Task<bool> CreateNegativeMove(Stock s)
    {
        var values = new Dictionary<string, JsonElement?>
        {
            [K(s.MoveTitle)] = J("\"t\""), [K(s.MoveItem)] = J("\"A\""), [K(s.MoveQty)] = J("-1"), [K(s.MoveWhere)] = J("\"w1\"")
        };
        return (await Send(new CreateRecordRequest(s.Move, values))).IsSuccess;
    }

    private async Task<int> DocCount(Stock s)
    {
        var moduleId = (await Detail(s.Doc)).Id;
        return await Db.Context.Set<DynamicModules.Domain.Entities.Dynamic.Record>().AsNoTracking().CountAsync(r => r.ModuleId == moduleId);
    }

    [Fact]
    public async Task OneWrite_WithCandidateEventsAndChecks_ScansOnce()
    {
        var s = await BuildLinked("tps");
        _reads.Clear();

        (await CreateNegativeMove(s)).Should().BeTrue("整合的檢查被濾掉");

        (await DocCount(s)).Should().Be(0, "整合的事件被濾掉");
        // 各 2 次：整合入口守衛 1 次，事件階段與檢查階段共用的盤點 1 次
        using var _ = new AssertionScope();
        _reads.GetValueOrDefault(nameof(IAppRepository.ListIntegrationsAsync)).Should().Be(2);
        _reads.GetValueOrDefault(nameof(IAppRepository.ListAsync)).Should().Be(2);
    }

    [Fact]
    public async Task NextWrite_InTheSameScope_ScansAgain()
    {
        _scopePerRequest = false;   // 同一個 scope 連續送請求（Demo 產生器的情況）
        var s = await BuildLinked("tpn");
        var journal = Services.GetRequiredService<IWriteJournal>();
        journal.Clear();
        (await CreateNegativeMove(s)).Should().BeTrue();

        var partner = await Db.Context.Set<App>().SingleAsync(a => a.Key == "partner");
        partner.Kind = AppKind.App;
        await Db.Context.SaveChangesAsync();
        journal.Clear();

        (await CreateNegativeMove(s)).Should().BeFalse("夥伴不再是範本，整合的檢查恢復生效");
    }

    /// <summary>
    /// 共用的應用程式清單只活在寫入後階段（s4p2 修正第四輪）：同一個 scope 寫入觸發盤點快取後，再開一個新的應用程式（不是記錄寫入，不會重設），
    /// 之後的非寫入讀取（結構目錄、schema）要讀到當下的清單，不能沿用那筆寫入的舊清單。
    /// </summary>
    [Fact]
    public async Task AfterWrite_NonWriteReaders_SeeAppsOpenedLater()
    {
        _scopePerRequest = false;
        var s = await BuildLinked("tpl");
        var journal = Services.GetRequiredService<IWriteJournal>();
        journal.Clear();
        (await CreateNegativeMove(s)).Should().BeTrue("寫入後階段載入了夥伴盤點與應用程式清單");

        Db.Context.Set<App>().Add(NewApp("late", AppKind.App));
        await Db.Context.SaveChangesAsync();

        var scan = Services.GetRequiredService<TemplatePartnerScan>();
        (await scan.AppsAsync(CancellationToken.None)).Select(a => a.Key).Should().Contain("late", "寫入後階段以外讀到當下的清單");
        var before = _reads.GetValueOrDefault(nameof(IAppRepository.ListAsync));
        await Services.GetRequiredService<DynamicModules.Application.Dynamic.StructureService.StructureCatalog>().ListAsync(CancellationToken.None);
        _reads.GetValueOrDefault(nameof(IAppRepository.ListAsync)).Should().BeGreaterThan(before, "結構目錄在寫入後階段以外重讀應用程式清單");
    }
}
