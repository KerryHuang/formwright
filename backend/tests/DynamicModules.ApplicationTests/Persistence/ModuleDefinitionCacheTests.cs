using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 模組定義快取（#264）：只活在一個 repository（DI scope）與一個交易裡。同交易重複讀不重查；
/// 任何定義寫入、savepoint 回滾、換交易、ChangeTracker.Clear 之後重查；交易外完全不快取。
/// </summary>
[Trait("Category", "Postgres")]
public class ModuleDefinitionCacheTests : IAsyncLifetime
{
    private const string Key = "cache-demo";
    private TestDb _db = null!;
    private ModuleRepository _repo = null!;
    private long _moduleId;
    private long _fieldId;

    public async Task InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        var module = new Module { Key = Key, ProgramCode = "cache01", Status = ModuleStatus.Active };
        module.Blocks.Add(new Block { Sequence = 1 });
        module.Rules.Add(new Rule { Kind = RuleKind.Required, Condition = JsonDocument.Parse("{}").RootElement.Clone(), Sequence = 1 });
        _db.Context.Add(module);
        await _db.Context.SaveChangesAsync();
        var field = new Field { ModuleId = module.Id, BlockId = module.Blocks[0].Id, Key = "a", Sequence = 1, Status = FieldStatus.Active };
        _db.Context.Add(field);
        await _db.Context.SaveChangesAsync();
        (_moduleId, _fieldId) = (module.Id, field.Id);
        _db.Context.ChangeTracker.Clear();
        _repo = new ModuleRepository(_db.Context);
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private async Task<int> Queries(Func<Task> action)
    {
        var before = _db.Counter.Count;
        await action();
        return _db.Counter.Count - before;
    }

    private async Task<Module> ById() => (await _repo.GetByIdAsync(_moduleId, includeChildren: true, default))!;
    private async Task<Module> ByKey() => (await _repo.GetByKeyAsync(Key, includeChildren: true, default))!;
    private async Task<int> ListedSequence() =>
        (await _repo.ListWithFieldsAsync(default)).Single(m => m.Id == _moduleId).Blocks.Single().Fields.Single(f => f.Id == _fieldId).Sequence;

