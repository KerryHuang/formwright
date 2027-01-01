using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace DynamicModules.WebAPITests;

/// <summary>
/// 「已開啟應用程式」的資料庫快照（票 #255）。WebAPITests 的大類別每個測試都要經 HTTP 重新開啟內建應用程式（銷售約 1 秒、庫存約 4 秒，
/// CI 有爭用時約三倍），而開啟只寫資料庫：不碰檔案、不改任何 singleton 快取（盤點見 docs/ai/testing.md「應用程式快照」）。
/// 所以同一串開啟動作在行程內第一次真的經 HTTP 做，做完把資料庫複製成快照；之後同樣的開啟動作直接把資料庫換成快照，不再經 HTTP。
/// <list type="bullet">
/// <item>鍵＝這個主機到目前為止的「開啟動作序列」（每步是動作名稱＋請求內容），所以先開銷售再開庫存和反過來是兩份快照。
/// 每一步的鍵還帶啟動時與當下的固定時鐘值（#603）：開啟寫進資料庫的日期跟著時鐘走，時間不同的主機不共用。</item>
/// <item>快照只活在這個測試行程裡，每次執行重建；程式或內建套件改了不會拿到舊的。</item>
/// <item>fail closed：只有同時成立才套用——主機是預設樣貌（<see cref="TestApp.SnapshotShaped"/>）；主機啟動後除了快照自己的開啟請求沒有任何寫入
/// （<see cref="TestApp.ForeignWriteMark"/>，計非 GET 請求與所有經 EF 送出的非純讀命令，含 ExecuteUpdate／ExecuteDelete／raw SQL）；
/// 這一次呼叫的 client 只帶 <c>X-User: admin</c>（沒有語系或其他標頭）。否則照舊真的開，並讓這個主機之後都不再用快照（<see cref="HostState.Broken"/>）。
/// 快照只是最佳化，不能改變任何測試的成敗：建立快照失敗、建立期間觀察到別人的寫入，都只放棄發布，真開的結果照常回傳。</item>
/// <item>複本互相獨立：SQLite 以 backup API 複製進主機自己的記憶體庫；PostgreSQL 把來源庫（不連線）以 <c>CREATE DATABASE … TEMPLATE</c> 換成主機的庫。</item>
/// <item>測試需要的回應內容（模組鍵、id）隨快照保存，還原時回傳同樣的 JSON；資料庫內的 id 與真的開一次相同，因為起點是同一份範本。</item>
/// </list>
/// 開啟流程本身仍由 <see cref="AppSnapshots"/> 沒介入的測試涵蓋：每把鍵的第一個測試真的經 HTTP 開；另外 AppsApiTests、SharedMasterOpenTests、
/// AppUpgrade* 與用 <c>new TestApp(...)</c> 加設定、服務替換、攔截器的類別都不經快照。
/// </summary>
internal static class AppSnapshots
{
    /// <summary>快照內容：SQLite 的記憶體庫備份、或 PostgreSQL 的來源庫；加上這一步各次開啟的回應 JSON。</summary>
    internal sealed record Stored(SqliteConnection? Sqlite, string? PostgresSource, string[] Json);

    /// <summary>每個主機一份：已套用過的序列、是否已脫離快照路徑、同一主機的快照步驟互斥鎖。</summary>
    internal sealed class HostState
    {
        public string Chain = "";
        public bool Broken;
        /// <summary>這個主機被快照還原的次數（守衛測試用來分辨「用了快照」和「真的開」）。</summary>
        public int Restores = 0;
        public readonly SemaphoreSlim Gate = new(1, 1);
    }

    /// <summary>目前這條非同步流程已持有哪些主機的 <see cref="HostState.Gate"/>；用來偵測同主機巢狀呼叫（重入會死結）。</summary>
    private static readonly AsyncLocal<ImmutableHashSet<HostState>?> Held = new();

    private static readonly ConcurrentDictionary<string, TaskCompletionSource<Stored?>> Cache = new(StringComparer.Ordinal);

