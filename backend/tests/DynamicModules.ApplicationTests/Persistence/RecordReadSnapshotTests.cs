using System.Data;
using Dapper;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Domain.Data;
using DynamicModules.Persistence;
using DynamicModules.Persistence.Dynamic.Query;
using DynamicModules.Persistence.Postgres;
using DynamicModules.Persistence.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// <see cref="RecordReadSnapshot"/> 結束後（成功、body 拋錯、逾時、取消）同一個 DbContext 要能再查詢也能寫入：
/// 交易沒有殘留（PostgreSQL 的快照是 READ ONLY，殘留時寫入一般資料表會失敗）、連線由快照自己開關且開啟計數平衡（結束後連線是 Closed）。
/// SQLite 用暫存檔（DbContext 自己擁有連線，不預先開啟）；PostgreSQL 用 TestDb 的 context。
/// 雙跑：<c>FORMWRIGHT_TEST_DB=postgres</c> 時由 CI 的 PostgreSQL 步驟跑 PostgreSQL 版。
/// </summary>
[Trait("Category", "Postgres")]
public class RecordReadSnapshotTests : IAsyncLifetime
{
    private TestDb? _testDb;
    private string? _sqliteConnectionString;
    private string? _sqlitePath;
    private DynamicDbContext Db { get; set; } = null!;

    public async Task InitializeAsync()
    {
        if (TestDatabase.IsPostgres)
        {
            _testDb = await TestDb.CreateAsync();
            Db = _testDb.Context;
        }
        else
        {
            _sqlitePath = Path.Combine(Path.GetTempPath(), $"record-snapshot-{Guid.NewGuid():N}.db");
            _sqliteConnectionString = $"DataSource={_sqlitePath}";
            Db = new DynamicDbContext(new DbContextOptionsBuilder<DynamicDbContext>().UseSqlite(_sqliteConnectionString).Options);
        }
        // 一般資料表（不是暫存表）：PostgreSQL 的 READ ONLY 交易也允許寫暫存表，不能拿來證明唯讀狀態已解除。連線不預先開啟
        await Db.Database.ExecuteSqlRawAsync("CREATE TABLE probe504 (x INTEGER NOT NULL)");
    }

    public async Task DisposeAsync()
    {
        if (_testDb is not null) { await _testDb.DisposeAsync(); return; }
        await Db.DisposeAsync();
        SqlitePools.Clear(_sqliteConnectionString!);
        File.Delete(_sqlitePath!);
    }

    private static IReportSqlSnapshot NewSnapshot() => TestDatabase.IsPostgres
        ? new PostgresReportSqlSnapshot()
        : new SqliteReportSqlSnapshot(NullLogger<SqliteReportSqlSnapshot>.Instance);

    /// <summary>委派給真的分類，並記下每個被拿去判斷「是不是被中斷」的例外（證明走過 SQLITE_INTERRUPT 的分類路徑）。</summary>
    private sealed class SpyErrors : IDatabaseErrors
    {
        public List<Exception> QueryCanceledChecks { get; } = [];
        public bool IsQueryCanceled(Exception exception)
        {
            QueryCanceledChecks.Add(exception);
            return DatabaseErrors.Instance.IsQueryCanceled(exception);
        }
        public bool IsUniqueViolation(Exception exception) => DatabaseErrors.Instance.IsUniqueViolation(exception);
        public bool IsBusyOrConflict(Exception exception) => DatabaseErrors.Instance.IsBusyOrConflict(exception);
        public bool IsNumericOverflow(Exception exception) => DatabaseErrors.Instance.IsNumericOverflow(exception);
        public bool IsReadOnly(Exception exception) => DatabaseErrors.Instance.IsReadOnly(exception);
        public bool IsStorageFull(Exception exception) => DatabaseErrors.Instance.IsStorageFull(exception);
        public bool IsUnavailable(Exception exception) => DatabaseErrors.Instance.IsUnavailable(exception);
    }

    private RecordReadSnapshot NewSut(double timeoutSeconds = 30, IDatabaseErrors? errors = null) =>
        new(Db, NewSnapshot(), new ReportOptions { SqlTimeoutSeconds = timeoutSeconds }, errors ?? DatabaseErrors.Instance,
            NullLogger<RecordReadSnapshot>.Instance);

