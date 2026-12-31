using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Application.Dynamic.OpsService.Backup;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.Data;
using DynamicModules.Persistence;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 清孤兒附件（寬限 0）與上傳並行（階段 5 設計 R-05）：刪檔前在寫入鎖內重新確認，剛上傳的檔不會被當成孤兒。
/// 包一層附件儲存與模組儲存庫控制順序，讓上傳發生在清掃讀過引用之後；上傳已經提交、檔案寫好還沒提交兩種都測。
/// 儲存回報的檔案時間調早一分鐘：寬限 0 時「剛寫的檔」只差幾毫秒（或儲存體的時鐘慢），不能靠檔案時間擋。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AttachmentSweepRaceTests : IDisposable
{
    private readonly Hooks _hooks = new();
    // 檔案模式才有「寫入交易進行中別人照樣能讀」的正式站行為
    private readonly TestApp _app = new(fileDatabase: true);

    public AttachmentSweepRaceTests() => _app.ExtraServices = s =>
    {
        var inner = (IAttachmentStore)s.Last(d => d.ServiceType == typeof(IAttachmentStore)).ImplementationInstance!;
        s.AddSingleton<IAttachmentStore>(new HookedStore(inner, _hooks));
        var modules = s.Last(d => d.ServiceType == typeof(IModuleRepository)).ImplementationType!;
        s.AddScoped(sp => ModulesProxy.Wrap((IModuleRepository)ActivatorUtilities.CreateInstance(sp, modules), _hooks));
    };

    public void Dispose() => _app.Dispose();

    private sealed class Hooks
    {
        /// <summary>清掃讀過留言與 Logo 的引用、開始掃記錄之前執行（只執行一次）。</summary>
        public Func<Task>? BeforeModules;
        /// <summary>引用都讀完、列舉檔案之前執行（只執行一次）。</summary>
        public Func<Task>? BeforeList;
        public TimeSpan ClockBehind;
        /// <summary>檔案寫好、交易還沒提交時執行。</summary>
        public Func<Task>? AfterSave;
        /// <summary>刪檔前執行；丟例外就是刪不掉。</summary>
        public Action<string>? BeforeDelete;
    }

    private sealed class HookedStore(IAttachmentStore inner, Hooks hooks) : IAttachmentStore
    {
        public async Task<long?> SaveAsync(string id, Stream content, long maxBytes, CancellationToken ct)
        {
            var size = await inner.SaveAsync(id, content, maxBytes, ct);
            if (hooks.AfterSave is { } hook) await hook();
            return size;
        }

        public Stream? OpenRead(string id) => inner.OpenRead(id);
        public bool Delete(string id)
        {
            hooks.BeforeDelete?.Invoke(id);
            return inner.Delete(id);
        }
        public StoredAttachment? Stat(string id) => inner.Stat(id);

        public IReadOnlyList<StoredAttachment> List()
        {
            if (Interlocked.Exchange(ref hooks.BeforeList, null) is { } hook) Task.Run(hook).GetAwaiter().GetResult();
            return [.. inner.List().Select(f => f with { LastWriteUtc = f.LastWriteUtc - hooks.ClockBehind })];
        }
    }

    /// <summary>只在 <see cref="IModuleRepository.ListWithFieldsAsync"/> 前插一個動作，其餘照轉。</summary>
    public class ModulesProxy : DispatchProxy
    {
        private IModuleRepository _inner = null!;
        private Hooks _hooks = null!;

        internal static IModuleRepository Wrap(object inner, object hooks)
        {
            var proxy = Create<IModuleRepository, ModulesProxy>();
            ((ModulesProxy)(object)proxy)._inner = (IModuleRepository)inner;
            ((ModulesProxy)(object)proxy)._hooks = (Hooks)hooks;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IModuleRepository.ListWithFieldsAsync) && Interlocked.Exchange(ref _hooks.BeforeModules, null) is { } hook)
                Task.Run(hook).GetAwaiter().GetResult();
            return method.Invoke(_inner, args);
        }
    }

    private static MultipartFormDataContent Form(string field, string name, byte[] bytes)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        return new MultipartFormDataContent { { file, field, name } };
    }

    /// <summary>清掃列舉檔案時插進一次上傳；<paramref name="uncommitted"/> 時停在「檔案寫好、還沒提交」，讓清掃先列舉、再放行。回清掃的結果。</summary>
    private async Task<JsonElement> SweepDuring(Func<Task<HttpResponseMessage>> upload, bool uncommitted)
    {
        Task<HttpResponseMessage>? running = null;
        _hooks.ClockBehind = TimeSpan.FromMinutes(1);
        _hooks.BeforeList = async () =>
        {
            if (!uncommitted)
            {
                (await upload()).IsSuccessStatusCode.Should().BeTrue();
                return;
            }
            var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _hooks.AfterSave = async () =>
            {
                saved.TrySetResult();
                // 清掃有等寫入鎖的話，要等這裡提交才會往下走；沒有等的話，這段時間足夠它把檔案刪掉
                await Task.Delay(TimeSpan.FromSeconds(1));
            };
            running = Task.Run(upload);
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(30));
        };
        var res = await _app.AsUser().PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null);
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        _hooks.BeforeList.Should().BeNull("上傳要真的插在清掃中間");
        _hooks.AfterSave = null;
        if (uncommitted) (await running!).IsSuccessStatusCode.Should().BeTrue();
        return await JsonOf(res);
    }

    /// <summary>檔案時間準確時的窗口：Logo 的引用已經讀過、還在掃記錄（資料多時要好幾秒）的這段時間換圖。</summary>
    [Fact]
    public async Task Logo_ReplacedWhileRecordsAreScanned_IsKept()
    {
        var next = LogoBytes.Png(20, 20);
        (await _app.AsUser().PostAsync($"{Base}/system/brand/logo?variant=light", Form("file", "a.png", LogoBytes.Png(10, 10)))).EnsureSuccessStatusCode();
        _hooks.BeforeModules = async () =>
        {
            (await _app.AsUser().PostAsync($"{Base}/system/brand/logo?variant=light", Form("file", "b.png", next))).EnsureSuccessStatusCode();
            await Task.Delay(50); // 檔案時間要早於清掃之後才算的「現在」
        };
        (await _app.AsUser().PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null)).EnsureSuccessStatusCode();
        _hooks.BeforeModules.Should().BeNull();
        var res = await _app.AsUser(null).GetAsync($"{Base}/brand/logo?variant=light");
        res.StatusCode.Should().Be(HttpStatusCode.OK, "設定指著的檔不能被清掉");
        (await res.Content.ReadAsByteArrayAsync()).Should().Equal(next);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Logo_ReplacedDuringSweep_IsKept_ReplacedOneIsRemoved(bool uncommitted)
    {
        var admin = _app.AsUser();
        (await admin.PostAsync($"{Base}/system/brand/logo?variant=light", Form("file", "a.png", LogoBytes.Png(10, 10)))).EnsureSuccessStatusCode();
        var next = LogoBytes.Png(20, 20);

        await SweepDuring(() => _app.AsUser().PostAsync($"{Base}/system/brand/logo?variant=light", Form("file", "b.png", next)), uncommitted);

        var res = await _app.AsUser(null).GetAsync($"{Base}/brand/logo?variant=light");
        res.StatusCode.Should().Be(HttpStatusCode.OK, "設定指著的檔不能被清掉");
        (await res.Content.ReadAsByteArrayAsync()).Should().Equal(next);

        // 真正的孤兒還是清得掉
        (await JsonOf(await admin.PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null))).GetProperty("kept").GetInt32().Should().Be(1);
        Directory.GetFiles(_app.AttachmentRoot, "*", SearchOption.AllDirectories).Should().ContainSingle();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordAttachment_UploadedDuringSweep_IsKept(bool uncommitted)
    {
        var admin = _app.AsUser();
        var module = await CreateModule(admin);
        var field = await AddField(admin, module, "attachment");
        await Activate(admin, module);
        var title = await TitleKey(admin, module);
        var id = (await JsonOf(await admin.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values = new Dictionary<string, object> { [title] = "t" } }))).GetProperty("id").GetInt64();

        var swept = await SweepDuring(() => _app.AsUser().PostAsync($"{Base}/records/{id}/attachments/{field.Id}", Form("file", "a.txt", "hello"u8.ToArray())), uncommitted);

        swept.GetProperty("deleted").GetInt32().Should().Be(0);
        var fileId = (await JsonOf(await admin.GetAsync($"{Base}/records/{id}"))).GetProperty("values").GetProperty(field.Key)[0].GetProperty("id").GetString();
        (await admin.GetAsync($"{Base}/records/{id}/attachments/{field.Id}/{fileId}")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommentAttachment_UploadedDuringSweep_IsKept(bool uncommitted)
    {
        var admin = _app.AsUser();
        var task = (await JsonOf(await admin.PostAsJsonAsync($"{Base}/tasks", new { title = "設計稿修改" }))).GetProperty("id").GetInt64();

        var swept = await SweepDuring(() => _app.AsUser().PostAsync($"{Base}/tasks/{task}/comments", Form("files", "a.png", "hello"u8.ToArray())), uncommitted);

        swept.GetProperty("deleted").GetInt32().Should().Be(0);
        Directory.GetFiles(_app.AttachmentRoot, "*", SearchOption.AllDirectories).Should().ContainSingle();
    }

    private string[] Files() => Directory.GetFiles(_app.AttachmentRoot, "*", SearchOption.AllDirectories);

    /// <summary>直接放進儲存、沒有任何引用的檔。</summary>
    private async Task AddOrphans(int count)
    {
        var store = _app.Services.GetRequiredService<IAttachmentStore>();
        for (var i = 0; i < count; i++) await store.SaveAsync(Guid.NewGuid().ToString("N"), new MemoryStream([1]), 10, default);
    }

    /// <summary>#580：一個檔刪不掉（Windows 上正被下載、防毒占住，或唯讀）時，其他孤兒照樣清掉，回應列出沒刪成的數量，放開後下一次清得掉。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndeletableFile_DoesNotStopTheSweep(bool readOnly)
    {
        var admin = _app.AsUser();
        await AddOrphans(5);
        _hooks.ClockBehind = TimeSpan.FromMinutes(1);
        string? stuck = null;
        _hooks.BeforeDelete = id =>
        {
            stuck ??= id;
            if (id == stuck) throw readOnly ? new UnauthorizedAccessException("唯讀") : new IOException("檔案使用中");
        };

        var res = await admin.PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null);

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var swept = await JsonOf(res);
        (swept.GetProperty("deleted").GetInt32(), swept.GetProperty("kept").GetInt32(), swept.GetProperty("failed").GetInt32()).Should().Be((4, 0, 1));
        Path.GetFileName(Files().Should().ContainSingle().Subject).Should().Be(stuck);

        _hooks.BeforeDelete = null;
        swept = await JsonOf(await admin.PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null));
        (swept.GetProperty("deleted").GetInt32(), swept.GetProperty("failed").GetInt32()).Should().Be((1, 0));
    }

    /// <summary>附件互斥鎖過期被備份接手（續鎖落空）：停手回 409，不和備份同時動附件，孤兒留給下一次。</summary>
    [Fact]
    public async Task LockTakenOverByBackup_StopsWithoutDeleting()
    {
        var clock = new Ops.ManualClock(DateTimeOffset.UtcNow);
        var hooked = _app.ExtraServices!;
        _app.ExtraServices = s => { hooked(s); s.AddSingleton<TimeProvider>(clock); };
        await AddOrphans(3);
        _hooks.ClockBehind = TimeSpan.FromMinutes(1);
        _hooks.BeforeList = async () =>
        {
            using var scope = _app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var row = await db.Set<OpsLock>().SingleAsync(l => l.Key == OpsLock.Attachments);
            row.Owner = "backup-other";
            await db.SaveChangesAsync();
            clock.Advance(BackupLimits.Default.LockRenew);
            await Task.Delay(TimeSpan.FromSeconds(1)); // 續鎖在背景跑，等它發現不是持有者
        };

        var res = await _app.AsUser().PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null);

        res.StatusCode.Should().Be(HttpStatusCode.Conflict, await res.Content.ReadAsStringAsync());
        (await res.Content.ReadAsStringAsync()).Should().Contain("backupInProgress");
        Files().Should().HaveCount(3);
    }

    /// <summary>#569：等寫入鎖期間清理的人被撤銷系統管理員，拿到鎖之後不能再刪；一批刪完、下一批之前被撤銷，剩下的也停手。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdminRevokedWhileWaiting_StopsTheRemainingBatches(bool betweenBatches)
    {
        await AddOrphans(betweenBatches ? SweepAttachmentsHandler.BatchSize + 20 : 3);
        using (var scope = _app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            db.Set<AppUser>().Add(new AppUser { UserId = "second", DisplayName = "第二位管理員", IsSystemAdmin = true });
            await db.SaveChangesAsync();
        }
        _hooks.ClockBehind = TimeSpan.FromMinutes(1);
        Task<HttpResponseMessage>? revoke = null;
        Task<HttpResponseMessage> Revoke() => _app.AsUser().PutAsJsonAsync($"{Base}/admin/users/second", new { displayName = "第二位管理員", groupIds = Array.Empty<long>(), isSystemAdmin = false });
        // 第一批：資格檢查已過、還沒拿到寫入鎖；兩批之間：第一批占著鎖時排進去，放開後先做
        if (!betweenBatches) _hooks.BeforeList = () => revoke = Revoke();
        else _hooks.BeforeDelete = _ =>
        {
            if (revoke is not null) return;
            revoke = Task.Run(Revoke);
            WaitUntilQueued();
        };

        var res = await _app.AsUser("second").PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null);

        (await revoke!).StatusCode.Should().Be(HttpStatusCode.OK);
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        Files().Should().HaveCount(betweenBatches ? 20 : 3);
        _app.Logs.Entries.Should().ContainSingle(e => e.Message.Contains("sweep stopped"), "回應是 403，已刪幾個檔只有記錄裡看得到")
            .Which.Message.Should().Contain($"{(betweenBatches ? SweepAttachmentsHandler.BatchSize : 0)} files already deleted");
        // 停手後鎖有放開：資格還在的人照常清得完
        _hooks.BeforeDelete = null;
        (await JsonOf(await _app.AsUser().PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null))).GetProperty("deleted").GetInt32().Should().Be(betweenBatches ? 20 : 3);
    }

    /// <summary>等到真的有寫入排進寫入閘門（先進先出）才往下做；固定等幾百毫秒在機器忙時會來不及排，清掃就先做完了。</summary>
    private void WaitUntilQueued()
    {
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var connection = db.Database.GetConnectionString()!;
        var gate = db.Database.IsSqlite() ? WriteGate.For(connection)! : WriteGate.ForKey(connection);   // PostgreSQL 以連線字串為鍵
        var waiters = (System.Collections.ICollection)typeof(WriteGate).GetField("_waiters", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(gate)!;
        SpinWait.SpinUntil(() => waiters.Count > 0, TimeSpan.FromSeconds(20)).Should().BeTrue("要有寫入在排隊，才測得到兩批之間讓它先做");
    }

    /// <summary>#580：候選超過一批時中途放開寫入鎖，排隊的寫入先做；它讓後面批次的檔變成被引用，那一批在自己的鎖內重讀就會留下來。</summary>
    [Fact]
    public async Task BetweenBatches_WaitingWriteGoesFirst_AndItsReferenceIsSeen()
    {
        await AddOrphans(SweepAttachmentsHandler.BatchSize + 20);
        _hooks.ClockBehind = TimeSpan.FromMinutes(1);
        Task<string>? writer = null;
        _hooks.BeforeDelete = _ =>
        {
            if (writer is not null) return;
            writer = Task.Run(async () =>
            {
                using var scope = _app.Services.CreateScope();
                await using var tx = await scope.ServiceProvider.GetRequiredService<DynamicModules.Application.Common.ITransactionManager>().BeginAsync(default);
                var next = Path.GetFileName(Files()[0]);
                await scope.ServiceProvider.GetRequiredService<ISystemSettingRepository>().SetAsync(DynamicModules.Domain.Entities.Dynamic.SystemSetting.BrandLogoLight, next, default);
                await scope.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(default);
                await tx.CommitAsync(default);
                return next;
            });
            WaitUntilQueued();
        };

        var swept = await JsonOf(await _app.AsUser().PostAsync($"{Base}/attachments/sweep?graceMinutes=0", null));

        var referenced = await writer!;
        (swept.GetProperty("deleted").GetInt32(), swept.GetProperty("kept").GetInt32()).Should().Be((SweepAttachmentsHandler.BatchSize + 19, 1));
        Files().Select(Path.GetFileName).Should().Equal(referenced);
    }
}
