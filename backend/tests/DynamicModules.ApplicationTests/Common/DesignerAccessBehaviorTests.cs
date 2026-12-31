using DynamicModules.Application;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.ModuleService.Commands.CreateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.UpdateModule;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModule;
using DynamicModules.ApplicationTests.Persistence;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence;
using DynamicModules.Persistence.Seed;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Common;

public class DesignerAccessBehaviorTests : IAsyncLifetime
{
    private TestDb _db = null!;
    private ServiceProvider _sp = null!;
    private readonly FakeUser _user = new();

    private sealed class FakeUser : ICurrentUser { public string UserId { get; set; } = "admin"; }

    private sealed class FakeTime : IBusinessTime
    {
        public DateTime Now => new(2026, 11, 3, 9, 0, 0);
        public DateOnly Today => DateOnly.FromDateTime(Now);
    }

    public async Task InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        await SeedData.EnsureSeededAsync(_db.Context);
        await TestPermits.RunForTestsAsync(() => DemoPeople.EnsureAsync(_db.Context));
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddPersistenceRepositories();
        TestDb.AddProviderServices(services);
        services.AddScoped(_ => _db.Context);
        services.AddScoped<IWorkSavepoints, EfWorkSavepoints>();
        services.AddSingleton<ICurrentUser>(_user);
        services.AddSingleton<IBusinessTime, FakeTime>();
        _sp = services.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        await _sp.DisposeAsync();
        await _db.DisposeAsync();
    }

    private Task<TRes> Send<TRes>(IRequest<TRes> request) => _sp.GetRequiredService<IMediator>().Send(request);

    private static I18nText Name() => new([KeyValuePair.Create("zh-TW", "訂單")]);

    private async Task GrantDesigner(string groupKey, bool read, bool add, bool edit)
    {
        var group = await _db.Context.Set<PermissionGroup>().SingleAsync(g => g.Key == groupKey);
        _db.Context.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
        {
            GroupId = group.Id, ProgramCode = "DYN00000", CanRead = read, CanAdd = add, CanEdit = edit
        });
        await _db.Context.SaveForTestsAsync();
    }

    [Fact]
    public async Task NonAdminWithoutDesignerRead_Forbidden()
    {
        await Send(new CreateModuleRequest("order", Name(), null, null));
        _user.UserId = "sales01";

        var r = await Send(new GetModuleRequest("order"));

        r.IsForbidden.Should().BeTrue();
        r.Message.Should().Be("沒有權限執行此操作");
    }

    [Fact]
    public async Task GroupGrantedDesignerEdit_Allows()
    {
        await Send(new CreateModuleRequest("order", Name(), null, null));
        await GrantDesigner("sales", read: true, add: false, edit: true);
        _user.UserId = "sales01";

        (await Send(new UpdateModuleRequest("order", Name(), null, null, null))).IsForbidden.Should().BeFalse();
        (await Send(new CreateModuleRequest("other", Name(), null, null))).IsForbidden.Should().BeTrue();
    }

    [Fact]
    public async Task Admin_AllowsAll()
    {
        (await Send(new CreateModuleRequest("order", Name(), null, null))).IsSuccess.Should().BeTrue();
        (await Send(new GetModuleRequest("order"))).IsSuccess.Should().BeTrue();
        (await Send(new UpdateModuleRequest("order", Name(), null, null, null))).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task UnknownUser_Forbidden()
    {
        _user.UserId = "";
        (await Send(new CreateModuleRequest("order", Name(), null, null))).IsForbidden.Should().BeTrue();
    }

    private sealed record NonServiceResultDesignerRequest : IRequest<string>, IDesignerRequest
    {
        public PermissionAction RequiredDesignerAction => PermissionAction.Read;
    }

    [Fact]
    public async Task DesignerRequestWithoutServiceResult_ThrowsInsteadOfPassing()
    {
        var behavior = new DesignerAccessBehavior<NonServiceResultDesignerRequest, string>(
            _sp.GetRequiredService<IDynamicAccessGuard>());

        var act = () => behavior.Handle(new NonServiceResultDesignerRequest(), () => Task.FromResult("leaked"), default);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    /// <summary>
    /// 每一個設計器寫入在拿到寫入鎖之後都會重查資格（#600）：窮舉組件裡所有包交易的設計器請求，新增的自動納入。
    /// 直接呼叫管線裡緊接在交易之後的那一步，模擬「交易外檢查已通過、等鎖期間資格被撤銷」。
    /// </summary>
    [Fact]
    public async Task EveryDesignerWrite_IsRecheckedRightInsideTheTransaction_600()
    {
        var types = typeof(IDesignerRequest).Assembly.GetTypes()
            .Where(t => t is { IsInterface: false, IsAbstract: false } && typeof(IDesignerRequest).IsAssignableFrom(t) && typeof(ITransactionalRequest).IsAssignableFrom(t))
            .ToList();
        types.Count.Should().BeGreaterThan(50);
        _user.UserId = "sales01";   // 沒有設計器權限
        var missed = new List<string>();
        foreach (var t in types)
            if (!await (Task<bool>)typeof(DesignerAccessBehaviorTests).GetMethod(nameof(RecheckDeniesAsync), System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                    .MakeGenericMethod(t).Invoke(this, null)!)
                missed.Add(t.Name);
        missed.Should().BeEmpty();
    }

    private async Task<bool> RecheckDeniesAsync<TReq>() where TReq : IRequest<ServiceResult>
    {
        var behaviors = _sp.GetServices<IPipelineBehavior<TReq, ServiceResult>>().ToList();
        var transaction = behaviors.FindIndex(b => b is TransactionBehavior<TReq, ServiceResult>);
        transaction.Should().BeGreaterThanOrEqualTo(0);
        // 資格判斷只看請求宣告的動作，不需要真的內容
        var request = (TReq)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(TReq));
        var reached = false;
        var result = await behaviors[transaction + 1].Handle(request, () => { reached = true; return Task.FromResult(ServiceResult.Success()); }, default);
        return result.IsForbidden && !reached;
    }
}