    /// <summary>
    /// 在快照交易裡跑一條會跑很久的陳述式：SQLite 是遞迴 CTE（由 progress handler 中斷，不帶 token 才走 SQLITE_INTERRUPT 路徑），
    /// PostgreSQL 是 pg_sleep（逾時由 statement_timeout 中斷、取消由 token 中斷）。
    /// </summary>
    private async Task<long> RunLongStatementAsync(CancellationToken statementToken)
    {
        var sql = TestDatabase.IsPostgres
            ? "SELECT 1 FROM pg_sleep(60)"
            : "WITH RECURSIVE c(x) AS (SELECT 1 UNION ALL SELECT x + 1 FROM c WHERE x < 2000000000) SELECT COUNT(*) FROM c";
        return await Db.Database.GetDbConnection().ExecuteScalarAsync<long>(new CommandDefinition(
            sql, transaction: Db.Database.CurrentTransaction!.GetDbTransaction(), cancellationToken: statementToken));
    }

    private Task<long> InSnapshotScalarAsync(string sql) => Db.Database.GetDbConnection().ExecuteScalarAsync<long>(
        new CommandDefinition(sql, transaction: Db.Database.CurrentTransaction!.GetDbTransaction()));

    /// <summary>
    /// 快照結束後：連線已由快照關閉（開啟計數平衡）、沒有殘留交易，且寫入一般資料表會成功並留下
    /// （PostgreSQL 殘留 READ ONLY 交易時寫入會失敗）。
    /// </summary>
    private async Task AssertContextUsableAsync()
    {
        Db.Database.CurrentTransaction.Should().BeNull("快照交易要在結束時釋放");
        Db.Database.GetDbConnection().State.Should().Be(ConnectionState.Closed, "連線是快照自己開的，結束要關（計數不平衡時關不掉）");
        var before = await Db.Database.GetDbConnection().ExecuteScalarAsync<long>("SELECT COUNT(*) FROM probe504");
        await Db.Database.ExecuteSqlRawAsync("INSERT INTO probe504 (x) VALUES (1)");
        (await Db.Database.GetDbConnection().ExecuteScalarAsync<long>("SELECT COUNT(*) FROM probe504")).Should().Be(before + 1, "寫入要留下");
    }

    [Fact]
    public async Task Success_ReturnsResult_AndTheContextIsUsableAfterwards()
    {
        var result = await NewSut().RunAsync(() => InSnapshotScalarAsync("SELECT 41 + 1"), CancellationToken.None);

        result.Should().Be(42);
        await AssertContextUsableAsync();
    }

    [Fact]
    public async Task Timeout_ThrowsRecordReadTimeout_NotARawDatabaseError_AndTheContextIsUsableAfterwards()
    {
        var act = () => NewSut(timeoutSeconds: 0.2).RunAsync(async () => await RunLongStatementAsync(CancellationToken.None), CancellationToken.None);

        var thrown = (await act.Should().ThrowAsync<RecordReadTimeoutException>()).Which;
        DatabaseErrors.Instance.IsQueryCanceled(thrown).Should().BeTrue("原始的中斷例外要留在 InnerException，供 log 與分類");
        await AssertContextUsableAsync();
    }

    [Fact]
    public async Task Cancellation_ThrowsOperationCanceled_NotARawDatabaseError_AndTheContextIsUsableAfterwards()
    {
        using var cts = new CancellationTokenSource();
        var spy = new SpyErrors();
        var entered = false;
        // SQLite 不把 token 交給命令：由快照的 progress handler 看到取消後以 SQLITE_INTERRUPT 中斷，這條路徑才是要補的
        var statementToken = TestDatabase.IsPostgres ? cts.Token : CancellationToken.None;

        var act = () => NewSut(errors: spy).RunAsync(async () =>
        {
            // 進入 body（連線已開、交易已掛）才開始計取消時間，確保取消打在執行中的長查詢上
            entered = true;
            cts.CancelAfter(TimeSpan.FromMilliseconds(300));
            return await RunLongStatementAsync(statementToken);
        }, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        entered.Should().BeTrue("取消要發生在 body 執行之後，不是開連線階段");
        if (!TestDatabase.IsPostgres)
            spy.QueryCanceledChecks.Should().Contain(e => e is SqliteException && ((SqliteException)e).SqliteErrorCode == 9,
                "SQLite 要經過 SQLITE_INTERRUPT（9）的分類路徑才轉成 OperationCanceledException");
        await AssertContextUsableAsync();
    }

    [Fact]
    public async Task BodyThrows_PropagatesTheSameException_AndTheContextIsUsableAfterwards()
    {
        var boom = new InvalidOperationException("body 失敗");

        var act = () => NewSut().RunAsync<int>(async () =>
        {
            await InSnapshotScalarAsync("SELECT 1");
            throw boom;
        }, CancellationToken.None);

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Should().BeSameAs(boom);
        await AssertContextUsableAsync();
    }
}