    private static int _hits, _builds, _real;

    /// <summary>
    /// 命中（用快照）、建立（第一次真的開並存快照）、真的開（不能用快照）的次數；環境變數 FORMWRIGHT_APP_SNAPSHOT_STATS 指到檔案時，行程結束寫進去，
    /// 用來確認快照真的被用到（PostgreSQL 與 SQLite 各自驗）。
    /// </summary>
    static AppSnapshots()
    {
        if (Environment.GetEnvironmentVariable("FORMWRIGHT_APP_SNAPSHOT_STATS") is { Length: > 0 } path)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { File.AppendAllText(path, $"hits={_hits} builds={_builds} real={_real}{Environment.NewLine}"); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { /* 統計而已 */ }
            };
    }

    /// <summary>目前的命中次數（給守衛測試判斷這一步有沒有走快照）。</summary>
    internal static int Hits => Volatile.Read(ref _hits);

    /// <summary>只給守衛測試：在建立快照（擷取）前執行，丟例外就模擬擷取失敗；AsyncLocal，只影響設定它的測試。</summary>
    internal static readonly AsyncLocal<Action?> BeforeCaptureForTests = new();

    /// <summary>設成 true 時一律真的開（除錯或比對用）；環境變數 FORMWRIGHT_NO_APP_SNAPSHOT=1 也一樣。</summary>
    internal static bool Disabled { get; set; } = Environment.GetEnvironmentVariable("FORMWRIGHT_NO_APP_SNAPSHOT") == "1";

