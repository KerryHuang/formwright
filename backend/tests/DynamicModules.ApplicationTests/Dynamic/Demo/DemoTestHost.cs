using DynamicModules.TestSupport;
using DynamicModules.Application;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.AttachmentService;
using DynamicModules.ApplicationTests.Persistence;
using DynamicModules.Persistence;
using DynamicModules.Persistence.Files;
using DynamicModules.Persistence.Seed;
using MediatR;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>Demo 產生器測試用：已種子的測試資料庫（SQLite 或 PostgreSQL）、admin 身分、固定營運時間，最後掛上 AddActingOverrides。</summary>
public sealed class DemoTestHost : IAsyncDisposable
{
    public static readonly DateOnly Today = new(2026, 11, 5);

    private TestDb _db = null!;
    private ServiceProvider _sp = null!;
    internal string AttachmentRoot => _attachmentRoot;

    private readonly string _attachmentRoot = Path.Combine(Path.GetTempPath(), $"dm-demo-att-{Guid.NewGuid():N}");

    public FakeUser User { get; } = new();

    public TestDb Db => _db;

    public IServiceProvider Services => _sp;

    public sealed class FakeUser : ICurrentUser { public string UserId { get; set; } = "admin"; }

    private sealed class FakeTime(DateOnly today) : IBusinessTime
    {
        public DateTime Now => today.ToDateTime(new TimeOnly(10, 0));
        DateOnly IBusinessTime.Today => DateOnly.FromDateTime(Now);
    }

    /// <param name="today">營運時間的今天（10:00）；預設 <see cref="Today"/>。</param>
    /// <param name="configure">在 SP 建好前追加／覆寫註冊（最後註冊者勝出）。</param>
    public static Task<DemoTestHost> CreateAsync(DateOnly? today = null, Action<IServiceCollection>? configure = null) =>
        CreateAsync(today, configure, null);

    internal static async Task<DemoTestHost> CreateAsync(DateOnly? today, Action<IServiceCollection>? configure, DemoSnapshot? snapshot)
    {
        var host = new DemoTestHost
        {
            _db = snapshot is null ? await TestDb.CreateAsync()
                : snapshot.PostgresSource is { } source ? await TestDb.CreateAsync(postgresSource: source)
                : await TestDb.CreateAsync(restore: snapshot.RestoreDatabase),
        };
        // 快照已含種子與產生的資料，附件檔案跟著複製；沒有快照才種子。內建報表同正式啟動流程，在種子後同步（Demo 業務儀表板引用它）
        if (snapshot is null)
        {
            await SeedData.EnsureSeededAsync(host._db.Context);
            await BuiltInReportSync.RunAsync(host._db.Context, (today ?? Today).ToDateTime(new TimeOnly(9, 0)));
        }
        else snapshot.CopyFilesTo(host._attachmentRoot);
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddPersistenceRepositories();
        TestDb.AddProviderServices(services);
        services.AddTestEntities();
        // 單例：共用同一個 DbContext，CachedSystemPolicy 重載時的子 scope 釋放時不會連它一起釋放（由 DisposeAsync 統一釋放）
        services.AddSingleton(host._db.Context);
        services.AddScoped<IWorkSavepoints, EfWorkSavepoints>();
        services.AddSingleton<ICurrentUser>(host.User);
        services.AddSingleton<IBusinessTime>(new FakeTime(today ?? Today));
        services.AddSingleton(new AuthSettings(false));
        services.AddSingleton<DynamicModules.Application.Dynamic.TaskService.ITaskUndoTokens, DynamicModules.ApplicationTests.Dynamic.Tasks.TestTaskUndoTokens>();
        // 情境會在任務上留言（不帶附件），留言的處理器需要附件服務
        services.AddSingleton(new AttachmentSettings(host._attachmentRoot, true, null));
        services.AddSingleton<IAttachmentStore>(new LocalAttachmentStore(host._attachmentRoot));
        services.AddActingOverrides();
        configure?.Invoke(services);
        host._sp = services.BuildServiceProvider();
        return host;
    }

    public Task<TRes> Send<TRes>(IRequest<TRes> request) => _sp.GetRequiredService<IMediator>().Send(request);

    public async ValueTask DisposeAsync()
    {
        await _sp.DisposeAsync();
        await _db.DisposeAsync();
        if (Directory.Exists(_attachmentRoot)) Directory.Delete(_attachmentRoot, recursive: true);
    }
}
