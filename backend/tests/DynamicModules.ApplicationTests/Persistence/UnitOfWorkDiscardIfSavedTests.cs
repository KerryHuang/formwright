using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 存好檔才放掉追蹤（pf1 §8 熱點 3）：沒有未存的修改時清掉追蹤；有未存的修改（新增或就地修改）就不動、不丟資料，之後照常存得進去。
/// </summary>
[Trait("Category", "Postgres")]
public class UnitOfWorkDiscardIfSavedTests : IAsyncLifetime
{
    private TestDb _db = null!;
    private UnitOfWork _uow = null!;

    public async Task InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        _uow = new UnitOfWork(_db.Context, new WriteJournal());
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private static Module NewModule(string key) => new() { Key = key, ProgramCode = key, Status = ModuleStatus.Active };

    [Fact]
    public async Task AllSaved_ClearsTracking()
    {
        var module = NewModule("dis-a");
        _db.Context.Add(module);
        await _uow.CommitAsync(default);

        _uow.DiscardIfSaved().Should().BeTrue();
        _db.Context.ChangeTracker.Entries().Should().BeEmpty();
        _db.Context.Entry(module).State.Should().Be(EntityState.Detached);
    }

    [Fact]
    public async Task PendingAdd_KeepsEverything_AndStillSaves()
    {
        _db.Context.Add(NewModule("dis-b"));
        _uow.DiscardIfSaved().Should().BeFalse();
        await _uow.CommitAsync(default);
        (await _db.Context.Set<Module>().AsNoTracking().AnyAsync(m => m.Key == "dis-b")).Should().BeTrue();
    }

    [Fact]
    public async Task InPlaceChange_NotMarked_IsDetected_AndKept()
    {
        var module = NewModule("dis-c");
        _db.Context.Add(module);
        await _uow.CommitAsync(default);
        module.Icon = "star";   // 就地修改、沒有標記

        _uow.DiscardIfSaved().Should().BeFalse("就地修改也算未存");
        await _uow.CommitAsync(default);
        _db.Context.ChangeTracker.Clear();
        (await _db.Context.Set<Module>().AsNoTracking().SingleAsync(m => m.Key == "dis-c")).Icon.Should().Be("star");
    }
}
