using DynamicModules.Application;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.EntityService.Queries.GetEntityLight;
using DynamicModules.Application.Dynamic.EntityService.Queries.ListEntities;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.ApplicationTests.Persistence;
using DynamicModules.Persistence;
using DynamicModules.Persistence.Seed;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>產品 DI（AddApplication、AddPersistenceRepositories）只註冊核心的部門、班別（HRM 設計 §7.1）；不加測試實體時，既有實體清單只有這兩個。</summary>
public class EntityServiceNoProviderTests : IAsyncLifetime
{
    private TestDb _db = null!;
    private ServiceProvider _sp = null!;

    private sealed class FakeUser : ICurrentUser { public string UserId => "admin"; }

    private sealed class FakeTime : IBusinessTime
    {
        public DateTime Now => new(2026, 11, 3, 9, 0, 0);
        public DateOnly Today => DateOnly.FromDateTime(Now);
    }

    public async Task InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        await SeedData.EnsureSeededAsync(_db.Context);
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddPersistenceRepositories();
        TestDb.AddProviderServices(services);
        services.AddScoped(_ => _db.Context);
        services.AddScoped<IWorkSavepoints, EfWorkSavepoints>();
        services.AddSingleton<ICurrentUser, FakeUser>();
        services.AddSingleton<IBusinessTime, FakeTime>();
        _sp = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        await _db.DisposeAsync();
    }

    [Fact]
    public async Task ListEntities_WithNoExternalProvider_HasOnlyCoreTargets()
    {
        _sp.GetRequiredService<ReferenceProviderRegistry>().All.Select(p => p.EntityKey).Should().BeEquivalentTo("department", "workSchedule");

        var r = await _sp.GetRequiredService<IMediator>().Send(new ListEntitiesRequest());

        r.IsSuccess.Should().BeTrue();
        ((System.Collections.IEnumerable)r.Data!).Cast<object>().Should().HaveCount(2);
    }

    [Fact]
    public async Task LightList_OfAnyEntity_IsNotFound_WhenNoProviderIsRegistered()
    {
        var r = await _sp.GetRequiredService<IMediator>().Send(new GetEntityLightRequest("test.entity", null, 1, 20));

        r.IsNotFound.Should().BeTrue();
    }
}
