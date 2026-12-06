using System.Collections.Concurrent;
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
/// <item>鍵＝這個主機到目前為止的「開啟動作序列」（每步是動作名稱＋請求內容），所以先開銷售再開庫存和反過來是兩份快照。</item>
/// <item>只有主機從啟動到現在除了開啟動作沒寫過任何資料（<see cref="TestApp.WriteMark"/>），而且是預設樣貌（<see cref="TestApp.SnapshotShaped"/>）才套用；
/// 否則照舊真的開，並讓這個主機之後都不再用快照（<see cref="HostState.Broken"/>）。判斷不確定時一律退回真的開，行為與改動前相同。</item>
/// <item>複本互相獨立：SQLite 以 backup API 複製進主機自己的記憶體庫；PostgreSQL 把來源庫（不連線）以 <c>CREATE DATABASE … TEMPLATE</c> 換成主機的庫。</item>
/// <item>測試需要的回應內容（模組鍵、id）隨快照保存，還原時回傳同樣的 JSON；資料庫內的 id 與真的開一次相同，因為起點是同一份範本。</item>
/// </list>
/// 開啟流程本身仍由 <see cref="AppSnapshots"/> 沒介入的測試涵蓋：每把鍵的第一個測試真的經 HTTP 開；另外 AppsApiTests、SharedMasterOpenTests、
/// AppUpgrade* 與用 <c>new TestApp(...)</c> 加設定、固定時鐘、攔截器的類別都不經快照。
/// </summary>
internal static class AppSnapshots
{
    /// <summary>快照內容：SQLite 的記憶體庫備份、或 PostgreSQL 的來源庫；加上這一步各次開啟的回應 JSON。</summary>
    internal sealed record Stored(SqliteConnection? Sqlite, string? PostgresSource, string[] Json);

    /// <summary>每個主機一份：已套用過的序列與是否已脫離快照路徑。</summary>
    internal sealed class HostState
    {
        public string Chain = "";
        public bool Broken;
        /// <summary>開啟動作自己造成的寫入（由真的開啟時量得）；<see cref="TestApp.WriteMark"/> 減掉它再與啟動基準比，多出來的就是測試自己寫的。</summary>
        public long OwnWrites;
    }

    private static readonly ConcurrentDictionary<string, TaskCompletionSource<Stored?>> Cache = new(StringComparer.Ordinal);

    private static int _hits, _builds, _real;

    /// <summary>
    /// 命中（用快照）、建立（第一次真的開並存快照）、真的開（不能用快照）的次數；環境變數 FORMWRIGHT_APP_SNAPSHOT_STATS 指到檔案時，行程結束寫進去，
    /// 用來確認快照真的有被用到（PostgreSQL 與 SQLite 各自驗）。
    /// </summary>
    static AppSnapshots()
    {
        if (Environment.GetEnvironmentVariable("FORMWRIGHT_APP_SNAPSHOT_STATS") is { Length: > 0 } path)
            AppDomain.CurrentDomain.ProcessExit += (_, _) =>
            {
                try { File.AppendAllText(path, $"hits={_hits} builds={_builds} real={_real}{Environment.NewLine}"); } catch (IOException) { /* 統計而已 */ }
            };
    }

    /// <summary>設成 true 時一律真的開（除錯或比對用）；環境變數 FORMWRIGHT_NO_APP_SNAPSHOT=1 也一樣。</summary>
    internal static bool Disabled { get; set; } = Environment.GetEnvironmentVariable("FORMWRIGHT_NO_APP_SNAPSHOT") == "1";

    /// <summary>
    /// 執行一步開啟動作。<paramref name="real"/> 真的經 HTTP 開並回傳各次回應的 JSON 文字；能用快照時不會被呼叫。
    /// </summary>
    internal static async Task<JsonElement[]> StepAsync(TestApp? app, string key, Func<Task<string[]>> real)
    {
        if (app is null || Disabled || !Usable(app))
        {
            Interlocked.Increment(ref _real);
            return Parse(await RealAsync(app, real, capture: null));
        }
        var state = app.SnapshotState;
        var chain = state.Chain + "\n" + key;
        var mine = new TaskCompletionSource<Stored?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Cache.TryAdd(chain, mine))
        {
            var stored = await Cache[chain].Task;
            if (stored is not null)
            {
                await app.RestoreSnapshotAsync(stored);
                Interlocked.Increment(ref _hits);
                state.Chain = chain;
                return Parse(stored.Json);
            }
            Interlocked.Increment(ref _real);
            return Parse(await RealAsync(app, real, capture: null));
        }
        Interlocked.Increment(ref _builds);
        try
        {
            var json = await RealAsync(app, real, capture: chain);
            mine.SetResult(await app.CaptureSnapshotAsync(json));
            return Parse(json);
        }
        catch
        {
            mine.TrySetResult(null);
            throw;
        }
    }

    /// <summary>
    /// 單次 POST 開啟積木包（<c>apps/packages/{id}/open</c>）並要求 201；回傳回應 JSON。
    /// <paramref name="diagnostics"/> 附在失敗訊息後（例如後端最後一筆錯誤 log）。
    /// </summary>
    internal static async Task<JsonElement> OpenPackageAsync(TestApp app, HttpClient admin, string url, object body, Func<string>? diagnostics = null)
    {
        var key = "POST " + url + " " + JsonSerializer.Serialize(body);
        var result = await StepAsync(ReferenceEquals(TestApp.OwnerOf(admin), app) ? app : null, key, async () =>
        {
            var res = await admin.PostAsJsonAsync(url, body);
            var text = await res.Content.ReadAsStringAsync();
            res.StatusCode.Should().Be(HttpStatusCode.Created, text + diagnostics?.Invoke());
            return [text];
        });
        return result[0];
    }

    private static bool Usable(TestApp app)
    {
        if (!app.SnapshotShaped || !app.HostStarted) return false;
        var state = app.SnapshotState;
        // 主機啟動後除了（已套用或真的做過的）開啟動作之外，沒有任何寫入
        return !state.Broken && app.WriteMark - state.OwnWrites == app.StartupWriteMark;
    }

    private static async Task<string[]> RealAsync(TestApp? app, Func<Task<string[]>> real, string? capture)
    {
        if (app is null) return await real();
        var state = app.SnapshotState;
        var before = app.WriteMark;
        try
        {
            var json = await real();
            // 能不能算入「開啟自己的寫入」：只有從乾淨狀態起、而且有登記為快照的才算；其餘一律視為脫離
            if (capture is not null) { state.OwnWrites += app.WriteMark - before; state.Chain = capture; }
            else state.Broken = true;
            return json;
        }
        catch
        {
            state.Broken = true;
            throw;
        }
    }

    private static JsonElement[] Parse(string[] json) => json.Select(j => JsonDocument.Parse(j).RootElement).ToArray();
}
