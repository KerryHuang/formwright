using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.TaskService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Policies;
using DynamicModules.Domain.Reports;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #638：同一個 scope 連送多個請求（MCP 先讀再改、複製記錄、Demo 產生器），中途撤權或給回，下一個請求就要照新的權限；
/// 不能沿用第一個請求算好的結果。撤權由另一個 scope 寫入，等同別的請求在中間改了權限。哪些類別要接世代見
/// ApplicationTests 的 ScopedGrantCacheTests。資料虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SameScopeRevocationTests(TestApp app) : IClassFixture<TestApp>
{
    private readonly HttpClient _admin = app.AsUser();

    private void Db(Action<DynamicDbContext> change) => VisibilityTestKit.Db(app, change);

    /// <summary>同一個 scope 依序讀三次：有權、撤權後、給回後。每次讀都是一個獨立的請求。</summary>
    private async Task SameScopeAsync(string user, Func<IServiceProvider, Task<bool>> sees, Action revoke, Action restore)
    {
        using var acting = ActingScope.Begin(user);
        using var scope = app.Services.CreateScope();
        var sp = scope.ServiceProvider;
        (await sees(sp)).Should().BeTrue("撤權前");
        revoke();
        (await sees(sp)).Should().BeFalse("撤權後的下一個請求");
        restore();
        (await sees(sp)).Should().BeTrue("給回後的下一個請求");
    }

    /// <summary>送一個不相干的請求（找不到的記錄）再問服務：服務在兩個請求之間被用到。</summary>
    private static async Task<T> AfterRequestAsync<T>(IServiceProvider sp, Func<Task<T>> read)
    {
        await sp.GetRequiredService<ISender>().Send(new GetRecordRequest(0));
        return await read();
    }

    private void Readable(string module, bool allowed) => Db(db =>
    {
        var code = db.Set<Module>().Single(m => m.Key == module).ProgramCode;
        foreach (var p in db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code)) p.CanRead = allowed;
    });

    private async Task<(string Key, long Id)> ModuleAsync()
    {
        var key = await CreateModule(_admin);
        await Activate(_admin, key);
        app.GrantBusinessGroups(key);
        long id = 0;
        Db(db => id = db.Set<Module>().Single(m => m.Key == key).Id);
        return (key, id);
    }

    [Fact]
    public async Task V638_RollupSource_ReadOfSource()
    {
        var (parent, _) = await ModuleAsync();
        var (child, _) = await ModuleAsync();
        var link = await AddField(_admin, child, "reference", new { refTarget = new { kind = "module", key = parent } });
        var qty = await AddField(_admin, child, "decimal", new { scale = 0 });
        var total = await AddField(_admin, parent, "rollup", new { rollup = new { sourceFieldId = link.Id, function = "sum", aggregateFieldId = qty.Id } });
        async Task<long> CreateAsync(string module, Dictionary<string, object?> values)
        {
            var res = await _admin.PostAsync($"{Base}/modules/{module}/records",
                new StringContent(JsonSerializer.Serialize(new { values }), System.Text.Encoding.UTF8, "application/json"));
            res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
            return (await JsonOf(res)).GetProperty("id").GetInt64();
        }
        var id = await CreateAsync(parent, new() { [await TitleKey(_admin, parent)] = "表頭" });
        await CreateAsync(child, new() { [await TitleKey(_admin, child)] = "來源", [link.Key] = id, [qty.Key] = 7 });

        await SameScopeAsync("sales01", async sp =>
        {
            var read = await sp.GetRequiredService<ISender>().Send(new GetRecordRequest(id));
            read.IsSuccess.Should().BeTrue(read.Message);
            return JsonSerializer.SerializeToNode(read.Data, JsonSerializerOptions.Web)!["values"]!.AsObject().ContainsKey(total.Key);
        }, () => Readable(child, false), () => Readable(child, true));
    }

    [Fact]
    public async Task V638_TaskVisibility_ReadOfModule()
    {
        var (key, id) = await ModuleAsync();
        await SameScopeAsync("sales01", sp => AfterRequestAsync(sp, async () =>
                (await sp.GetRequiredService<TaskVisibilityService>().ForCurrentUserAsync(default)).Modules.Any(m => m.ModuleId == id)),
            () => Readable(key, false), () => Readable(key, true));
    }

    [Fact]
    public async Task V638_TaskReportCatalog_ReadOfModule()
    {
        var (key, id) = await ModuleAsync();
        await SameScopeAsync("sales01", sp => AfterRequestAsync(sp, async () =>
                (await sp.GetRequiredService<TaskReportSource>().CatalogAsync(ReportDatasets.Tasks, default))
                .Blocks.SelectMany(b => b.Fields).Single(f => f.Id == TaskReportFields.Module).Options.Any(o => o.Id == id)),
            () => Readable(key, false), () => Readable(key, true));
    }

    [Fact]
    public async Task V638_PeriodLockAccess_GroupMembership()
    {
        long group = 0;
        Db(db => group = db.Set<UserGroupMapping>().Where(m => m.UserId == "sales01").Select(m => m.GroupId).First());
        await SameScopeAsync("sales01", sp => AfterRequestAsync(sp, async () =>
                (await sp.GetRequiredService<PeriodLockAccess>().WhoAsync(default)).Groups.Contains(group)),
            () => Db(db => db.Set<UserGroupMapping>().RemoveRange(db.Set<UserGroupMapping>().Where(m => m.UserId == "sales01" && m.GroupId == group))),
            () => Db(db => db.Set<UserGroupMapping>().Add(new UserGroupMapping { UserId = "sales01", GroupId = group })));
    }

    [Fact]
    public async Task V638_Policy_SupervisorScope()
    {
        void Set(string value) => Db(db =>
        {
            var key = PolicyCatalog.TaskSupervisorScope.SettingKey;
            if (db.Set<SystemSetting>().SingleOrDefault(s => s.Key == key) is { } row) row.Value = value;
            else db.Set<SystemSetting>().Add(new SystemSetting { Key = key, Value = value });
        });
        Set("true");
        await SameScopeAsync("sales01", sp => AfterRequestAsync(sp, () =>
            sp.GetRequiredService<IPolicyReader>().BoolAsync(PolicyCatalog.TaskSupervisorScope, null, default)), () => Set("false"), () => Set("true"));
    }

    /// <summary>請求裡再送的請求不算新的一次：同一個請求前後一致，也不多查。</summary>
    [Fact]
    public async Task V638_NestedRequest_KeepsTheSameAnswer()
    {
        var (key, id) = await ModuleAsync();
        using var acting = ActingScope.Begin("sales01");
        using var scope = app.Services.CreateScope();
        var epoch = scope.ServiceProvider.GetRequiredService<GrantEpoch>();
        var visibility = scope.ServiceProvider.GetRequiredService<TaskVisibilityService>();
        using (epoch.Enter())
        {
            (await visibility.ForCurrentUserAsync(default)).Modules.Should().Contain(m => m.ModuleId == id);
            Readable(key, false);
            await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GetRecordRequest(0));
            (await visibility.ForCurrentUserAsync(default)).Modules.Should().Contain(m => m.ModuleId == id);
        }
        (await visibility.ForCurrentUserAsync(default)).Modules.Should().NotContain(m => m.ModuleId == id);
    }
}
