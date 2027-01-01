using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit.Abstractions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 開啟應用程式的耗時與熱點（pf1 設計 §4.1、§5）：空系統經 HTTP 開啟一個內建套件（前置的共用主檔在同一個請求內自動開啟），
/// 印出總耗時與依自身耗時排序的前 15 名熱點（請求類型、repository 方法、資料庫命令）。結果寫回設計 §8。
/// 另量升版：舊版庫存（同 <see cref="BuiltinAutoUpgradeTests"/> 由目前內建檔倒推）開好後，用目前的內建目錄預覽並套用預設項目。
/// 預設不跑：<c>--filter "FullyQualifiedName~OpenAppBenchmarkTests"</c>。數字只當同一台機器的相對比，量測時不要同時跑其他重測試。
/// 設了 <c>FORMWRIGHT_PF1_DUMP_DIR</c> 時把結束時的整庫快照（<see cref="DatabaseDump"/>）寫到該目錄，給改動前後的程式比對「行為完全不變」。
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
        WriteDump(app, $"open-{packages}-{(fileDatabase ? "file" : "memory")}");
    }

    [Fact]
    public async Task UpgradeOldInventory()
    {
        var oldDir = Path.Combine(Path.GetTempPath(), $"dm-pf1-oldapps-{Guid.NewGuid():N}");
        Directory.CreateDirectory(oldDir);
        try
        {
            foreach (var file in Directory.GetFiles(AppCatalog.DefaultDirectory, "*.app.json"))
                File.Copy(file, Path.Combine(oldDir, Path.GetFileName(file)));
            Rewrite(oldDir, "sales.app.json", BuiltinAutoUpgradeTests.OldSales);
            Rewrite(oldDir, "inventory.app.json", BuiltinAutoUpgradeTests.OldInventory);
            // 同 BuiltinAutoUpgradeTests：不開生產，用前一版 3.4.0 拿掉引用新版銷售與庫存的兩個整合，舊版目錄才載得進來
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "production-3.4.0.json"), Path.Combine(oldDir, "production.app.json"), overwrite: true);
            Rewrite(oldDir, "production.app.json", p =>
            {
                var integrations = p["integrations"]!.AsArray();
                foreach (var g in integrations.Where(i => (string?)i!["code"] is "fromSales" or "toInventory").ToList()) integrations.Remove(g);
            });
            // 會計的庫存傳票與進貨整合引用退貨模組，舊版庫存沒有；另兩個整合又接在它們的欄位上。本測試不開會計，同樣拿掉
            Rewrite(oldDir, "accounting.app.json", p =>
            {
                var integrations = p["integrations"]!.AsArray();
                foreach (var g in integrations.Where(i => (string?)i!["code"] is "fromInventory" or "fromReceipt" or "fromSalesInventory" or "fromReceiptPurchase").ToList()) integrations.Remove(g);
            });
            // 新版採購的整合與補貨計畫引用舊版庫存沒有的模組；同 BuiltinAutoUpgradeTests 換成先前上線的版本
            File.Copy(Path.Combine(AppContext.BaseDirectory, "apps-prev", "purchase-3.3.0.json"), Path.Combine(oldDir, "purchase.app.json"), overwrite: true);
            var catalog = AppCatalog.Load(oldDir);
            using var old = new TestApp { ExtraServices = s => { s.RemoveAll<AppCatalog>(); s.AddSingleton(catalog); } };
            await OpenAsync(old.AsUser(), "inventory");

            var profiler = new OpenAppProfiler();
            using var current = new TestApp(seedDemoPeople: false, sharedConnectionString: old.ConnectionString);
            current.Settings["Logging:LogLevel:Default"] = "Warning";
            profiler.Attach(current);
            var admin = current.AsUser();
            var previewed = await admin.PostAsJsonAsync($"{Base}/apps/inventory/upgrade/preview", new { });
            previewed.StatusCode.Should().Be(HttpStatusCode.OK, await previewed.Content.ReadAsStringAsync());
            var preview = await JsonOf(previewed);
            var items = preview.GetProperty("items").EnumerateArray()
                .Where(i => i.GetProperty("applicable").GetBoolean() && i.GetProperty("defaultSelected").GetBoolean())
                .Select(i => i.GetProperty("id").GetString()).ToArray();
            profiler.Reset();

            var wall = Stopwatch.StartNew();
            var applied = await admin.PostAsJsonAsync($"{Base}/apps/inventory/upgrade", new { token = preview.GetProperty("token").GetString(), items });
            wall.Stop();
            applied.StatusCode.Should().Be(HttpStatusCode.OK, await applied.Content.ReadAsStringAsync());

            output.WriteLine(profiler.Report($"SQLite 升版庫存（舊版 → 目前，套用 {items.Length} 項預設）", wall.Elapsed));
            WriteDump(current, "upgrade-inventory");
        }
        finally
        {
            Directory.Delete(oldDir, true);
        }
    }

    private static void Rewrite(string dir, string file, Action<JsonNode> change)
    {
        var path = Path.Combine(dir, file);
        var node = JsonNode.Parse(File.ReadAllText(path))!;
        change(node);
        File.WriteAllText(path, node.ToJsonString());
    }

    private static void WriteDump(TestApp app, string name)
    {
        if (Environment.GetEnvironmentVariable("FORMWRIGHT_PF1_DUMP_DIR") is not { Length: > 0 } dir) return;
        Directory.CreateDirectory(dir);
        File.WriteAllLines(Path.Combine(dir, name.Replace('+', '_') + ".txt"),
            DatabaseDump.Of(app).SelectMany(t => t.Value.Prepend($"## {t.Key}")));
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
