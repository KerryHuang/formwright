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
            output.WriteLine($"{id}: {reads.Sql.Count} 個查詢，{watch.ElapsedMilliseconds} ms\n{reads.Summary()}");
            return (reads.Sql.Count, JsonNode.Parse(await res.Content.ReadAsStringAsync())!);
        }
    }
}
