using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 群組對應的預覽要隱藏欄位時，會檢查每一個自動動作有沒有用到它；同一個模組的定義一次預覽只能讀一次，
/// 不能隨自動動作的數量重查（Demo 資料曾經要十幾秒）。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class GroupMapPreviewQueryTests(ITestOutputHelper output)
{
    private sealed class ModuleReads : DbCommandInterceptor
    {
        public List<string> Reads { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            // 帶工作流程的主查詢就是「完整載入一個模組」；交易中會再拆出幾條 INNER JOIN 的子查詢，不重複算
            if (command.CommandText.Contains("\"Dynamic_Workflow\"", StringComparison.Ordinal) && !command.CommandText.Contains("INNER JOIN", StringComparison.Ordinal))
                lock (Reads) Reads.Add(string.Join(",", command.Parameters.Cast<DbParameter>().Select(p => p.Value)));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    [Fact]
    public async Task HidingAField_LoadsEachModuleOnce_NotOncePerEvent()
    {
        var reads = new ModuleReads();
        using var app = new TestApp();
        app.Interceptors.Add(reads);
        var admin = app.AsUser();
        foreach (var id in new[] { "inventory", "sales" })
        {
            var opened = await admin.PostAsJsonAsync($"{Base}/apps/packages/{id}/open", OpenAppBenchmarkTests.CreateAllGroups(id));
            opened.IsSuccessStatusCode.Should().BeTrue(await opened.Content.ReadAsStringAsync());
        }
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var (target, modules) = (db.Set<PermissionGroup>().Single(g => g.Key == "warehouse").Id, db.Set<Module>().Count());
        reads.Reads.Clear();

        var res = await admin.PostAsJsonAsync($"{Base}/app-group-maps/sales/preview", new { group = "sales", mode = "map", groupId = target });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        output.WriteLine($"{reads.Reads.Count} 次完整載入，{modules} 個模組");
        reads.Reads.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(modules * 2);
    }

    /// <summary>開啟的預覽也會比共用主檔的權限（#570）：同樣一個模組的定義只讀一次，不隨成員、群組或自動動作的數量重查。</summary>
    [Fact]
    public async Task OpenPreview_LoadsEachModuleOnce()
    {
        var reads = new ModuleReads();
        using var app = new TestApp();
        app.Interceptors.Add(reads);
        var admin = app.AsUser();
        var opened = await admin.PostAsJsonAsync($"{Base}/apps/packages/inventory/open", OpenAppBenchmarkTests.CreateAllGroups("inventory"));
        opened.IsSuccessStatusCode.Should().BeTrue(await opened.Content.ReadAsStringAsync());
        using var scope = app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var (target, modules) = (db.Set<PermissionGroup>().Single(g => g.Key == "warehouse").Id, db.Set<Module>().Count());
        reads.Reads.Clear();

        var res = await admin.PostAsJsonAsync($"{Base}/apps/packages/sales/preview",
            new { groupMap = new Dictionary<string, object> { ["sales"] = new { mode = "map", groupId = target } } });

        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
        output.WriteLine($"{reads.Reads.Count} 次完整載入，{modules} 個模組");
        reads.Reads.Should().NotBeEmpty().And.HaveCountLessThanOrEqualTo(modules * 2);
    }
}
