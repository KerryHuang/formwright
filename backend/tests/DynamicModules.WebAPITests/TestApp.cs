using System.Globalization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Data;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Domain.Policies;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using DynamicModules.Persistence.Postgres;
using DynamicModules.Persistence.Seed;
using DynamicModules.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace DynamicModules.WebAPITests;

/// <summary>
/// 測試主機。預設共用 SQLite in-memory，靠一條保持開啟的連線維持資料庫存活；<c>FORMWRIGHT_TEST_DB=postgres</c> 時改用
/// PostgreSQL 測試伺服器上從樣板複製的一個資料庫（PostgreSQL provider 設計 §6.2、§6.3），<c>Database:Provider=Postgres</c>，
/// 走 Program 的正式註冊（AddPostgresDatabase），Dispose 時刪掉資料庫。
/// </summary>
public class TestApp : WebApplicationFactory<Program>
{
    private readonly SqliteConnection? _keepAlive;
    /// <summary>PostgreSQL 模式下由這個主機建立、Dispose 時要刪掉的資料庫；接別人的庫（sharedConnectionString）時是 false。</summary>
    private readonly bool _ownsPostgresDatabase;
    /// <summary>SQLite 模式下資料庫是這個主機建立的、Dispose 時要放掉它的連線池；接別人的庫（sharedConnectionString）時是 false。</summary>
    private readonly bool _ownsSqliteDatabase;
    private readonly string _connectionString;
    private readonly string? _databaseFile;

    /// <summary>fileDatabase 模式的資料庫檔路徑；否則為 null。</summary>
    internal string? DatabaseFile => _databaseFile;

    internal string ConnectionString => _connectionString;

    private readonly bool _seedDemoPeople;
    private readonly bool _realAuth;

    public TestApp() : this(true) { }

    // internal：xUnit 的 class fixture 只認 public 建構函式，不會拿它去解析參數
    /// <param name="seedDemoPeople">host 建好後補上示範人員（sales01 等）；Demo 產生器的測試要設 false，否則會衝突。</param>
    /// <param name="realAuth">true 走真實 cookie 登入；false 以 X-User 標頭驗證（TestAuthHandler），並解除 admin 的強制改密碼。</param>
    /// <param name="fileDatabase">改用暫存檔 SQLite（Dispose 時刪除）。共用快取的 in-memory 資料庫在寫入交易進行中會讓其他連線讀同一張表時噴 table is locked，檔案模式才是正式站的行為。PostgreSQL 模式本來就是真的多連線，忽略這個參數。</param>
    /// <param name="sharedConnectionString">接上另一個 TestApp 的資料庫（對方必須還活著），用來測「重新啟動」時的行為。</param>
    internal TestApp(bool seedDemoPeople = true, bool realAuth = false, bool fileDatabase = false, string? sharedConnectionString = null)
    {
        _seedDemoPeople = seedDemoPeople;
        _sharedDatabase = sharedConnectionString is not null;
        _writeCounter = new WriteCounter(CountForeignWrite);
        _realAuth = realAuth;
        Ops.StallDiagnostics.LatencyTrace.EnsureStarted();
        if (TestDatabase.IsPostgres)
        {
            _ownsPostgresDatabase = sharedConnectionString is null;
            _connectionString = sharedConnectionString ?? PostgresTestServer.CreateDatabase();
            return;
        }
        if (sharedConnectionString is not null) _connectionString = sharedConnectionString;
        else if (fileDatabase)
        {
            _databaseFile = Path.Combine(Path.GetTempPath(), $"dm-test-{Guid.NewGuid():N}.db");
            _connectionString = $"Data Source={_databaseFile}";
        }
        else _connectionString = $"Data Source=file:test{Guid.NewGuid():N}?mode=memory&cache=shared";
        _ownsSqliteDatabase = sharedConnectionString is null;
        _keepAlive = new SqliteConnection(_connectionString);
        _keepAlive.Open();
        // 從已 migrate 的範本整份複製（host 啟動時的 MigrateAsync 只剩檢查歷程）；接別人的庫時對方已經有資料，不覆蓋
        if (sharedConnectionString is null) MigratedDatabaseTemplate.RestoreInto(_keepAlive);
    }

    /// <summary>附件的本機儲存根目錄（每個 TestApp 一個，Dispose 時刪除），測試可直接檢查磁碟上有什麼。</summary>
    internal string AttachmentRoot { get; } = Path.Combine(Path.GetTempPath(), $"dm-att-{Guid.NewGuid():N}");

