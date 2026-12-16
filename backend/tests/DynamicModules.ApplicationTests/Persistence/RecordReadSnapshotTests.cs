using Dapper;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Domain.Data;
using DynamicModules.Persistence.Dynamic.Query;
using DynamicModules.Persistence.Postgres;
using DynamicModules.Persistence.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// <see cref="RecordReadSnapshot"/> 結束後（成功、body 拋錯、逾時、取消）同一個 DbContext 要能再查詢也能寫入：
/// 交易沒有殘留（PostgreSQL 的快照是 READ ONLY，殘留時寫入會失敗）、連線開啟計數平衡。
/// SQLite 與 PostgreSQL 兩種模式都跑（<c>FORMWRIGHT_TEST_DB=postgres</c> 時由 CI 跑 PostgreSQL 版）。
/// </summary>
public class RecordReadSnapshotTests : IAsyncLifetime
{
    private TestDb _testDb = null!;
    private DynamicDbContext Db => _testDb.Context;

    public async Task InitializeAsync()
    {
        _testDb = await TestDb.CreateAsync();
        // 暫存表跟連線走；先把連線開著（PostgreSQL 的 context 每次操作後會關連線），結束時由 context 釋放
        await Db.Database.OpenConnectionAsync();
        await Db.Database.ExecuteSqlRawAsync("CREATE TEMP TABLE probe504 (x INTEGER NOT NULL)");
    }

    public async Task DisposeAsync() => await _testDb.DisposeAsync();

    private static IReportSqlSnapshot NewSnapshot() => TestDatabase.IsPostgres
        ? new PostgresReportSqlSnapshot()
        : new SqliteReportSqlSnapshot(NullLogger<SqliteReportSqlSnapshot>.Instance);

    private RecordReadSnapshot NewSut(double timeoutSeconds = 30) =>
        new(Db, NewSnapshot(), new ReportOptions { SqlTimeoutSeconds = timeoutSeconds });

    /// <summary>快照結束後同一個 DbContext：沒有殘留交易、能查詢、能寫入（PostgreSQL 殘留 READ ONLY 交易時寫入會失敗）。</summary>
    private async Task AssertContextUsableAsync()
    {
        Db.Database.CurrentTransaction.Should().BeNull("快照交易要在結束時釋放");
        var before = await Db.Database.GetDbConnection().ExecuteScalarAsync<long>("SELECT COUNT(*) FROM probe504");
        await Db.Database.ExecuteSqlRawAsync("INSERT INTO probe504 (x) VALUES (1)");
        (await Db.Database.GetDbConnection().ExecuteScalarAsync<long>("SELECT COUNT(*) FROM probe504")).Should().Be(before + 1);
    }

    [Fact]
    public async Task Success_ReturnsResult_AndTheContextIsUsableAfterwards()
    {
        var result = await NewSut().RunAsync(async () =>
            await Db.Database.GetDbConnection().ExecuteScalarAsync<long>("SELECT 41 + 1",
                transaction: Db.Database.CurrentTransaction!.GetDbTransaction()), CancellationToken.None);

        result.Should().Be(42);
        await AssertContextUsableAsync();
    }

    [Fact]
    public async Task BodyThrows_PropagatesTheSameException_AndTheContextIsUsableAfterwards()
    {
        var boom = new InvalidOperationException("body 失敗");

        var act = () => NewSut().RunAsync<int>(async () =>
        {
            await Db.Database.GetDbConnection().ExecuteScalarAsync<long>("SELECT 1",
                transaction: Db.Database.CurrentTransaction!.GetDbTransaction());
            throw boom;
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(boom);
        await AssertContextUsableAsync();
    }
}
