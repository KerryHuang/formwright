using System.Net;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.OpsService;
using DynamicModules.Application.Dynamic.OpsService.Backup;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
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
        await Attach(app, "restore");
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

    /// <summary>
    /// 附件池照完整路徑認（attachments/ab/cd/id），和還原步驟取檔的方式一致：放錯目錄、編號格式不對、行數和清單不符都不算齊全；
    /// 正確位置之外多一個同名檔不影響。
    /// </summary>
    [Theory]
    [InlineData("misplaced", false)]
    [InlineData("duplicate", true)]
    [InlineData("badId", false)]
    [InlineData("countMismatch", false)]
    public async Task Restored_PoolCheckedByFullPath(string layout, bool complete)
    {
        using var app = new BackupApp();
        var (runId, _, setName) = await BackupThenRestore(app);
        var set = Path.Combine(app.Root, "sets", setName);
        var pool = Path.Combine(app.Root, "attachments");
        var file = Directory.GetFiles(pool, "*", SearchOption.AllDirectories).Single();
        var id = Path.GetFileName(file);
        if (layout == "misplaced") File.Move(file, Path.Combine(pool, id));
        else if (layout == "duplicate") File.Copy(file, Path.Combine(pool, id));
        else if (layout == "badId")
        {
            Directory.CreateDirectory(Path.Combine(pool, "ab", "cd"));
            File.Move(file, Path.Combine(pool, "ab", "cd", "abcd"));
            await RewriteList(set, "abcd\t7\n", count: 1);
        }
        else await RewriteList(set, $"{id}\t7\n", count: 2);

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        var old = (await Runs(app)).Single(r => r.Id == runId);
        old.Status.Should().Be(BackupRunStatus.Interrupted);
        old.ErrorDetail.Should().Contain(complete ? "檔案齊全" : "缺檔或大小不符");
    }

    /// <summary>附件池裡放錯目錄的檔不算已備份：下一份要複製到正確位置，不能清單列了、還原卻找不到。</summary>
    [Fact]
    public async Task MisplacedPoolFile_CopiedAgainToProperPath()
    {
        using var app = new BackupApp();
        var id = await Attach(app, "restore");
        await Worker(app).TickAsync(CancellationToken.None);
        var proper = Path.Combine(app.Root, "attachments", id[..2], id[2..4], id);
        File.Move(proper, Path.Combine(app.Root, "attachments", id));
        (await app.AsUser().PostAsync($"{Base}/backups", null)).StatusCode.Should().Be(HttpStatusCode.Accepted);

        await Within(Worker(app).TickAsync(CancellationToken.None));

        var second = (await Runs(app)).Last();
        second.Status.Should().Be(BackupRunStatus.Succeeded, second.ErrorDetail);
        second.NewAttachmentCount.Should().Be(1);
        File.Exists(proper).Should().BeTrue();
    }

    /// <summary>
    /// 清單讀得進來但缺必要欄位、檔名不對，或整份被截斷：判不出來。心跳新鮮時什麼都不動；逾時後照既有流程中斷（不附說明），
    /// 這一輪的其他工作照常跑完。
    /// </summary>
    [Theory]
    [InlineData("noDatabase")]
    [InlineData("noDatabaseFile")]
    [InlineData("noDatabaseBytes")]
    [InlineData("wrongDatabaseFile")]
    [InlineData("noAttachments")]
    [InlineData("noListHash")]
    [InlineData("wrongListName")]
    [InlineData("unknownFormat")]
    [InlineData("truncated")]
    public async Task Restored_UnusableManifest_FallsBackToHeartbeat(string damage)
    {
        using var app = new BackupApp();
        var (runId, owner, setName) = await BackupThenRestore(app);
        var path = Path.Combine(app.Root, "sets", setName, "manifest.json");
        var text = await File.ReadAllTextAsync(path);
        var json = JsonNode.Parse(text)!.AsObject();
        var database = json["database"]!.AsObject();
        var attachments = json["attachments"]!.AsObject();
        switch (damage)
        {
            case "noDatabase": json.Remove("database"); break;
            case "noDatabaseFile": database.Remove("file"); break;
            case "noDatabaseBytes": database.Remove("bytes"); break;
            case "wrongDatabaseFile": database["file"] = "other.sqlite"; break;
            case "noAttachments": json.Remove("attachments"); break;
            case "noListHash": attachments.Remove("listSha256"); break;
            case "wrongListName": attachments["list"] = "other.txt"; break;
            case "unknownFormat": json["formatVersion"] = 99; break;
        }
        await File.WriteAllTextAsync(path, damage == "truncated" ? text[..(text.Length / 2)] : json.ToJsonString());

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        (await Runs(app)).Single().Status.Should().Be(BackupRunStatus.Running);
        (await AttachmentsLock(app)).Owner.Should().Be(owner);

        app.Time.Advance(TimeSpan.FromMinutes(31));   // 心跳逾時，鎖也到期，重排的那份不必等
        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        var old = (await Runs(app)).Single(r => r.Id == runId);
        old.Status.Should().Be(BackupRunStatus.Interrupted);
        old.SetName.Should().BeNull();
        old.ErrorDetail.Should().BeNull();
    }

    /// <summary>
    /// 交錯：第一次讀到沒有快照時間之後、重讀之前，活著的持有者記下快照時間並發布清單。重讀看到快照時間就收手，紀錄與鎖都不動。
    /// </summary>
    [Fact]
    public async Task LiveOwnerPublishesBetweenReads_NotInterrupted_LockKept()
    {
        using var app = new BackupApp();
        var hooks = Hook(app);
        var (runId, owner, setName) = await BackupThenRestore(app);
        var set = Path.Combine(app.Root, "sets", setName);
        var unpublished = Path.Combine(app.Root, "unpublished");
        Directory.Move(set, unpublished);
        var published = false;
        hooks.BeforeList = async prefix =>
        {
            if (prefix != BackupRetention.SetsPrefix || published) return;
            published = true;
            await using var scope = app.Services.CreateAsyncScope();
            (await scope.ServiceProvider.GetRequiredService<IBackupRepository>()
                .RecordSnapshotAsync(runId, owner, app.Time.GetUtcNow().UtcDateTime, "dev", "m", 1, CancellationToken.None)).Should().BeTrue();
            Directory.Move(unpublished, set);
        };

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        published.Should().BeTrue();
        var run = (await Runs(app)).Single();
        run.Status.Should().Be(BackupRunStatus.Running);
        run.SetName.Should().BeNull();
        (await AttachmentsLock(app)).Owner.Should().Be(owner);
    }

    /// <summary>檢查途中（重讀之後、放鎖之前）鎖換了持有者：只放原持有者的鎖，新持有者的不動。</summary>
    [Fact]
    public async Task LockChangesHandsDuringCheck_NewHolderKept()
    {
        using var app = new BackupApp();
        var hooks = Hook(app);
        var (runId, _, _) = await BackupThenRestore(app);
        var now = app.Time.GetUtcNow().UtcDateTime;
        await using (var scope = app.Services.CreateAsyncScope())
        {
            // 今天的時段已經做過：中斷之後同一輪不重排（重排的那份會等這把鎖）
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var restored = await db.Set<BackupRun>().AsNoTracking().SingleAsync();
            db.Set<BackupRun>().Add(new BackupRun
            {
                RunKey = Guid.NewGuid().ToString("N"), Trigger = BackupTrigger.Schedule, ScheduleSlot = restored.ScheduleSlot,
                LocationId = restored.LocationId, Status = BackupRunStatus.Succeeded, QueuedUtc = now, StartedUtc = now, SnapshotUtc = now,
                FinishedUtc = now, StoreKind = "local", Provider = "sqlite",
            });
            await db.SaveChangesAsync();
        }
        var takenOver = false;
        hooks.BeforeOpen = async file =>
        {
            if (!file.EndsWith(BackupManifest.AttachmentListName, StringComparison.Ordinal)) return;
            takenOver = true;
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var held = await db.Set<OpsLock>().SingleAsync(l => l.Key == OpsLock.Attachments);
            held.Owner = "sweep-new";
            await db.SaveChangesAsync();
        };

        await Within(NewInstance(app).TickAsync(CancellationToken.None));

        takenOver.Should().BeTrue();
        (await Runs(app)).Single(r => r.Id == runId).Status.Should().Be(BackupRunStatus.Interrupted);
        (await AttachmentsLock(app)).Owner.Should().Be("sweep-new");
    }

    private static async Task<string> Attach(TestApp app, string text)
    {
        var id = Guid.NewGuid().ToString("N");
        using var content = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text));
        (await app.Services.GetRequiredService<IAttachmentStore>().SaveAsync(id, content, 1_000_000, CancellationToken.None)).Should().NotBeNull();
        return id;
    }

    /// <summary>改附件清單，清單雜湊與附件數一起改，只留下要測的那個毛病。</summary>
    private static async Task RewriteList(string set, string list, int count)
    {
        var listPath = Path.Combine(set, BackupManifest.AttachmentListName);
        await File.WriteAllTextAsync(listPath, list);
        var manifestPath = Path.Combine(set, BackupManifest.FileName);
        var json = JsonNode.Parse(await File.ReadAllTextAsync(manifestPath))!;
        json["attachments"]!["listSha256"] = await BackupManifest.Sha256Async(listPath, CancellationToken.None);
        json["attachments"]!["count"] = count;
        await File.WriteAllTextAsync(manifestPath, json.ToJsonString());
    }

    /// <summary>在備份儲存的列檔、開檔之前插一段，用來排出固定的交錯時序。要在第一次取用 <c>app.Services</c> 之前掛。</summary>
    private static StoreHooks Hook(TestApp app)
    {
        var hooks = new StoreHooks();
        app.ExtraServices = s =>
        {
            var real = s.Single(d => d.ServiceType == typeof(IBackupStore));
            s.Remove(real);
            s.AddSingleton<IBackupStore>(sp => new HookedStore((IBackupStore)real.ImplementationFactory!(sp), hooks));
        };
        return hooks;
    }

    private sealed class StoreHooks
    {
        public Func<string, Task> BeforeList { get; set; } = _ => Task.CompletedTask;
        public Func<string, Task> BeforeOpen { get; set; } = _ => Task.CompletedTask;
    }

    private sealed class HookedStore(IBackupStore inner, StoreHooks hooks) : IBackupStore
    {
        public string Kind => inner.Kind;
        public string DisplayLocation => inner.DisplayLocation;
        public bool Isolated => inner.Isolated;
        public bool CanDelete => inner.CanDelete;
        public string? LocalRoot => inner.LocalRoot;
        public Task<bool> ExistsAsync(string path, CancellationToken ct) => inner.ExistsAsync(path, ct);
        public Task PutAsync(string path, Stream content, CancellationToken ct) => inner.PutAsync(path, content, ct);
        public async Task<Stream?> OpenReadAsync(string path, CancellationToken ct)
        {
            await hooks.BeforeOpen(path);
            return await inner.OpenReadAsync(path, ct);
        }
        public async Task<IReadOnlyList<BackupObject>> ListAsync(string prefix, CancellationToken ct)
        {
            await hooks.BeforeList(prefix);
            return await inner.ListAsync(prefix, ct);
        }
        public Task DeleteAsync(string path, CancellationToken ct) => inner.DeleteAsync(path, ct);
        public string PrepareStaging(string runKey) => inner.PrepareStaging(runKey);
        public Task PublishAsync(string runKey, string setName, CancellationToken ct) => inner.PublishAsync(runKey, setName, ct);
        public void ClearStaging(string? runKey = null, string? keepRunKey = null) => inner.ClearStaging(runKey, keepRunKey);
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
