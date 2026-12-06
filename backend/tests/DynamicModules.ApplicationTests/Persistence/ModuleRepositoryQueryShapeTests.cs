using System.Data.Common;
using System.Text.Json;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Persistence.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 模組含子表的查詢形狀（#254）：不在交易中（如 GET）維持單條 JOIN，才不會把不同時間點的幾條 SQL 拼成「舊版本＋新欄位」；
/// 在交易中（持有全庫寫入鎖或快照隔離）才拆成多條，避開選項列數 × 規則數的笛卡兒積。兩種形狀回傳的定義必須相同。
/// </summary>
[Trait("Category", "Postgres")]
public class ModuleRepositoryQueryShapeTests
{
    private sealed class Capture : DbCommandInterceptor
    {
        public List<string> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            lock (Commands) Commands.Add(command.CommandText);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static async Task<long> SeedAsync(TestDb db)
    {
        var condition = JsonDocument.Parse("{}").RootElement.Clone();
        var module = new Module { Key = "shape-demo", ProgramCode = "shape01", Status = ModuleStatus.Active };
        for (var b = 1; b <= 2; b++) module.Blocks.Add(new Block { Sequence = b });
        for (var r = 3; r >= 1; r--) module.Rules.Add(new Rule { Kind = RuleKind.Required, Condition = condition, Sequence = r });
        db.Context.Add(module);
        await db.Context.SaveChangesAsync();
        // 欄位同時帶 ModuleId 與 BlockId 兩個外鍵，區塊存好才有 Id
        foreach (var block in module.Blocks)
            for (var f = 1; f <= 3; f++)
            {
                var field = new Field { ModuleId = module.Id, BlockId = block.Id, Key = $"f{block.Sequence}_{f}", Sequence = f, Status = FieldStatus.Active };
                for (var o = 1; o <= 3; o++) field.Options.Add(new FieldOption { Sequence = o, Active = true });
                db.Context.Add(field);
            }
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        return module.Id;
    }

    private static string Signature(Module m) => string.Join('|',
        m.Blocks.OrderBy(b => b.Id).Select(b => $"B{b.Id}[" + string.Join(',', b.Fields.OrderBy(f => f.Id)
            .Select(f => $"F{f.Id}({string.Join(',', f.Options.Select(o => o.Id).Order())})")) + "]")
        .Append("R" + string.Join(',', m.Rules.Select(r => r.Sequence))));   // 規則維持回傳順序（Sequence 遞增）

    [Fact]
    public async Task GetById_OutsideTransaction_IsOneQuery_InsideTransaction_IsSplit_SameDefinition()
    {
        var capture = new Capture();
        await using var db = await TestDb.CreateAsync(interceptors: [capture]);
        var id = await SeedAsync(db);
        var repo = new ModuleRepository(db.Context);

        capture.Commands.Clear();
        var single = (await repo.GetByIdAsync(id, includeChildren: true, default))!;
        var singleCount = capture.Commands.Count;
        db.Context.ChangeTracker.Clear();

        capture.Commands.Clear();
        await using var tx = await db.Context.Database.BeginTransactionAsync();
        capture.Commands.Clear();
        var split = (await repo.GetByIdAsync(id, includeChildren: true, default))!;
        var splitCount = capture.Commands.Count;
        await tx.RollbackAsync();

        singleCount.Should().Be(1, "不在交易中維持單條查詢，不拆成幾個時間點");
        splitCount.Should().BeGreaterThan(1, "在交易中才拆成多條");
        single.Blocks.Should().HaveCount(2);
        single.Blocks.SelectMany(b => b.Fields).Should().HaveCount(6);
        single.Blocks.SelectMany(b => b.Fields).SelectMany(f => f.Options).Should().HaveCount(18);
        single.Rules.Select(r => r.Sequence).Should().Equal(1, 2, 3);
        Signature(split).Should().Be(Signature(single));
    }

    [Fact]
    public async Task GetByKey_And_ByBlockId_FollowTheSameRule()
    {
        var capture = new Capture();
        await using var db = await TestDb.CreateAsync(interceptors: [capture]);
        var id = await SeedAsync(db);
        var repo = new ModuleRepository(db.Context);
        var blockId = (await repo.GetByIdAsync(id, includeChildren: true, default))!.Blocks[0].Id;
        db.Context.ChangeTracker.Clear();

        capture.Commands.Clear();
        await repo.GetByKeyAsync("shape-demo", includeChildren: true, default);
        capture.Commands.Should().HaveCount(1);
        db.Context.ChangeTracker.Clear();
        capture.Commands.Clear();
        await repo.GetByBlockIdAsync(blockId, default);
        capture.Commands.Should().HaveCount(1);
        db.Context.ChangeTracker.Clear();

        await using var tx = await db.Context.Database.BeginTransactionAsync();
        capture.Commands.Clear();
        await repo.GetByKeyAsync("shape-demo", includeChildren: true, default);
        capture.Commands.Count.Should().BeGreaterThan(1);
        db.Context.ChangeTracker.Clear();
        capture.Commands.Clear();
        await repo.GetByBlockIdAsync(blockId, default);
        capture.Commands.Count.Should().BeGreaterThan(1);
        await tx.RollbackAsync();
    }
}
