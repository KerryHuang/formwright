using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence.Repositories.Dynamic;
using FluentAssertions;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 依來源模組列出彙總欄位（pf1 §8 熱點 2、4）：快取沒有全部模組時只載入相關模組，一個都沒有就不載入。
/// 有快取（交易內已載入全部模組）與只載入相關模組的結果相同；停用的彙總、來源在別的模組的彙總都不算。
/// </summary>
[Trait("Category", "Postgres")]
public class ModuleRollupListingTests : IAsyncLifetime
{
    private TestDb _db = null!;
    private long _parentId, _childId, _otherId, _activeRollup;

    public async Task InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        var (parent, child, other) = (Module("rl-parent"), Module("rl-child"), Module("rl-other"));
        _db.Context.AddRange(parent, child, other);
        await _db.Context.SaveChangesAsync();
        var amount = Field(child, "amount", FieldType.Decimal);
        var unrelated = Field(other, "qty", FieldType.Decimal);
        _db.Context.AddRange(amount, unrelated);
        await _db.Context.SaveChangesAsync();
        var active = Rollup(parent, "total", amount.Id, FieldStatus.Active);
        _db.Context.AddRange(active, Rollup(parent, "old", amount.Id, FieldStatus.Inactive), Rollup(parent, "fromOther", unrelated.Id, FieldStatus.Active));
        await _db.Context.SaveChangesAsync();
        (_parentId, _childId, _otherId, _activeRollup) = (parent.Id, child.Id, other.Id, active.Id);
        _db.Context.ChangeTracker.Clear();
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private static Module Module(string key)
    {
        var module = new Module { Key = key, ProgramCode = key[3..], Status = ModuleStatus.Active };
        module.Blocks.Add(new Block { Sequence = 1 });
        return module;
    }

    private static Field Field(Module m, string key, FieldType type) =>
        new() { ModuleId = m.Id, BlockId = m.Blocks[0].Id, Key = key, Type = type, Sequence = 1, Status = FieldStatus.Active };

    private static Field Rollup(Module m, string key, long source, FieldStatus status) =>
        new()
        {
            ModuleId = m.Id, BlockId = m.Blocks[0].Id, Key = key, Type = FieldType.Rollup, Sequence = 2, Status = status,
            Config = new FieldConfig { Rollup = new RollupConfig(source, RollupFunction.Sum, null, null) }
        };

    /// <param name="warm">交易內先讓快取載入全部模組（走快取的那條路）；否則只載入相關模組。</param>
    private async Task<List<(long Parent, long Rollup)>> ListAsync(long sourceModuleId, bool inTransaction, bool warm = false)
    {
        var repo = new ModuleRepository(_db.Context);
        await using var tx = inTransaction ? await _db.Context.Database.BeginTransactionAsync() : null;
        if (warm) await repo.ListDetailParentKeysAsync(default);
        return (await repo.ListRollupsBySourceModuleAsync(sourceModuleId, default)).Select(x => (x.Parent.Id, x.Rollup.Id)).ToList();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SourceModule_ListsOnlyActiveRollupsSourcedInIt(bool inTransaction, bool warm)
    {
        (await ListAsync(_childId, inTransaction, warm)).Should().Equal((_parentId, _activeRollup));
        (await ListAsync(_parentId, inTransaction, warm)).Should().BeEmpty("父模組的欄位不是任何彙總的來源");
    }

    [Fact]
    public async Task OtherModule_ListsRollupSourcedThere_OutsideTransactionToo()
    {
        var cached = await ListAsync(_otherId, inTransaction: true, warm: true);
        var outside = await ListAsync(_otherId, inTransaction: false);
        cached.Should().ContainSingle().Which.Parent.Should().Be(_parentId);
        outside.Should().Equal(cached);
    }

    [Fact]
    public async Task NoRollupAnywhere_ReturnsEmpty_WithoutLoadingModules()
    {
        _db.Context.RemoveRange(_db.Context.Set<Field>().Where(f => f.Type == FieldType.Rollup));
        await _db.Context.SaveChangesAsync();
        _db.Context.ChangeTracker.Clear();
        var before = _db.Counter.Count;
        (await ListAsync(_childId, inTransaction: false)).Should().BeEmpty();
        (_db.Counter.Count - before).Should().Be(1, "只查彙總欄位一次，不載入全部模組");
    }
}
