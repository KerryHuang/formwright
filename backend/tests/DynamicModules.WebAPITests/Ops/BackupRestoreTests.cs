using System.Net;
using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Application.Dynamic.OpsService.Backup;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static DynamicModules.WebAPITests.Ops.BackupTests;
using static DynamicModules.WebAPITests.Ops.OpsIncidentKit;
using static DynamicModules.WebAPITests.Ops.SchedulerTestKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>
/// 用備份當下拍的快照還原後（#151）：快照裡那一份還是執行中、附件維運鎖還在它手上。判定依據是「備份位置上已經有這個 runKey 的完整清單，
/// 資料庫裡它卻還沒記快照時間」——活著的實例一定先記快照時間才發布。只跑 SQLite（要打開快照檔）。
/// </summary>
public class BackupRestoreTests
{
    /// <summary>做一份備份，再把資料庫裡那一筆與附件鎖改回快照檔裡的樣子（等於用這份還原）。回傳快照裡的那一筆 id 與持有者。</summary>
    private static async Task<(long RunId, string Owner, string SetName)> BackupThenRestore(BackupApp app)
    {
        var id = Guid.NewGuid().ToString("N");
        using (var content = new MemoryStream("restore"u8.ToArray()))
            await app.Services.GetRequiredService<Application.Dynamic.AttachmentService.IAttachmentStore>()
                .SaveAsync(id, content, 1_000_000, CancellationToken.None);
        await Worker(app).TickAsync(CancellationToken.None);
        var done = (await Runs(app)).Single();
        done.Status.Should().Be(BackupRunStatus.Succeeded, done.ErrorDetail);

        // 快照裡的樣子（判定依據的前提）：執行中、沒有快照時間、附件鎖在它手上
        await using (var conn = new SqliteConnection(
            $"Data Source={Path.Combine(app.Root, "sets", done.SetName!, "database.sqlite")};Mode=ReadOnly;Pooling=False"))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                SELECT COUNT(*) FROM Dynamic_BackupRun r JOIN Dynamic_OpsLock l ON l."Owner" = r.OwnerInstanceId
                WHERE r.ActiveSlot = 1 AND r.SnapshotUtc IS NULL AND r.SetName IS NULL AND l."Key" = 'attachments'
                """;
            ((long)(await cmd.ExecuteScalarAsync())!).Should().Be(1);
        }

        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var now = app.Time.GetUtcNow().UtcDateTime;
        var run = await db.Set<BackupRun>().SingleAsync();
        run.Status = BackupRunStatus.Running;
        run.ActiveSlot = 1;
        run.Stage = BackupStage.Database;
        run.SnapshotUtc = null;
        run.FinishedUtc = null;
        run.SetName = null;
        run.HeartbeatUtc = now;
        var held = await db.Set<OpsLock>().SingleAsync(l => l.Key == OpsLock.Attachments);
        held.Owner = run.OwnerInstanceId;
        held.UntilUtc = now.AddMinutes(30);
        await db.SaveChangesAsync();
        return (run.Id, run.OwnerInstanceId!, done.SetName!);
    }

    private static BackupWorker NewInstance(TestApp app) => Worker(app, instance: OpsInstance.Create(app.Time));

    private static async Task<OpsLock> AttachmentsLock(TestApp app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<OpsLock>().AsNoTracking()
            .SingleAsync(l => l.Key == OpsLock.Attachments);
    }

    [Fact]
    public async Task Restored_FirstTick_Interrupted_SetNotedComplete_LockReleased_BackupRunsRightAway()
    {
        using var app = new BackupApp();
        var (runId, owner, setName) = await BackupThenRestore(app);
        (await app.AsUser().PostAsync($"{Base}/backups", null)).StatusCode.Should().Be(HttpStatusCode.Conflict, "清理前那一筆還占著");

        // 心跳還新鮮（剛還原）：啟動後第一輪就要認出來；同一輪重排的那份不必等鎖到期
        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        var runs = await Runs(app);
        var old = runs.Single(r => r.Id == runId);
        old.Status.Should().Be(BackupRunStatus.Interrupted);
        old.ErrorCode.Should().Be("interrupted");
        old.ActiveSlot.Should().BeNull();
        old.Stage.Should().BeNull();
        old.FinishedUtc.Should().NotBeNull();
        old.SetName.Should().Be(setName);
        old.ErrorDetail.Should().Be("這筆紀錄來自還原的資料庫（快照是在這份備份執行中拍的）。備份位置上這一份的檔案齊全、大小相符，可以用來還原。");
        runs.Should().HaveCount(2);
        runs[1].Status.Should().Be(BackupRunStatus.Succeeded, runs[1].ErrorDetail);
        (await AttachmentsLock(app)).Owner.Should().NotBe(owner);

        (await app.AsUser().PostAsync($"{Base}/backups", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);
        await Within(NewInstance(app).TickAsync(CancellationToken.None));
        (await Runs(app)).Last().Status.Should().Be(BackupRunStatus.Succeeded);
    }

    /// <summary>隔天才還原（心跳早就逾時）：一樣要附註，不能只剩一句中斷。</summary>
    [Fact]
    public async Task Restored_HeartbeatAlreadyStale_StillNoted()
    {
        using var app = new BackupApp();
        var (runId, _, setName) = await BackupThenRestore(app);
        app.Time.Advance(TimeSpan.FromDays(1));

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        var old = (await Runs(app)).Single(r => r.Id == runId);
        old.Status.Should().Be(BackupRunStatus.Interrupted);
        old.SetName.Should().Be(setName);
        old.ErrorDetail.Should().Contain("檔案齊全");
    }

    [Theory]
    [InlineData("attachment")]
    [InlineData("database")]
    [InlineData("list")]
    public async Task Restored_SetMissingFiles_NotClaimedComplete(string damaged)
    {
        using var app = new BackupApp();
        var (runId, owner, setName) = await BackupThenRestore(app);
        var set = Path.Combine(app.Root, "sets", setName);
        if (damaged == "attachment") Directory.Delete(Path.Combine(app.Root, "attachments"), recursive: true);
        else if (damaged == "database") await File.AppendAllTextAsync(Path.Combine(set, "database.sqlite"), "x");
        else File.Delete(Path.Combine(set, "attachments.txt"));

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        var old = (await Runs(app)).Single(r => r.Id == runId);
        old.Status.Should().Be(BackupRunStatus.Interrupted);
        old.ErrorDetail.Should().Be("這筆紀錄來自還原的資料庫（快照是在這份備份執行中拍的）。備份位置上這一份缺檔或大小不符，請改用其他份還原。");
        (await AttachmentsLock(app)).Owner.Should().NotBe(owner);
    }

    /// <summary>活著的另一台正在拍快照（滾動部署重疊）：位置上沒有它的清單、心跳新鮮，紀錄與鎖都不能動。位置上有別份的清單也一樣。</summary>
    [Fact]
    public async Task LiveInstance_BeforePublish_NotTouched()
    {
        using var app = new BackupApp();
        var gate = new SnapshotGate();
        Gate(app, gate);
        var first = NewInstance(app).TickAsync(CancellationToken.None);
        await Within(gate.Entered.Task);
        var before = await AttachmentsLock(app);

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        var run = (await Runs(app)).Single();
        run.Status.Should().Be(BackupRunStatus.Running);
        (await AttachmentsLock(app)).Owner.Should().Be(before.Owner).And.Be(run.OwnerInstanceId);
        gate.Release.SetResult();
        await Within(first);
        (await Runs(app)).Single().Status.Should().Be(BackupRunStatus.Succeeded);
    }

    /// <summary>活著的另一台剛發布、還沒寫結果（保留清理中）：位置上已經有它的清單，但它記過快照時間，不能當成還原前的。</summary>
    [Fact]
    public async Task LiveInstance_AfterPublish_NotTouched()
    {
        using var app = new BackupApp();
        BackupRun? seen = null;
        OnPublished(app, async () =>
        {
            await NewInstance(app).TickAsync(CancellationToken.None);
            seen = (await Runs(app)).Single();
        });

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        seen!.Status.Should().Be(BackupRunStatus.Running);
        var done = (await Runs(app)).Single();
        done.Status.Should().Be(BackupRunStatus.Succeeded, done.ErrorDetail);
        done.ErrorDetail.Should().BeNull();
    }
}
