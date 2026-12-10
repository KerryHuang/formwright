using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.AppService.Commands;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 開啟時先開的共用主檔存好檔就放掉追蹤（pf1 §8 熱點 3）：同一份套件、同一個起始資料庫，放與不放結果完全相同（設計 §6、§11 案例 2），
/// 交易後動作照樣只在提交後跑一次、失敗不跑；內層失敗時回應相同、整筆回滾沒有殘留（§11 案例 4）；
/// 非系統管理員照樣被擋（案例 5）；開完在設計器加欄位讀到最新定義（案例 6）。
/// 「不放」由測試替身 handler 呼叫同一個 AppOpener、旗標給 false，其餘管線（授權、交易、稽核）相同。
/// </summary>
public sealed class OpenAppTrackingReleaseTests
{
    private const string Apps = Base + "/apps";

    /// <summary>測試替身的設定：要不要放追蹤、交易後動作跑了幾次。</summary>
    private sealed class Probe
    {
        public bool Release { get; init; }
        public int AfterCommitRuns;
    }

    /// <summary>同 <see cref="OpenAppHandler"/>，旗標由測試決定，並在開啟前登記一個交易後動作。</summary>
    private sealed class ProbeOpenHandler(AppOpener opener, AfterCommitActions afterCommit, Probe probe)
        : IRequestHandler<OpenAppRequest, ServiceResult>
    {
        public async Task<ServiceResult> Handle(OpenAppRequest request, CancellationToken ct)
        {
            afterCommit.Add("pf1.probe", () => probe.AfterCommitRuns++);
            return (await opener.OpenAsync(request.PackageId, request.Body, ct, releaseOpenedMasters: probe.Release)).Result;
        }
    }

    private static TestApp NewApp(Probe? probe = null)
    {
        var app = new TestApp();
        if (probe is not null)
            app.ExtraServices = s =>
            {
                s.AddSingleton(probe);
                s.RemoveAll<IRequestHandler<OpenAppRequest, ServiceResult>>();
                s.AddTransient<IRequestHandler<OpenAppRequest, ServiceResult>, ProbeOpenHandler>();
            };
        return app;
    }

    private static Task<HttpResponseMessage> OpenAsync(HttpClient client, string packageId) =>
        client.PostAsJsonAsync($"{Apps}/packages/{packageId}/open",
            OpenAppBenchmarkTests.CreateAllGroups(packageId == Broken ? "inventory" : packageId));

    [Theory]
    [InlineData("inventory")]
    [InlineData("sales")]
    public async Task ReleaseOnAndOff_SameDatabase(string packageId)
    {
        using var on = NewApp();
        using var off = NewApp(new Probe { Release = false });
        var opened = await OpenAsync(on.AsUser(), packageId);
        opened.StatusCode.Should().Be(HttpStatusCode.Created, await opened.Content.ReadAsStringAsync());
        var kept = await OpenAsync(off.AsUser(), packageId);
        kept.StatusCode.Should().Be(HttpStatusCode.Created, await kept.Content.ReadAsStringAsync());

        DatabaseDump.Diff(DatabaseDump.Of(on), DatabaseDump.Of(off)).Should().BeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AfterCommitAction_RunsOnceAfterCommit_NotOnFailure(bool release)
    {
        var opened = new Probe { Release = release };
        using (var app = NewApp(opened))
            (await OpenAsync(app.AsUser(), "inventory")).StatusCode.Should().Be(HttpStatusCode.Created);
        opened.AfterCommitRuns.Should().Be(1);

        var failed = new Probe { Release = release };
        using (var app = NewApp(failed))
        {
            var admin = app.AsUser();
            (await ImportAsync(admin, BrokenInventory())).StatusCode.Should().Be(HttpStatusCode.Created);
            (await OpenAsync(admin, Broken)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        }
        failed.AfterCommitRuns.Should().Be(0, "失敗的開啟回滾，交易後動作丟掉");
    }

    private const string Broken = "inv-broken";

    /// <summary>
    /// 庫存套件換個代號、一個數字欄位的預設值改成文字：套件驗證不管預設值的型別，開啟到補預設值（UpdateField）才被擋，
    /// 那時前置的共用主檔已經開好（放掉追蹤的那段已經走過）。
    /// </summary>
    private static string BrokenInventory()
    {
        var package = JsonNode.Parse(File.ReadAllText(Path.Combine(AppCatalog.DefaultDirectory, "inventory.app.json")))!;
        package["manifest"]!["id"] = Broken;
        var field = package["modules"]!.AsArray().SelectMany(m => m!["blocks"]!.AsArray()).SelectMany(b => b!["fields"]!.AsArray())
            .First(f => (string?)f!["type"] == "decimal")!;
        (field["config"] ??= new JsonObject())["defaultValue"] = "不是數字";
        return package.ToJsonString();
    }

    private static Task<HttpResponseMessage> ImportAsync(HttpClient client, string json) =>
        client.PostAsync($"{Apps}/packages/import", new StringContent(json, Encoding.UTF8, "application/json"));

    [Fact]
    public async Task InnerFailure_SameErrorBothWays_NothingLeftBehind()
    {
        using var on = NewApp();
        using var off = NewApp(new Probe { Release = false });
        var bodies = new List<string>();
        foreach (var app in new[] { on, off })
        {
            var admin = app.AsUser();
            (await ImportAsync(admin, BrokenInventory())).StatusCode.Should().Be(HttpStatusCode.Created);
            var before = DatabaseDump.Of(app);
            var res = await OpenAsync(admin, Broken);
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest, await res.Content.ReadAsStringAsync());
            bodies.Add((await JsonOf(res)).GetProperty("errors").GetRawText());   // traceId 每次不同，比錯誤本身
            DatabaseDump.Diff(before, DatabaseDump.Of(app)).Should().BeEmpty("整筆回滾：主檔也沒開成");
        }
        bodies[0].Should().Contain("Config.DefaultValue").And.Be(bodies[1]);
    }

    [Fact]
    public async Task NotSystemAdmin_Forbidden_NothingWritten()
    {
        using var app = NewApp();
        var before = DatabaseDump.Of(app);
        (await OpenAsync(app.AsUser("sales01"), "inventory")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        DatabaseDump.Diff(before, DatabaseDump.Of(app)).Should().BeEmpty();
    }

    [Fact]
    public async Task AfterOpen_DesignerAddsField_ReadsLatestDefinition()
    {
        using var app = NewApp();
        var admin = app.AsUser();
        var res = await OpenAsync(admin, "inventory");
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
        var moduleKey = (await JsonOf(res)).GetProperty("modules").EnumerateArray().First().GetProperty("key").GetString()!;
        var before = (await FieldsByLabel(admin, moduleKey)).Count;

        var (_, key, _) = await AddField(admin, moduleKey, "text");
        var after = await FieldsByLabel(admin, moduleKey);
        after.Should().HaveCount(before + 1);
        after.Values.Should().Contain(key);
        // 共用主檔（開啟時放掉追蹤的那段）照樣讀得到開啟時貢獻的欄位
        (await FieldsByLabel(admin, ItemModule)).Should().NotBeEmpty();
    }
}
