using DynamicModules.Application.Common;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Persistence;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 換請求時放掉追蹤中的模組定義（#638，<see cref="UnitOfWork.ForgetDefinitions"/>）：之後讀到資料庫現在的值；
/// 有未存的修改、交易進行中都不放；記錄與引用定義的其他實體不受影響；別人手上的參照內容不變。
/// </summary>
[Trait("Category", "Postgres")]
public class ForgetDefinitionsTests : IAsyncLifetime
{
    private TestDb _db = null!;
    private UnitOfWork _uow = null!;
    private long _first, _second;

    public async Task InitializeAsync()
    {
        _db = await TestDb.CreateAsync();
        _first = await AddAsync("forget-a");
        _second = await AddAsync("forget-b");
        _db.Context.ChangeTracker.Clear();
        _uow = new UnitOfWork(_db.Context, new WriteJournal());
    }

    public async Task DisposeAsync() => await _db.DisposeAsync();

    private async Task<long> AddAsync(string key)
    {
        var module = new Module { Key = key, ProgramCode = key, Status = ModuleStatus.Active, Blocks = [new Block { Sequence = 1 }] };
        _db.Context.Add(module);
        await _db.Context.SaveChangesAsync();
        var field = new Field
        {
            ModuleId = module.Id, BlockId = module.Blocks[0].Id, Key = "s", Type = FieldType.Enum, Sequence = 1, Status = FieldStatus.Active,
            Options = [new FieldOption { Sequence = 1, Active = true }]
        };
        _db.Context.Add(field);
        await _db.Context.SaveChangesAsync();
        _db.Context.Add(new Workflow { ModuleId = module.Id, StatusFieldId = field.Id, InitialOptionId = field.Options[0].Id });
        _db.Context.Add(new DynamicProgram { ProgramCode = key, Active = true });
        await _db.Context.SaveChangesAsync();
        return module.Id;
    }

    private Task<Module> LoadAsync(long id) => _db.Context.Set<Module>().Include(m => m.Blocks).ThenInclude(b => b.Fields).ThenInclude(f => f.Options)
        .Include(m => m.Rules).Include(m => m.Workflow).SingleAsync(m => m.Id == id);

    /// <summary>不經追蹤改資料庫，等同別的請求改的。</summary>
    private Task SetSequenceAsync(long moduleId, int value) =>
        _db.Context.Set<Field>().Where(f => f.ModuleId == moduleId).ExecuteUpdateAsync(s => s.SetProperty(f => f.Sequence, value));

    [Fact]
    public async Task Unchanged_IsReadAgain_AndHeldReferencesStayIntact()
    {
        var held = await LoadAsync(_first);
        var program = await _db.Context.Set<DynamicProgram>().SingleAsync(p => p.ProgramCode == "forget-a");
        await SetSequenceAsync(_first, 9);
        (await LoadAsync(_first)).Blocks[0].Fields[0].Sequence.Should().Be(1, "追蹤中的實體不會被查詢更新");

        _uow.ForgetDefinitions();

        _db.Context.ChangeTracker.Entries().Should().BeEmpty();
        var now = await LoadAsync(_first);
        now.Should().NotBeSameAs(held);
        now.Blocks[0].Fields[0].Sequence.Should().Be(9);
        (await _db.Context.Set<DynamicProgram>().SingleAsync(p => p.ProgramCode == "forget-a")).Should().NotBeSameAs(program);
        // 別人手上那份：導覽屬性沒有被掏空
        held.Workflow.Should().NotBeNull();
        held.Blocks.Should().ContainSingle().Which.Fields.Should().ContainSingle().Which.Options.Should().ContainSingle();
    }

    /// <summary>一組裡改了任何一個實體（含剛加進集合的新子項）就整組留著、之後存得進去；別組照放。</summary>
    [Theory]
    [InlineData("module")]
    [InlineData("field")]
    [InlineData("option")]
    [InlineData("workflow")]
    [InlineData("added")]
    [InlineData("removed")]
    public async Task Unsaved_KeepsTheWholeModule_AndStillSaves(string changed)
    {
        var mine = await LoadAsync(_first);
        var other = await LoadAsync(_second);
        switch (changed)
        {
            case "module": mine.Icon = "x"; break;
            case "field": mine.Blocks[0].Fields[0].Sequence = 7; break;
            case "option": mine.Blocks[0].Fields[0].Options[0].Color = "red"; break;
            case "workflow": mine.Workflow!.InitialOptionId = 0; break;
            case "added": mine.Blocks.Add(new Block { Sequence = 2 }); break;
            case "removed": mine.Blocks[0].Fields[0].Options.Clear(); break;
        }

        _uow.ForgetDefinitions();

        _db.Context.Entry(other).State.Should().Be(EntityState.Detached, "沒改的那組照放");
        _db.Context.Entry(mine).State.Should().NotBe(EntityState.Detached);
        _db.Context.Entry(mine.Blocks[0].Fields[0]).State.Should().NotBe(EntityState.Detached, "整組留著");
        await _db.Context.SaveChangesAsync();
        _db.Context.ChangeTracker.Clear();
        var saved = await LoadAsync(_first);
        var kept = changed switch
        {
            "module" => saved.Icon == "x",
            "field" => saved.Blocks[0].Fields[0].Sequence == 7,
            "option" => saved.Blocks[0].Fields[0].Options[0].Color == "red",
            "workflow" => saved.Workflow!.InitialOptionId == 0,
            "added" => saved.Blocks.Count == 2,
            _ => saved.Blocks[0].Fields[0].Options.Count == 0
        };
        kept.Should().BeTrue();
    }

    [Fact]
    public async Task InsideTransaction_KeepsEverything()
    {
        await using var tx = await _db.Context.Database.BeginTransactionAsync();
        var module = await LoadAsync(_first);
        _uow.ForgetDefinitions();
        _db.Context.Entry(module).State.Should().Be(EntityState.Unchanged);
    }

    /// <summary>記錄、引用模組的清單檢視（外鍵是連帶刪除）不是定義：照樣追蹤，還沒存的修改也在。</summary>
    [Fact]
    public async Task OtherEntities_StayTracked_WithTheirUnsavedChanges()
    {
        await LoadAsync(_first);
        var record = new Record { ModuleId = _first, ValuesJson = "{}", RowVersion = "1" };
        var policy = new ModulePolicy { ModuleId = _first, Code = "c", Value = "1" };
        _db.Context.AddRange(record, policy);
        await _db.Context.SaveChangesAsync();
        policy.Value = "2";

        _uow.ForgetDefinitions();

        _db.Context.Entry(record).State.Should().Be(EntityState.Unchanged);
        _db.Context.ChangeTracker.DetectChanges();
        _db.Context.Entry(policy).State.Should().Be(EntityState.Modified);
        await _db.Context.SaveChangesAsync();
        _db.Context.ChangeTracker.Clear();
        (await _db.Context.Set<ModulePolicy>().SingleAsync(p => p.ModuleId == _first)).Value.Should().Be("2");
        (await _db.Context.Set<Module>().CountAsync()).Should().BeGreaterThanOrEqualTo(2, "放掉不是刪除");
    }
}
