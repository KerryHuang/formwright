using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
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
        public bool Delete(string id) => inner.Delete(id);
        public StoredAttachment? Stat(string id) => inner.Stat(id);

        public IReadOnlyList<StoredAttachment> List()
        {
            if (Interlocked.Exchange(ref hooks.BeforeList, null) is { } hook) Task.Run(hook).GetAwaiter().GetResult();
            return [.. inner.List().Select(f => f with { LastWriteUtc = f.LastWriteUtc - hooks.ClockBehind })];
        }
    }

    /// <summary>只在 <see cref="IModuleRepository.ListAsync"/> 前插一個動作，其餘照轉。</summary>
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
            if (method!.Name == nameof(IModuleRepository.ListAsync) && Interlocked.Exchange(ref _hooks.BeforeModules, null) is { } hook)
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
}
