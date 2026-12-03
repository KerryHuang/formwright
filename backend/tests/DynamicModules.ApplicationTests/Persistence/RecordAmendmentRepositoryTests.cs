using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence;
using DynamicModules.Persistence.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using Microsoft.EntityFrameworkCore;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 變更紀錄表（s2f 設計 §4.6，驗收 T-F7 的資料庫部分）：同一記錄最多一筆未結束（部分唯一索引）、(RecordId, Seq) 唯一、
/// 清單依序號、計數含未結束。雙跑。
/// </summary>
[Trait("Category", "Postgres")]
public class RecordAmendmentRepositoryTests
{
    private static readonly DateTime Now = new(2026, 12, 3, 9, 0, 0);
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static async Task<(long ModuleId, long RecordId)> SeedAsync(TestDb db)
    {
        var module = new Module { Key = "am-order", ProgramCode = "DYN99902", NameI18n = new([KeyValuePair.Create("zh-TW", "訂單")]) };
        module.StampCreated("admin", Now);
        db.Context.Add(module);
        await db.Context.SaveForTestsAsync();
        var record = new Record { ModuleId = module.Id, Title = "SO-1", OwnerUserId = "admin", RowVersion = "r1" };
        record.StampCreated("admin", Now);
        db.Context.Add(record);
        await db.Context.SaveForTestsAsync();
        db.Context.ChangeTracker.Clear();
        return (module.Id, record.Id);
    }

    private static RecordAmendment Row(long moduleId, long recordId, int seq, DateTime? closed = null) => new()
    {
        ModuleId = moduleId, RecordId = recordId, Seq = seq, StateOptionId = 9, Reason = "客戶要求", OpenedUserId = "amy",
        OpenedTime = Now, ClosedTime = closed, ClosedUserId = closed is null ? null : "amy", SnapshotJson = "{}",
    };

    private static async Task SaveAsync(TestDb db, params RecordAmendment[] rows)
    {
        var repo = new RecordAmendmentRepository(db.Context);
        foreach (var r in rows) repo.Add(r);
        await db.Context.SaveChangesAsync(Ct);
        db.Context.ChangeTracker.Clear();
    }

    [Fact]
    public async Task TwoOpenAmendments_SameRecord_UniqueViolation()
    {
        await using var db = await TestDb.CreateAsync();
        var (m, r) = await SeedAsync(db);
        await SaveAsync(db, Row(m, r, 1));
        var act = () => SaveAsync(db, Row(m, r, 2));
        var ex = (await act.Should().ThrowAsync<DbUpdateException>()).Which;
        DatabaseErrors.Instance.IsUniqueViolation(ex).Should().BeTrue();
    }

    [Fact]
    public async Task ClosedThenOpen_Allowed()
    {
        await using var db = await TestDb.CreateAsync();
        var (m, r) = await SeedAsync(db);
        await SaveAsync(db, Row(m, r, 1));
        var repo = new RecordAmendmentRepository(db.Context);
        var open = await repo.GetOpenAsync(r, Ct);
        open!.ClosedTime = Now.AddMinutes(5);
        open.ClosedUserId = "amy";
        await db.Context.SaveChangesAsync(Ct);
        db.Context.ChangeTracker.Clear();

        await SaveAsync(db, Row(m, r, 2));
        (await new RecordAmendmentRepository(db.Context).GetOpenAsync(r, Ct))!.Seq.Should().Be(2);
    }

    [Fact]
    public async Task SameSeq_UniqueViolation()
    {
        await using var db = await TestDb.CreateAsync();
        var (m, r) = await SeedAsync(db);
        await SaveAsync(db, Row(m, r, 1, closed: Now));
        var act = () => SaveAsync(db, Row(m, r, 1, closed: Now));
        var ex = (await act.Should().ThrowAsync<DbUpdateException>()).Which;
        DatabaseErrors.Instance.IsUniqueViolation(ex).Should().BeTrue();
    }

    [Fact]
    public async Task ListAsync_OrderedBySeq_CountAsync_CountsAll_SeqByIds()
    {
        await using var db = await TestDb.CreateAsync();
        var (m, r) = await SeedAsync(db);
        var third = Row(m, r, 3);
        await SaveAsync(db, Row(m, r, 2, closed: Now), third, Row(m, r, 1, closed: Now));
        var repo = new RecordAmendmentRepository(db.Context);
        (await repo.ListAsync(r, Ct)).Select(a => a.Seq).Should().Equal(1, 2, 3);
        (await repo.CountAsync(r, Ct)).Should().Be(3);
        (await repo.SeqByIdsAsync([third.Id], Ct)).Should().Equal(new Dictionary<long, int> { [third.Id] = 3 });
        (await repo.SeqByIdsAsync([], Ct)).Should().BeEmpty();
    }
}
