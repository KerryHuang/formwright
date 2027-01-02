using System.Net;
using System.Text.Json.Nodes;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>積木包詳細頁的查詢次數不隨成員模組數增加（#613）。</summary>
[Trait("Category", "Postgres")]
public sealed class AppDetailQueryTests(ITestOutputHelper output)
{
    /// <summary>
    /// 批次版的依賴清單和逐模組查的結果一樣：只靠參照的依賴者、多個欄位只列一次、不屬於任何積木包的參照者、停用的參照欄位不算、
    /// 關閉中的不列、自己貢獻出去的欄位不算；完整比對排序後的清單。
    /// </summary>
    [Fact]
    public async Task Detail_Dependents_ListExactlyTheReferrers_613()
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var keys = new Dictionary<string, string>();
        foreach (var name in new[] { "t1", "t2", "zb", "ab", "off", "closed", "loose", "own" }) keys[name] = await CreateModule(admin, $"dep-{name}");
        async Task<long> RefAsync(string from, string to) =>
            (await AddField(admin, keys[from], "reference", new { refTarget = new { kind = "module", key = keys[to] } })).Id;
        await RefAsync("zb", "t1");
        await RefAsync("zb", "t2");
        await RefAsync("ab", "t2");
        var disabled = await RefAsync("off", "t1");
        await RefAsync("closed", "t1");
        await RefAsync("loose", "t2");
        var contributed = await RefAsync("own", "t1");
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            long ModuleId(string name) => db.Set<Module>().AsNoTracking().Single(m => m.Key == keys[name]).Id;
            App Add(string key, AppStatus status, params string[] modules)
            {
                var row = new App
                {
                    Key = key, NameI18n = new DynamicModules.Domain.ValueObjects.I18nText(new Dictionary<string, string> { ["zh-TW"] = key }),
                    Status = status, PackageVersion = "1.0.0", Source = "imported", RowVersion = Guid.NewGuid().ToString(),
                    Modules = modules.Select(m => new AppModule { Code = m, ModuleId = ModuleId(m) }).ToList()
                };
                db.Set<App>().Add(row);
                return row;
            }
            var target = Add("dep-target", AppStatus.Open, "t1", "t2");
            Add("z-app", AppStatus.Open, "zb");
            Add("a-app", AppStatus.Open, "ab");
            Add("off-app", AppStatus.Open, "off");
            Add("closed-app", AppStatus.Closed, "closed");
            var owner = Add("own-app", AppStatus.Open, "own");
            await db.SaveChangesAsync();
            db.Set<Field>().Single(f => f.Id == disabled).Status = FieldStatus.Inactive;
            // 目標自己貢獻在別人模組上的欄位（對照代號含 /）
            db.Set<AppField>().Add(new AppField { AppId = target.Id, Name = "m/own.ref", FieldId = contributed });
            await db.SaveChangesAsync();
        }

        var res = await admin.GetAsync($"{Base}/apps/dep-target");
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        var body = JsonNode.Parse(await res.Content.ReadAsStringAsync())!;

        body["dependents"]!.AsArray().Select(x => (string)x!).Should().Equal("a-app", "z-app");
        body["unaffiliatedReferrers"]!.AsArray().Select(x => (string)x!).Should().Equal(keys["loose"]);
    }

    [Theory]
    [InlineData("partner", "sales")]
    [InlineData("inventory", null)]
    [InlineData("accounting", null)]
    public async Task Detail_QueryCount_DoesNotGrowWithMemberModules(string id, string? dependent)
    {
        var reads = new SqlReads();
        using var app = new TestApp();
        app.Interceptors.Add(reads);
        var admin = app.AsUser();
        // 共用主檔不能直接開啟：開啟引用它的那份，主檔跟著自動開啟
        foreach (var package in new[] { dependent ?? id })
        {
            var opened = await admin.PostAsync($"{Base}/apps/packages/{package}/open",
                System.Net.Http.Json.JsonContent.Create(OpenAppBenchmarkTests.CreateAllGroups(package!)));
            opened.IsSuccessStatusCode.Should().BeTrue(await opened.Content.ReadAsStringAsync());
        }

        var (before, first) = await MeasureAsync();

        var added = new List<string>();
        for (var i = 0; i < 5; i++) added.Add(await CreateModule(admin, $"extra{i}"));
        using (var scope = app.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var appId = db.Set<App>().AsNoTracking().Single(a => a.Key == id).Id;
            foreach (var key in added)
                db.Set<AppModule>().Add(new AppModule { AppId = appId, Code = key, ModuleId = db.Set<Module>().AsNoTracking().Single(m => m.Key == key).Id });
            await db.SaveChangesAsync();
        }

        var (after, second) = await MeasureAsync();

        after.Should().Be(before, "查詢次數和成員模組數無關");
        second["dependents"]!.ToJsonString().Should().Be(first["dependents"]!.ToJsonString());
        second["unaffiliatedReferrers"]?.ToJsonString().Should().Be(first["unaffiliatedReferrers"]?.ToJsonString());
        if (dependent is not null) second["dependents"]!.AsArray().Select(x => (string)x!).Should().Contain(dependent);

        async Task<(int Count, JsonNode Body)> MeasureAsync()
        {
            reads.Sql.Clear();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var res = await admin.GetAsync($"{Base}/apps/{id}");
            watch.Stop();
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            reads.Sql.Should().NotBeEmpty("量不到查詢時，前後相等沒有意義");
            output.WriteLine($"{id}: {reads.Sql.Count} 個查詢，{watch.ElapsedMilliseconds} ms\n{reads.Summary()}");
            return (reads.Sql.Count, JsonNode.Parse(await res.Content.ReadAsStringAsync())!);
        }
    }
}