    /// <summary>
    /// Data Protection 金鑰目錄（每個 TestApp 一個空目錄，Dispose 時刪除）：預設就有設，金鑰「落地」，雙因素可以綁定、也不會每個主機都開
    /// <c>infra.keysNotPersisted</c>（帳號安全設計 §19 複審建議 A）。要測金鑰不落地時在 <see cref="Settings"/> 把 <c>DataProtection:KeysDirectory</c> 設成空字串；
    /// 重新啟動（sharedConnectionString）的主機用新的空目錄，等於「換一套金鑰」。
    /// </summary>
    internal string KeysRoot { get; set; } = Path.Combine(Path.GetTempPath(), $"dm-keys-{Guid.NewGuid():N}");

    /// <summary>額外的設定值（如 Attachments:MaxBytes）；須在 host 啟動前指定。</summary>
    internal Dictionary<string, string?> Settings { get; } = new();

    /// <summary>可設定的假時鐘；預設是真實時間，測試需要固定日期時再指定 Now。</summary>
    public FakeBusinessTime Clock { get; } = new();

    /// <summary>鎖定判斷用的假時鐘（TimeProvider）；與 Clock（業務時間）無關。</summary>
    internal FakeTimeProvider Time { get; } = new();

    /// <summary>啟動時的 Auth:InitialAdminPassword；設成 null 代表沒設環境變數。須在 host 啟動前指定。</summary>
    internal string? InitialAdminPassword { get; set; } = "initial-pass-1";

    internal TestLogSink Logs { get; } = new();

    private long _bodyBytesRead;

    /// <summary>自上次 <see cref="ResetBodyCount"/> 起，伺服器從請求主體讀走的位元組數（用來證明被拒絕的請求沒有被整個收進來）。</summary>
    internal long BodyBytesRead => Interlocked.Read(ref _bodyBytesRead);

    internal void ResetBodyCount() => Interlocked.Exchange(ref _bodyBytesRead, 0);

    private void AddBodyCounter(long n) => Interlocked.Add(ref _bodyBytesRead, n);

