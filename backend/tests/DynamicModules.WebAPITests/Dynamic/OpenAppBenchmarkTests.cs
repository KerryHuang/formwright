using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.TestSupport;
using FluentAssertions;
using Xunit.Abstractions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 開啟應用程式的耗時與熱點（pf1 設計 §4.1、§5）：空系統經 HTTP 開啟一個內建套件（前置的共用主檔在同一個請求內自動開啟），
/// 印出總耗時與依自身耗時排序的前 15 名熱點（請求類型、repository 方法、資料庫命令）。結果寫回設計 §8。
/// 預設不跑：<c>--filter "FullyQualifiedName~OpenAppBenchmarkTests"</c>。數字只當同一台機器的相對比，量測時不要同時跑其他重測試。
/// </summary>
[Trait("Category", "Benchmark")]
public class OpenAppBenchmarkTests(ITestOutputHelper output)
{
    /// <param name="packages">依序開啟的套件，以「+」分隔；只量最後一個（前面的是先開好的夥伴應用程式）。</param>
    /// <param name="fileDatabase">檔案資料庫（Demo 與正式環境的樣子）；否則是測試預設的記憶體庫。</param>
    [Theory]
    [InlineData("inventory", false)]
    [InlineData("inventory", true)]
    [InlineData("purchase+inventory", false)]
    [InlineData("sales", false)]
    public async Task OpenOnEmptySystem(string packages, bool fileDatabase)
    {
        var profiler = new OpenAppProfiler();
        using var app = new TestApp(fileDatabase: fileDatabase);
        app.Settings["Logging:LogLevel:Default"] = "Warning";
        profiler.Attach(app);
        var admin = app.AsUser();
        (await admin.GetAsync($"{Base}/apps")).EnsureSuccessStatusCode();   // 先啟動主機，啟動與種子不算
        var ids = packages.Split('+');
        foreach (var before in ids[..^1]) await OpenAsync(admin, before);
        profiler.Reset();

        var wall = Stopwatch.StartNew();
        await OpenAsync(admin, ids[^1]);
        wall.Stop();

        var provider = TestDatabase.IsPostgres ? "PostgreSQL" : "SQLite";
        output.WriteLine(profiler.Report($"{provider}{(fileDatabase ? " 檔案庫" : "")} 開啟 {ids[^1]}（先開 [{string.Join(",", ids[..^1])}]，前置主檔同請求自動開）", wall.Elapsed));
    }

    private static async Task OpenAsync(HttpClient admin, string packageId)
    {
        var res = await admin.PostAsJsonAsync($"{Base}/apps/packages/{packageId}/open", CreateAllGroups(packageId));
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    /// <summary>套件的每個群組都新建（不依賴 Demo 群組）。</summary>
    internal static object CreateAllGroups(string packageId)
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(AppCatalog.DefaultDirectory, $"{packageId}.app.json")))!;
        var groups = (package["groups"] as JsonArray ?? []).Select(g => g!["code"]!.GetValue<string>());
        return new { groupMap = groups.ToDictionary(g => g, _ => (object)new { mode = "create" }) };
    }
}