    /// <summary>
    /// 執行一步開啟動作。<paramref name="real"/> 真的經 HTTP 開並回傳各次回應的 JSON 文字，參數是它該用的 client；能用快照時不會被呼叫。
    /// <paramref name="admin"/> 是呼叫端手上的 client，每次都重新檢查它現在帶的標頭。
    /// </summary>
    internal static async Task<JsonElement[]> StepAsync(HttpClient admin, string key, Func<HttpClient, Task<string[]>> real)
    {
        var app = TestApp.OwnerOf(admin);
        if (app is null || Disabled) return Parse(await real(admin));
        var state = app.SnapshotState;
        var held = Held.Value ?? ImmutableHashSet<HostState>.Empty;
        if (held.Contains(state))
        {
            // 同主機的快照步驟裡又呼叫快照步驟：取鎖會死結，直接真開並讓這個主機脫離快照
            return Parse(await RealAsync(app, admin, real));
        }
        await state.Gate.WaitAsync();
        Held.Value = held.Add(state);
        try
        {
            if (!IsPlainAdmin(admin) || !Usable(app)) return Parse(await RealAsync(app, admin, real));
            var chain = state.Chain + "\n" + app.SnapshotClockKey + key;
            var mine = new TaskCompletionSource<Stored?>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Cache.TryAdd(chain, mine))
            {
                var stored = await Cache[chain].Task;
                // 等的期間這個主機可能被寫過：還原前再驗一次，不通過就真的開
                if (stored is not null && Usable(app) && IsPlainAdmin(admin))
                {
                    await app.RestoreSnapshotAsync(stored);
                    state.Chain = chain;
                    state.Restores++;
                    Interlocked.Increment(ref _hits);
                    return Parse(stored.Json);
                }
                return Parse(await RealAsync(app, admin, real));
            }
            return Parse(await BuildAsync(app, admin, chain, mine, real));
        }
        finally
        {
            Held.Value = held;
            state.Gate.Release();
        }
    }

    /// <summary>
    /// 開啟步驟自己的直接寫入（例：開銷售前建業務部）：在快照步驟裡呼叫時歸屬給開啟動作，寫入內容隨快照保存。
    /// 步驟以外呼叫照樣算外部寫入（fail closed），否則之後的還原會把它蓋掉。
    /// </summary>
    internal static void OwnWrite(TestApp app, Action write)
    {
        if (Held.Value?.Contains(app.SnapshotState) == true) TestApp.AsOpenWrite(write);
        else write();
    }

    /// <summary>
    /// 單次 POST 開啟積木包（<c>apps/packages/{id}/open</c>）並要求 201；回傳回應 JSON。
    /// <paramref name="diagnostics"/> 附在失敗訊息後（例如後端最後一筆錯誤 log）。
    /// <paramref name="before"/> 是開啟前要先做的事（寫入要經 <see cref="OwnWrite"/>）；名稱進快照鍵，用快照時不執行。
    /// </summary>
    internal static async Task<JsonElement> OpenPackageAsync(HttpClient admin, string url, object body, Func<string>? diagnostics = null,
        (string Name, Action Run)? before = null)
    {
        var key = "POST " + url + " " + JsonSerializer.Serialize(body) + (before is { } b ? " +" + b.Name : "");
        var result = await StepAsync(admin, key, async client =>
        {
            before?.Run();
            var res = await client.PostAsJsonAsync(url, body);
            var text = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Created, text + diagnostics?.Invoke());
            return [text];
        });
        return result[0];
    }

    /// <summary>這個 client 現在只帶預設 admin 身分（<c>X-User: admin</c>），沒有語系標頭或任何其他預設標頭。</summary>
    private static bool IsPlainAdmin(HttpClient client)
    {
        var headers = client.DefaultRequestHeaders.ToList();
        return headers.Count == 1 && string.Equals(headers[0].Key, "X-User", StringComparison.OrdinalIgnoreCase)
            && headers[0].Value.SequenceEqual(["admin"]);
    }

    private static bool Usable(TestApp app) =>
        app.SnapshotShaped && app.HostStarted && !app.SnapshotState.Broken && app.ForeignWriteMark == app.StartupForeignMark;

    /// <summary>不能用快照：真的開，並讓這個主機之後都不再走快照（開完的狀態不屬於任何快照鍵）。</summary>
    private static async Task<string[]> RealAsync(TestApp app, HttpClient admin, Func<HttpClient, Task<string[]>> real)
    {
        Interlocked.Increment(ref _real);
        app.SnapshotState.Broken = true;
        return await real(admin);
    }

    /// <summary>第一個到達這把鍵的測試：用開啟專用 client 真的開，成功且期間沒有別人的寫入才存快照發布。</summary>
    private static async Task<string[]> BuildAsync(TestApp app, HttpClient admin, string chain, TaskCompletionSource<Stored?> mine, Func<HttpClient, Task<string[]>> real)
    {
        Interlocked.Increment(ref _builds);
        var state = app.SnapshotState;
        string[] json;
        try
        {
            var token = Guid.NewGuid().ToString("N");
            app.ActiveOpenToken = token;
            using var client = app.CreateOpenClient(token);
            json = await real(client);
        }
        catch
        {
            app.ActiveOpenToken = null;
            // 真開失敗＝測試本來就會失敗；不發布、讓等的人自己真開
            state.Broken = true;
            mine.TrySetResult(null);
            throw;
        }
        app.ActiveOpenToken = null;
        // 以下是最佳化：任何失敗只放棄發布，不能改變這個測試的成敗
        try
        {
            if (!Usable(app))
            {
                // 開啟期間冒出不屬於這次開啟的寫入（無法歸屬就當有）：資料庫內容不等於「乾淨開完」，不能發布
                state.Broken = true;
                mine.TrySetResult(null);
                return json;
            }
            BeforeCaptureForTests.Value?.Invoke();
            var stored = await app.CaptureSnapshotAsync(json);
            state.Chain = chain;
            mine.TrySetResult(stored);
        }
        catch (Exception e)
        {
            Console.Error.WriteLine($"[AppSnapshots] 擷取快照失敗，改用真開結果：{e.GetType().Name}: {e.Message}");
            state.Broken = true;
            mine.TrySetResult(null);
        }
        return json;
    }

    private static JsonElement[] Parse(string[] json) => json.Select(j => JsonDocument.Parse(j).RootElement).ToArray();
}