    private sealed class CountingBodyFilter(TestApp app) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => builder =>
        {
            builder.Use(async (context, nextMiddleware) =>
            {
                context.Request.Body = new CountingStream(context.Request.Body, app.AddBodyCounter);
                // 快照用：帶開啟標頭的請求是快照機制自己發的開啟動作，它造成的寫入不算「別人的寫入」（AsyncLocal 只在這個請求的流程內）
                var own = app.IsActiveOpenToken(context.Request.Headers[OpenTagHeader].ToString());
                if (!own && !HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method)) app.CountForeignWrite();
                var previous = InOpenRequest.Value;
                InOpenRequest.Value = own;
                try { await nextMiddleware(); }
                finally { InOpenRequest.Value = previous; }
            });
            next(builder);
        };
    }

    private sealed class CountingStream(Stream inner, Action<long> onRead) : Stream
    {
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) { var n = inner.Read(buffer, offset, count); onRead(n); return n; }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            var n = await inner.ReadAsync(buffer, ct);
            onRead(n);
            return n;
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) =>
            ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>
    /// 強制雙因素用程式出廠值（選用模式但系統管理員強制，帳號安全設計 §8.7）。預設 false：測試主機把 <c>auth.twoFactorRequireAdmins</c> 的部署出廠值設成否，
    /// 既有測試的 admin 不必先綁定雙因素；測強制政策的類別設 true。要在第一次用到 host 之前設定。
    /// </summary>
    internal bool TwoFactorFactoryPolicy { get; set; }

    /// <summary>在 <c>ConfigureServices</c> 末尾執行的服務替換（要在第一次用到 host 之前設定；例如把簽核擋門換成開啟版）。預設 null，既有測試不受影響。</summary>
    internal Action<IServiceCollection>? ExtraServices { get; set; }

    /// <summary>
    /// 請求的連線來源（MCP 測試要本機位址與埠，TestServer 沒有）。只填連線資訊，不換服務、不寫資料，所以還能用快照；有沒有設定進快照鍵，不和預設主機共用。
    /// 要在第一次用到 host 之前設定。
    /// </summary>
    internal IStartupFilter? ConnectionSource { get; init; }

    /// <summary>
    /// PostgreSQL 的「無鎖模式」（PostgreSQL provider 設計 §5.6、§7，主控判斷 T4）：把寫入設定換成 <see cref="PostgresWriteSettings.Unserialized"/>，
    /// 閘門與全庫鎖都不做事，同一行程的兩個排程器實例才是真的同時。要在第一次用到 host 之前設定；SQLite 模式沒有作用。
    /// </summary>
    internal bool WithoutWriteSerialization { get; init; }

    /// <summary>額外的 EF 攔截器（例如模擬資料庫唯讀、提交後丟例外）；須在 host 啟動前加入。</summary>
    internal List<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor> Interceptors { get; } = [];

    // ---- 應用程式快照（AppSnapshots）用：判斷這個主機從啟動到現在是不是只做過「開啟動作」 ----

    private long _foreignWrites;
    private readonly WriteCounter _writeCounter;
    private bool _hostStarted;
    private long _startupForeignMark;

    /// <summary>快照機制發出的開啟請求都帶這個標頭，值是每個開啟動作隨機產生、登記在主機上的權杖；伺服器只有在值等於進行中的權杖時，才把那個請求內的寫入歸給開啟動作。</summary>
    internal const string OpenTagHeader = "X-Snapshot-Open";

    private static readonly AsyncLocal<bool> InOpenRequest = new();

    private volatile string? _activeOpenToken;

    /// <summary>目前進行中的開啟動作登記的權杖；沒有進行中的開啟就是 null。標頭值必須等於它才歸屬給開啟動作。</summary>
    internal string? ActiveOpenToken { get => _activeOpenToken; set => _activeOpenToken = value; }

    private bool IsActiveOpenToken(string value) => value.Length > 0 && _activeOpenToken is { } token && string.Equals(value, token, StringComparison.Ordinal);

    private void CountForeignWrite()
    {
        if (!InOpenRequest.Value) Interlocked.Increment(ref _foreignWrites);
    }

    /// <summary>
    /// 到目前為止「不屬於快照開啟動作」的寫入累計：非 GET／HEAD 請求，加上任何經 EF 送出、不是純讀取的命令
    /// （SaveChanges、ExecuteUpdate、ExecuteDelete、raw SQL；拿不準是不是讀一律算寫）。
    /// 不涵蓋測試自己開連線繞過 EF 直接寫資料庫——那種測試要自己避免與快照併用（見 docs/ai/testing.md）。
    /// </summary>
    internal long ForeignWriteMark => Interlocked.Read(ref _foreignWrites);

    /// <summary>命令文字算不算寫入（拿不準算寫）；給守衛測試用。</summary>
    internal static bool IsWriteCommand(string text) => WriteCounter.IsWrite(text);

    private sealed class WriteCounter(Action count) : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        /// <summary>第一個字必須是這些讀取或交易控制字之一；EXPLAIN 不在內（EXPLAIN ANALYZE UPDATE 會真的寫）。</summary>
        private static readonly string[] Reads = ["SELECT", "PRAGMA", "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT", "RELEASE", "SHOW", "SET"];

        private static readonly System.Text.RegularExpressions.Regex WriteWords = new(
            @"\b(INSERT|UPDATE|DELETE|MERGE|UPSERT|REPLACE|CREATE|DROP|ALTER|TRUNCATE|GRANT|REVOKE|COPY|VACUUM|REINDEX|ATTACH|DETACH)\b",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        private static readonly System.Text.RegularExpressions.Regex Comments = new(@"--[^\n]*|/\*.*?\*/",
            System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        /// <summary>
        /// 去掉註解、轉大寫後：多陳述式（分號後還有內容）、第一個字不是已知讀取／交易控制字、或任何位置出現寫入關鍵字（單字邊界）都算寫。
        /// 誤判成寫只會讓快照退回真開，所以寧可多算（例如字串常值裡出現 UPDATE）。
        /// </summary>
        internal static bool IsWrite(string text)
        {
            var t = Comments.Replace(text, " ").ToUpperInvariant().Trim().TrimEnd(';').Trim();
            if (t.Length == 0 || t.Contains(';')) return true;
            var first = t.Split([' ', '\t', '\r', '\n', '('], 2)[0];
            if (!Reads.Contains(first)) return true;
            return WriteWords.IsMatch(t);
        }

        private System.Data.Common.DbCommand Seen(System.Data.Common.DbCommand command)
        {
            if (IsWrite(command.CommandText)) count();
            return command;
        }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> NonQueryExecuting(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        { Seen(command); return result; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        { Seen(command); return ValueTask.FromResult(result); }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        { Seen(command); return result; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result,
            CancellationToken cancellationToken = default)
        { Seen(command); return ValueTask.FromResult(result); }

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> ScalarExecuting(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result)
        { Seen(command); return result; }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object>> ScalarExecutingAsync(System.Data.Common.DbCommand command,
            Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<object> result,
            CancellationToken cancellationToken = default)
        { Seen(command); return ValueTask.FromResult(result); }
    }

    /// <summary>以開啟標頭（admin）發請求的 client：只給快照機制真的開應用程式時用。</summary>
    internal HttpClient CreateOpenClient(string token)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-User", "admin");
        client.DefaultRequestHeaders.Add(OpenTagHeader, token);
        return client;
    }

    /// <summary>主機啟動完成（含示範人員種子）當下的 <see cref="ForeignWriteMark"/>；與目前值相同代表啟動後除了快照開啟動作沒人寫過資料。</summary>
    internal long StartupForeignMark => _startupForeignMark;

    /// <summary>主機是否已啟動（第一次用到 Services／Client 之後）。</summary>
    internal bool HostStarted => _hostStarted;

    /// <summary>每個主機一份的快照進度，只給 <see cref="AppSnapshots"/> 用。</summary>
    internal AppSnapshots.HostState SnapshotState { get; } = new();

    private DateTime? _startupClock;

    /// <summary>快照鍵的主機部分：主機啟動時與現在的固定時鐘值（真實時間是空的）。啟動種子與開啟寫進去的日期跟著它走。</summary>
    internal string SnapshotClockKey => string.Create(CultureInfo.InvariantCulture, $"@{_startupClock:O}|{Clock.Fixed:O}{(ConnectionSource is null ? "" : "|" + ConnectionSource.GetType().Name)} ");

    /// <summary>把 <paramref name="write"/> 的寫入歸給開啟動作；只給 <see cref="AppSnapshots.OwnWrite"/> 用。</summary>
    internal static void AsOpenWrite(Action write)
    {
        var previous = InOpenRequest.Value;
        InOpenRequest.Value = true;
        try { write(); }
        finally { InOpenRequest.Value = previous; }
    }

    /// <summary>
    /// 能不能把資料庫換成預先開好應用程式的快照：只有「預設樣貌」的主機才行——記憶體庫、示範人員已種、X-User 驗證、沒有任何設定、
    /// 服務替換、攔截器，也不是接別人的庫。這些任一項會改變開啟過程寫進資料庫的內容或行為，快照就不等於真的開一次。
    /// 固定時鐘可以：時鐘值進快照鍵（<see cref="SnapshotClockKey"/>，#603）。
    /// </summary>
    internal bool SnapshotShaped => _seedDemoPeople && !_realAuth && _databaseFile is null && !_sharedDatabase
        && Settings.Count == 0 && ExtraServices is null && Interceptors.Count == 0
        && InitialAdminPassword == "initial-pass-1" && !TwoFactorFactoryPolicy && !WithoutWriteSerialization;

    private bool _sharedDatabase;

    /// <summary>把這個主機的資料庫內容複製成快照（SQLite：記憶體庫；PostgreSQL：另一個不連線的來源庫）。</summary>
    internal async Task<AppSnapshots.Stored> CaptureSnapshotAsync(string[] json)
    {
        if (TestDatabase.IsPostgres)
        {
            var source = await PostgresTestServer.CloneDatabaseAsync(_connectionString);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { PostgresTestServer.DropDatabase(source); } catch { /* 盡力而為 */ } };
            return new AppSnapshots.Stored(null, source, json);
        }
        var copy = new SqliteConnection("DataSource=:memory:");
        copy.Open();
        lock (_keepAlive!) _keepAlive.BackupDatabase(copy);
        return new AppSnapshots.Stored(copy, null, json);
    }

    /// <summary>把資料庫整份換成快照的內容（主機照常運作、沒有進行中的請求）。</summary>
    internal async Task RestoreSnapshotAsync(AppSnapshots.Stored stored)
    {
        if (TestDatabase.IsPostgres)
        {
            await PostgresTestServer.ReplaceDatabaseAsync(_connectionString, stored.PostgresSource!);
            return;
        }
        lock (stored.Sqlite!) lock (_keepAlive!) stored.Sqlite.BackupDatabase(_keepAlive);
    }

    /// <summary>登記 AsUser 發出的 client 屬於哪個主機，讓只拿到 HttpClient 的測試工具（InventoryRig）找得回主機。</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<HttpClient, TestApp> ClientOwners = new();

    internal static TestApp? OwnerOf(HttpClient client) => ClientOwners.TryGetValue(client, out var app) ? app : null;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseSetting("ConnectionStrings:Dynamic", _connectionString);
        if (TestDatabase.IsPostgres)
        {
            builder.UseSetting("Database:Provider", "Postgres");
            // 全套在 PostgreSQL 上平行跑時，測試容器是所有測試主機共用的瓶頸，開應用程式這類長交易會讓同庫排隊的寫入等超過正式預設的 30 秒；
            // 測試只驗正確性，等鎖上限放寬（要測忙碌的案例在下面的 Settings 自己設回小值）
            builder.UseSetting("Database:LockTimeoutSeconds", PostgresLockTimeoutSeconds.ToString(CultureInfo.InvariantCulture));
        }
        builder.UseSetting("Attachments:Root", AttachmentRoot);
        builder.UseSetting("DataProtection:KeysDirectory", KeysRoot);
        // 背景排程器預設不跑：否則每個測試主機一啟動就補通知，改到既有測試的通知筆數；排程測試自己建 JobRunner 呼叫 TickAsync
        builder.UseSetting("Ops:Scheduler:Enabled", "false");
        // 看門狗的背景迴圈同理不跑；收件匣 flush 不看這個開關，在下面拿掉它的 hosted service。維運測試直接呼叫 OpsWatchdog.TickAsync、IncidentInboxDrain.FlushAsync
        builder.UseSetting("Ops:Watchdog:Enabled", "false");
        // 帳號信寄送服務（hosted service）同理不跑；寄信測試直接呼叫 AccountMailDispatcher 跑一輪，要測即時喚醒的在 Settings 打開
        builder.UseSetting("Mail:Delivery:Enabled", "false");
        foreach (var (key, value) in Settings) builder.UseSetting(key, value);
        // 空字串覆蓋 appsettings.Development.json 的開發用密碼，代表「沒設」
        builder.UseSetting("Auth:InitialAdminPassword", InitialAdminPassword ?? "");
        builder.ConfigureLogging(l =>
        {
            l.AddProvider(Logs);
            // 2xx 的請求結束行是 Debug；provider 專屬規則優先於 appsettings 的 Default: Information
            l.AddFilter<TestLogSink>("DynamicModules.WebAPI.Ops", LogLevel.Debug);
            // Development 設定會把每條 EF SQL 以 Information 寫進 stdout／trx（一個類別數百 MB）並被 TestLogSink 收進記憶體；沒有測試斷言 SQL log，測試主機只留 Warning 以上
            l.AddFilter("Microsoft.EntityFrameworkCore.Database.Command", LogLevel.Warning);
            l.AddFilter("Microsoft.EntityFrameworkCore.Migrations", LogLevel.Warning);
        });
        builder.ConfigureServices(s =>
        {
            s.AddSingleton<IStartupFilter>(new CountingBodyFilter(this));
            if (ConnectionSource is not null) s.AddSingleton(ConnectionSource);
            foreach (var d in s.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType == typeof(DynamicModules.WebAPI.Setup.MaintenanceGatedHostedService<DynamicModules.WebAPI.Ops.IncidentInboxFlusher>)).ToList())
                s.Remove(d);
            s.AddTestEntities();
            if (!TwoFactorFactoryPolicy && s.LastOrDefault(d => d.ServiceType == typeof(PolicyEnvironmentDefaults))?.ImplementationInstance is PolicyEnvironmentDefaults defaults)
            {
                // 照抄每項目前的出廠值（含部署設定），只把「選用時強制系統管理員」換成否；正式組件不提供這種覆寫
                var values = PolicyCatalog.All.ToDictionary(d => d.Code, defaults.FactoryOf, StringComparer.Ordinal);
                values[PolicyCatalog.AuthTwoFactorRequireAdmins.Code] = "false";
                s.AddSingleton(new PolicyEnvironmentDefaults(values));
            }
            s.RemoveAll<TimeProvider>();
            s.AddSingleton<TimeProvider>(Time);
            if (!_realAuth)
            {
                // 啟動引導的 admin 一開始必須改密碼；X-User 模式的測試不走登入，在啟動完成前（背景產生器開始前）解除
                s.AddHostedService<ClearMustChangePassword>();
                s.AddAuthentication(o => o.DefaultScheme = TestAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>(TestAuthHandler.SchemeName, _ => { });
            }
            s.RemoveAll<IBusinessTime>();
            // RemoveAll 也拿掉了 Program 註冊的 Acting 裝飾器，這裡補回去
            s.AddSingleton<IBusinessTime>(new ActingBusinessTime(Clock));
            if (TestDatabase.IsPostgres && WithoutWriteSerialization)
            {
                s.RemoveAll<PostgresWriteSettings>();
                s.AddSingleton(PostgresWriteSettings.Unserialized());
            }
            AddWriteGuard(s, Interceptors, _writeCounter);
            ExtraServices?.Invoke(s);
        });
    }

    /// <summary>
    /// 在 Program 註冊的 DbContext 選項上疊加測試期寫入守衛（PostgreSQL provider 設計 §5.4）。
    /// EF Core 8 沒有事後追加選項的 API，只能把既有的選項註冊包一層，原本的設定（連線字串、mmap 攔截器）照舊。
    /// </summary>
    private static void AddWriteGuard(IServiceCollection services, IReadOnlyList<Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor> extra,
        Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor counter)
    {
        var original = services.Single(d => d.ServiceType == typeof(DbContextOptions<DynamicDbContext>));
        services.Remove(original);
        services.Add(new ServiceDescriptor(typeof(DbContextOptions<DynamicDbContext>), sp =>
            new DbContextOptionsBuilder<DynamicDbContext>((DbContextOptions<DynamicDbContext>)original.ImplementationFactory!(sp))
                .AddInterceptors([WriteGuardInterceptor.Instance, counter, .. extra])
                .Options, original.Lifetime));
    }

    /// <remarks>
    /// PostgreSQL 模式整段在執行緒池上跑：主機啟動（hosted service）與下面的種子是同步等非同步，Npgsql 是真的非同步 I/O，
    /// 續傳若回到 xUnit 的同步內容（執行緒數有限、平行的測試類別都在同步等），會整個卡死。SQLite 的非同步實際上同步完成，維持原樣。
    /// </remarks>
    protected override IHost CreateHost(IHostBuilder builder) =>
        TestDatabase.IsPostgres ? Task.Run(() => CreateHostCore(builder)).GetAwaiter().GetResult() : CreateHostCore(builder);

    private IHost CreateHostCore(IHostBuilder builder)
    {
        _startupClock = Clock.Fixed;
        var host = base.CreateHost(builder);
        _hostStarted = true;
        if (_seedDemoPeople)
        {
            using var scope = host.Services.CreateScope();
            // 示範人員含群組成員（守衛表），在測試許可內寫（權限軸設計 §7.4）
            TestPermits.RunForTestsAsync(() => DemoPeople.EnsureAsync(scope.ServiceProvider.GetRequiredService<DynamicDbContext>()))
                .GetAwaiter().GetResult();
        }
        _startupForeignMark = ForeignWriteMark;
        return host;
    }

    /// <summary>PostgreSQL 模式的等鎖上限與用戶端逾時（秒）：全套平行跑時單一請求可能排隊很久，不讓 HttpClient 預設的 100 秒先斷掉。</summary>
    private const int PostgresLockTimeoutSeconds = 300;

    /// <summary>
    /// 用戶端逾時，兩種資料庫一致（所有測試 client 都經過這裡，不在個別測試另設）。SQLite 也不用 HttpClient 預設的 100 秒：
    /// 經 HTTP 開大套件是已知的長請求（開庫存在 8 核閒置機約 60 秒、CI 平行跑超過 100 秒，逐欄實例化的效能見票 #265），
    /// 預設值會讓請求在伺服器還在做時被用戶端中止。真卡死仍由各測試自己的上限（WaitAsync、停滯判斷）抓。
    /// </summary>
    private static readonly TimeSpan ClientTimeout = TimeSpan.FromSeconds(PostgresLockTimeoutSeconds + 60);

    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        client.Timeout = ClientTimeout;
    }

    /// <summary>預設以 admin 身分；傳 null 則完全不帶 X-User。</summary>
    public HttpClient AsUser(string? userId = "admin")
    {
        var client = CreateClient();
        if (userId is not null) client.DefaultRequestHeaders.Add("X-User", userId);
        if (userId == "admin") ClientOwners.AddOrUpdate(client, this);
        return client;
    }

    /// <summary>
    /// 測試內新建的模組沒有任何授權（只有升級時的既有模組會補）；給業務、業務主管、現場三個群組全部動作，資料範圍不限。
    /// </summary>
    public void GrantBusinessGroups(string moduleKey)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var code = db.Set<Module>().Single(m => m.Key == moduleKey).ProgramCode;
        foreach (var group in db.Set<PermissionGroup>().Where(g => g.Key != "mis").ToList())
        {
            db.Set<GroupProgramPrivilege>().Add(new GroupProgramPrivilege
            {
                GroupId = group.Id, ProgramCode = code, CanRead = true, CanAdd = true, CanEdit = true,
                CanDelete = true, CanPrint = true, CanAmt = true
            });
        }
        db.SaveForTests();
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (!disposing) return;
        _keepAlive?.Dispose();
        if (_ownsPostgresDatabase) PostgresTestServer.DropDatabase(_connectionString);
        if (Directory.Exists(AttachmentRoot)) Directory.Delete(AttachmentRoot, recursive: true);
        try { if (Directory.Exists(KeysRoot)) Directory.Delete(KeysRoot, recursive: true); } catch (IOException) { }
        if (_ownsSqliteDatabase)
        {
            // 記憶體庫也要清：池裡的閒置連線會讓整個庫留在記憶體。測試用 Settings 換掉連線字串時，產品開的是另一個池
            SqlitePools.Clear(_connectionString);
            if (Settings.GetValueOrDefault("ConnectionStrings:Dynamic") is { } overridden) SqlitePools.Clear(overridden);
        }
        if (_databaseFile is null) return;
        foreach (var f in Directory.GetFiles(Path.GetDirectoryName(_databaseFile)!, Path.GetFileName(_databaseFile) + "*"))
            File.Delete(f);
    }
}

