using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService.Integrations;
using DynamicModules.Application.Dynamic.ConversionService.Commands.DeleteConversion;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// #241（補 #240）：設計器刪除帶 fulfills 的轉換時的擁有者判定。整合登記優先於目標模組所屬積木包；
/// 舊 id、代號已不在 Conversions 的殘留登記不認領；「開著」看積木包狀態，不看整合狀態。
/// 擁有者與目標模組所屬積木包刻意設成一開一關，讓「走了錯的那條判定」會得到相反的結果。
/// </summary>
public class ConversionDeleteOwnerTests : ConversionTestBase
{
    private const string Key = "own-to";

    private async Task<(Chain C, long ConversionId)> SetupAsync(bool withFulfills = true)
    {
        var c = await BuildChain("own");
        await DefineOk(c, Key);
        var conv = await Db.Context.Set<Conversion>().SingleAsync(x => x.Key == Key);
        if (withFulfills)
            conv.Definition = conv.Definition with { Lines = conv.Definition.Lines! with { FulfillsFieldId = c.LineQty } };
        await Db.Context.SaveChangesAsync();
        return (c, conv.Id);
    }

    private async Task<App> AddAppAsync(string key, AppStatus status, params long[] moduleIds)
    {
        var app = new App
        {
            Key = key, NameI18n = new I18nText([KeyValuePair.Create("zh-TW", key)]), PackageVersion = "1.0.0", FormatVersion = 15,
            Source = "test", Status = status, RowVersion = Guid.NewGuid().ToString(),
            Modules = moduleIds.Select((m, i) => new AppModule { Code = "m" + i, ModuleId = m }).ToList()
        };
        Db.Context.Set<App>().Add(app);
        await Db.Context.SaveChangesAsync();
        return app;
    }

    private async Task AddIntegrationAsync(App owner, IntegrationItems items, string status = IntegrationStatus.Active)
    {
        Db.Context.Set<AppIntegration>().Add(new AppIntegration
        {
            AppId = owner.Id, Code = "link", Enabled = status != IntegrationStatus.Disabled, Installed = true, Status = status, ItemsJson = items.ToJson()
        });
        await Db.Context.SaveChangesAsync();
    }

    private static IntegrationItems Registered(string key, long id) =>
        new([], [], [], [key]) { ConversionIds = new Dictionary<string, long> { [key] = id } };

    private async Task<long> TargetModuleIdAsync(Chain c) => (await Detail(c.Dst)).Id;

    private async Task AssertBlockedAsync()
    {
        var r = await Send(new DeleteConversionRequest(Key));
        r.IsSuccess.Should().BeFalse();
        r.Errors.Should().ContainKey("definition.lines.fulfillsFieldId");
        (await Db.Context.Set<Conversion>().AsNoTracking().CountAsync(x => x.Key == Key)).Should().Be(1);
    }

    private async Task AssertDeletedAsync()
    {
        var r = await Send(new DeleteConversionRequest(Key));
        r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => e.Key)));
        (await Db.Context.Set<Conversion>().AsNoTracking().CountAsync(x => x.Key == Key)).Should().Be(0);
    }

    [Fact]
    public async Task Registered_OwnerOpen_TargetAppClosed_Blocked()   // 登記優先：目標模組所屬積木包已關，整合擁有者開著仍擋
    {
        var (c, id) = await SetupAsync();
        await AddAppAsync("target-app", AppStatus.Closed, await TargetModuleIdAsync(c));
        await AddIntegrationAsync(await AddAppAsync("owner-app", AppStatus.Open), Registered(Key, id));
        await AssertBlockedAsync();
    }

    [Fact]
    public async Task Registered_OwnerClosed_TargetAppOpen_Allowed()   // 登記優先：整合擁有者已關，即使目標模組所屬積木包開著也可刪
    {
        var (c, id) = await SetupAsync();
        await AddAppAsync("target-app", AppStatus.Open, await TargetModuleIdAsync(c));
        await AddIntegrationAsync(await AddAppAsync("owner-app", AppStatus.Closed), Registered(Key, id));
        await AssertDeletedAsync();
    }

    [Fact]
    public async Task Registered_StaleId_NotClaimed_FallsBackToTargetApp()   // 登記的是舊 id（同代號重建）：不認領，看目標積木包（已關）→ 可刪
    {
        var (c, id) = await SetupAsync();
        await AddAppAsync("target-app", AppStatus.Closed, await TargetModuleIdAsync(c));
        await AddIntegrationAsync(await AddAppAsync("owner-app", AppStatus.Open), Registered(Key, id + 1000));
        await AssertDeletedAsync();
    }

    [Fact]
    public async Task Registered_ConversionIdsLeftoverButKeyNotInConversions_NotClaimed()   // ConversionIds 殘留、Conversions 已沒有這個代號：不認領 → 可刪
    {
        var (c, id) = await SetupAsync();
        await AddAppAsync("target-app", AppStatus.Closed, await TargetModuleIdAsync(c));
        var leftover = new IntegrationItems([], [], [], []) { ConversionIds = new Dictionary<string, long> { [Key] = id } };
        await AddIntegrationAsync(await AddAppAsync("owner-app", AppStatus.Open), leftover);
        await AssertDeletedAsync();
    }

    [Theory]
    [InlineData(IntegrationStatus.Suspended)]
    [InlineData(IntegrationStatus.Held)]
    [InlineData(IntegrationStatus.Disabled)]
    public async Task Registered_IntegrationNotActive_AppOpen_StillBlocked(string status)   // 整合停用但積木包開著：照樣擋，不看整合狀態
    {
        var (c, id) = await SetupAsync();
        await AddAppAsync("target-app", AppStatus.Closed, await TargetModuleIdAsync(c));
        await AddIntegrationAsync(await AddAppAsync("owner-app", AppStatus.Open), Registered(Key, id), status);
        await AssertBlockedAsync();
    }

    [Fact]
    public async Task NoFulfills_TargetAppOpen_Allowed()   // 沒有 fulfills：目標積木包開著也照常可刪
    {
        var (c, _) = await SetupAsync(withFulfills: false);
        await AddAppAsync("target-app", AppStatus.Open, await TargetModuleIdAsync(c));
        await AssertDeletedAsync();
    }
}