    [Fact]
    public async Task SameTransaction_SecondRead_SendsNoQuery()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        var first = await ById();
        Module? again = null, byKey = null;
        (await Queries(async () => { again = await ById(); byKey = await ByKey(); })).Should().Be(0);
        again.Should().BeSameAs(first);
        byKey.Should().BeSameAs(first);
    }

    [Fact]
    public async Task SameTransaction_AllModuleListQueries_ShareOneLoad()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        (await Queries(() => _repo.ListWithFieldsAsync(default))).Should().BeGreaterThan(0);
        (await Queries(async () =>
        {
            await _repo.ListWithFieldsAsync(default);
            await _repo.ListIncomingReferenceFieldsAsync(Key, default);
            await _repo.ListDetailModulesAsync(Key, default);
            await _repo.ListDetailParentKeysAsync(default);
            await _repo.ListRollupsBySourceModuleAsync(_moduleId, default);
        })).Should().Be(0);

        var list = await _repo.ListWithFieldsAsync(default);
        list.Clear();
        (await _repo.ListWithFieldsAsync(default)).Should().NotBeEmpty("回傳的是清單複本，呼叫端清掉不影響快取");
    }

    [Fact]
    public async Task OutsideTransaction_NothingIsCached()
    {
        await ById();
        (await Queries(() => ById())).Should().BeGreaterThan(0);
        await ListedSequence();
        (await Queries(() => ListedSequence())).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task SaveChanges_OnDefinitions_Invalidates()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        var module = await ById();
        (await ListedSequence()).Should().Be(1);

        module.Blocks.Single().Fields.Single().Sequence = 7;
        _db.Context.Add(new Field { ModuleId = _moduleId, BlockId = module.Blocks[0].Id, Key = "b", Sequence = 2, Status = FieldStatus.Active });
        await _db.Context.SaveChangesAsync();

        (await Queries(() => ById())).Should().BeGreaterThan(0);
        (await ListedSequence()).Should().Be(7);
        (await _repo.ListWithFieldsAsync(default)).Single().Blocks.Single().Fields.Should().HaveCount(2);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("delete")]
    [InlineData("raw")]
    public async Task BulkAndRawWrites_Invalidate(string kind)
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        await ById();
        (await ListedSequence()).Should().Be(1);

        var affected = kind switch
        {
            "update" => await _db.Context.Set<Field>().Where(f => f.Id == _fieldId).ExecuteUpdateAsync(s => s.SetProperty(f => f.Sequence, 9)),
            "delete" => await _db.Context.Set<Field>().Where(f => f.Id == _fieldId).ExecuteDeleteAsync(),
            _ => await _db.Context.Database.ExecuteSqlRawAsync("UPDATE \"Dynamic_Field\" SET \"Sequence\" = 9 WHERE \"Id\" = {0}", _fieldId),
        };
        affected.Should().Be(1);

        (await Queries(() => ById())).Should().BeGreaterThan(0);
        var fields = (await _repo.ListWithFieldsAsync(default)).Single().Blocks.Single().Fields;
        if (kind == "delete") fields.Should().BeEmpty();
        else fields.Single().Sequence.Should().Be(9);
        // 批次寫入不改追蹤中的實體（EF 本來的行為）；清掉追蹤後重讀就是新值
        _db.Context.ChangeTracker.Clear();
        var reread = (await ById()).Blocks.Single().Fields;
        if (kind == "delete") reread.Should().BeEmpty();
        else reread.Single().Sequence.Should().Be(9);
    }

    [Theory]
    [InlineData("module")]
    [InlineData("block")]
    [InlineData("field")]
    [InlineData("option")]
    [InlineData("rule")]
    [InlineData("workflow")]
    public async Task EveryDefinitionTable_Invalidates(string table)
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        await ById();
        var stamp = _db.Context.DefinitionStamp;

        // 沒有符合的列也算寫入：判斷看命令，不看影響列數
        _ = table switch
        {
            "module" => await _db.Context.Set<Module>().Where(x => x.Id < 0).ExecuteDeleteAsync(),
            "block" => await _db.Context.Set<Block>().Where(x => x.Id < 0).ExecuteDeleteAsync(),
            "field" => await _db.Context.Set<Field>().Where(x => x.Id < 0).ExecuteDeleteAsync(),
            "option" => await _db.Context.Set<FieldOption>().Where(x => x.Id < 0).ExecuteDeleteAsync(),
            "rule" => await _db.Context.Set<Rule>().Where(x => x.Id < 0).ExecuteDeleteAsync(),
            _ => await _db.Context.Set<Workflow>().Where(x => x.Id < 0).ExecuteDeleteAsync(),
        };

        _db.Context.DefinitionStamp.Should().BeGreaterThan(stamp);
        (await Queries(() => ById())).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task WritesToOtherTables_KeepTheCache()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        await ById();
        await ListedSequence();
        _db.Context.Add(new SystemSetting { Key = "cache-test", Value = "1" });
        await _db.Context.SaveChangesAsync();

        (await Queries(async () => { await ById(); await ListedSequence(); })).Should().Be(0);
    }

    [Fact]
    public async Task ChangeTrackerClear_ReturnsTrackedInstance_ThatCanBeSaved()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        var before = await ById();
        _db.Context.ChangeTracker.Clear();

        Module? after = null;
        (await Queries(async () => after = await ById())).Should().BeGreaterThan(0);
        after.Should().NotBeSameAs(before);
        _db.Context.Entry(after!).State.Should().Be(EntityState.Unchanged);

        after!.Blocks.Single().Fields.Single().Sequence = 5;
        await _db.Context.SaveChangesAsync();
        _db.Context.ChangeTracker.Clear();
        (await ById()).Blocks.Single().Fields.Single().Sequence.Should().Be(5);
    }

    [Fact]
    public async Task RolledBackTransaction_DoesNotLeakUncommittedDefinition()
    {
        await using (var tx = await _db.Context.Database.BeginTransactionAsync())
        {
            await _db.Context.Set<Field>().Where(f => f.Id == _fieldId).ExecuteUpdateAsync(s => s.SetProperty(f => f.Sequence, 9));
            (await ListedSequence()).Should().Be(9);
            await tx.RollbackAsync();
        }
        (await ListedSequence()).Should().Be(1, "交易外不用交易內讀到的定義");
        await using var next = await _db.Context.Database.BeginTransactionAsync();
        (await ListedSequence()).Should().Be(1);
    }

    [Fact]
    public async Task NextTransaction_ReadsAgain()
    {
        await using (var tx = await _db.Context.Database.BeginTransactionAsync())
        {
            await ListedSequence();
            await tx.CommitAsync();
        }
        await using var next = await _db.Context.Database.BeginTransactionAsync();
        (await Queries(() => ListedSequence())).Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task SavepointRollback_Invalidates_EvenWithoutClearingTheTracker()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        await tx.CreateSavepointAsync("s1");
        await _db.Context.Set<Field>().Where(f => f.Id == _fieldId).ExecuteUpdateAsync(s => s.SetProperty(f => f.Sequence, 9));
        (await ListedSequence()).Should().Be(9);

        await tx.RollbackToSavepointAsync("s1");

        (await ListedSequence()).Should().Be(1);
    }
}