/// <summary>業務時間的假時鐘；Now 一律 Kind=Unspecified，與正式的 ZoneBusinessTime 相同（PostgreSQL 的 timestamp 欄位不收 Kind=Utc）。</summary>
public sealed class FakeBusinessTime : IBusinessTime
{
    public DateTime? Fixed { get; set; }
    public DateTime Now => DateTime.SpecifyKind(Fixed ?? DateTime.Now, DateTimeKind.Unspecified);
    public DateOnly Today => DateOnly.FromDateTime(Now);
}

internal sealed class ClearMustChangePassword(IServiceScopeFactory scopes) : IHostedService
{
    public async Task StartAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppUser>()
            .ExecuteUpdateAsync(s => s.SetProperty(u => u.MustChangePassword, false), ct);
    }

    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;
}

/// <summary>可手動快轉的 TimeProvider，起點是真實時間。</summary>
public sealed class FakeTimeProvider : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan by) => _now += by;
}

/// <summary>一則被收集的 log：Values 是 state 欄位加上所有 scope 的 key/value 攤平。</summary>
public sealed record LogRecord(LogLevel Level, string Category, EventId EventId, string Message, IReadOnlyDictionary<string, object?> Values, Exception? Exception = null);

/// <summary>收集 log，供斷言啟動時印出的訊息與結構化欄位。</summary>
public sealed class TestLogSink : ILoggerProvider, ISupportExternalScope
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message)> _entries = new();
    private readonly System.Collections.Concurrent.ConcurrentQueue<LogRecord> _records = new();
    private IExternalScopeProvider? _scopes;

    public IReadOnlyList<(LogLevel Level, string Message)> Entries => _entries.ToArray();

    public IReadOnlyList<LogRecord> Records => _records.ToArray();

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public ILogger CreateLogger(string categoryName) => new Sink(this, categoryName);

    public void Dispose() { }

    private sealed class Sink(TestLogSink owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => owner._scopes?.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            owner._entries.Enqueue((logLevel, message));
            var values = new Dictionary<string, object?>();
            owner._scopes?.ForEachScope((scope, v) => Flatten(scope, v), values);
            Flatten(state, values);
            owner._records.Enqueue(new LogRecord(logLevel, category, eventId, message, values, exception));
        }

        private static void Flatten(object? source, Dictionary<string, object?> into)
        {
            if (source is IEnumerable<KeyValuePair<string, object?>> pairs)
                foreach (var (k, v) in pairs) into[k] = v;
        }
    }
}
