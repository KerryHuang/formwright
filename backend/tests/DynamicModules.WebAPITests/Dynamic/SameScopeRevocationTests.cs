using System.Text.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.PeriodLockService;
using DynamicModules.Application.Dynamic.PolicyService;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetPagedRecords;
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
        var id = await CreateAsync(parent, new() { [await TitleKey(_admin, parent)] = "表頭" });
        await CreateAsync(child, new() { [await TitleKey(_admin, child)] = "來源", [link.Key] = id, [qty.Key] = 7 });

        await SameScopeAsync("sales01", async sp =>
        {
            var read = await sp.GetRequiredService<ISender>().Send(new GetRecordRequest(id));
            read.IsSuccess.Should().BeTrue(read.Message);
            return JsonSerializer.SerializeToNode(read.Data, JsonSerializerOptions.Web)!["values"]!.AsObject().ContainsKey(total.Key);
        }, () => Readable(child, false), () => Readable(child, true));
    }

    /// <summary>
    /// 彙總看不看得到，由來源模組、它的表頭、兩邊的欄位與 program 的定義決定：同一個 scope 前一個請求已經讀過（而且追蹤）這些定義，
    /// 別的請求改了之後，下一個清單與單筆請求都要照新的定義遮。來源是明細模組，所以讀取權看它的表頭。
    /// </summary>
    [Theory]
    [InlineData("read")]
    [InlineData("sourceModule")]
    [InlineData("headerModule")]
    [InlineData("headerProgram")]
    [InlineData("linkField")]
    [InlineData("valueField")]
    public async Task V638_RollupSource_DefinitionChanged(string change)
    {
        var (parent, _) = await ModuleAsync();
        var (header, _) = await ModuleAsync();
        var line = await CreateModule(_admin);
        await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = header }, relation = "detail" });
        var link = await AddField(_admin, line, "reference", new { refTarget = new { kind = "module", key = parent } });
        var qty = await AddField(_admin, line, "decimal", new { scale = 0 });
        await Activate(_admin, line);
        app.GrantBusinessGroups(line);
        var total = await AddField(_admin, parent, "rollup", new { rollup = new { sourceFieldId = link.Id, function = "sum", aggregateFieldId = qty.Id } });
        var id = await CreateAsync(parent, new() { [await TitleKey(_admin, parent)] = "主檔" });
        await CreateAsync(header, new() { [await TitleKey(_admin, header)] = "來源單" },
            new() { [line] = [new { values = new Dictionary<string, object> { [await TitleKey(_admin, line)] = "列", [link.Key] = id, [qty.Key] = 7 } }] });

        void Allow(bool on) => Db(db =>
        {
            Module Of(string key) => db.Set<Module>().Single(m => m.Key == key);
            switch (change)
            {
                case "read":
                    var code = Of(header).ProgramCode;
                    foreach (var p in db.Set<GroupProgramPrivilege>().Where(p => p.ProgramCode == code)) p.CanRead = on;
                    break;
                case "sourceModule": Of(line).Status = on ? ModuleStatus.Active : ModuleStatus.Inactive; break;
                case "headerModule": Of(header).Status = on ? ModuleStatus.Active : ModuleStatus.Inactive; break;
                case "headerProgram":
                    var program = Of(header).ProgramCode;
                    db.Set<DynamicProgram>().Single(p => p.ProgramCode == program).Active = on;
                    break;
                case "linkField": db.Set<Field>().Single(f => f.Id == link.Id).Status = on ? FieldStatus.Active : FieldStatus.Inactive; break;
                case "valueField": db.Set<Field>().Single(f => f.Id == qty.Id).VisibilityRestricted = !on; break;
            }
        });
        await SameScopeAsync("sales01", async sp =>
        {
            var inList = (await ListAsync(sp, parent)).Single()["values"]!.AsObject().ContainsKey(total.Key);
            var read = await sp.GetRequiredService<ISender>().Send(new GetRecordRequest(id));
            read.IsSuccess.Should().BeTrue(read.Message);
            Json(read.Data)["values"]!.AsObject().ContainsKey(total.Key).Should().Be(inList, "清單與單筆一致");
            return inList;
        }, () => Allow(false), () => Allow(true));
    }

    /// <summary>被讀寫的模組自己的定義也一樣：關閉後不能再新增、欄位改成限定可見後清單不帶它。改定義一律遞增版次，和設計器相同。</summary>
    [Theory]
    [InlineData("closed")]
    [InlineData("restricted")]
    [InlineData("program")]
    public async Task V638_OwnModule_DefinitionChanged(string change)
    {
        var (key, _) = await ModuleAsync();
        var note = await AddField(_admin, key, "text");
        var title = await TitleKey(_admin, key);
        await CreateAsync(key, new() { [title] = "一筆", [note.Key] = "內容" });
        void Allow(bool on) => Db(db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == key);
            if (change == "closed") module.Status = on ? ModuleStatus.Active : ModuleStatus.Closed;
            if (change == "restricted") db.Set<Field>().Single(f => f.Id == note.Id).VisibilityRestricted = !on;
            if (change == "program") db.Set<DynamicProgram>().Single(p => p.ProgramCode == module.ProgramCode).Active = on;
            module.TouchVersion("admin", new DateTime(2026, 1, 1));
        });
        await SameScopeAsync("sales01", async sp =>
        {
            if (change == "restricted") return (await ListAsync(sp, key)).Single()["values"]!.AsObject().ContainsKey(note.Key);
            var values = new Dictionary<string, JsonElement?> { [title] = JsonSerializer.SerializeToElement("新的") };
            var created = await sp.GetRequiredService<ISender>().Send(new DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord.CreateRecordRequest(key, values));
            return created.IsSuccess;
        }, () => Allow(false), () => Allow(true));
    }

    /// <summary>讀取次數：同一個 scope 第二次請求不比第一次多，也不隨筆數成長（改用不追蹤的讀取之後沒有變成逐筆查）。</summary>
    [Fact]
    public async Task V638_ListReads_DoNotGrow()
    {
        var count = new OrderAmendTests.SelectCounter();
        using var counted = new TestApp();
        counted.Interceptors.Add(count);
        await new SameScopeRevocationTests(counted).ListReadsAsync(count);
    }

    private async Task ListReadsAsync(OrderAmendTests.SelectCounter count)
    {
        var (parent, _) = await ModuleAsync();
        var (child, _) = await ModuleAsync();
        var link = await AddField(_admin, child, "reference", new { refTarget = new { kind = "module", key = parent } });
        var qty = await AddField(_admin, child, "decimal", new { scale = 0 });
        await AddField(_admin, parent, "rollup", new { rollup = new { sourceFieldId = link.Id, function = "sum", aggregateFieldId = qty.Id } });
        var title = await TitleKey(_admin, parent);
        await CreateAsync(parent, new() { [title] = "0" });

        using var acting = ActingScope.Begin("sales01");
        using var scope = app.Services.CreateScope();
        async Task<int> ReadsAsync(int rows)
        {
            count.Take();
            (await ListAsync(scope.ServiceProvider, parent)).Should().HaveCount(rows);
            return count.Take();
        }
        var first = await ReadsAsync(1);
        var second = await ReadsAsync(1);
        for (var i = 1; i < 20; i++) await CreateAsync(parent, new() { [title] = $"{i}" });
        var many = await ReadsAsync(20);
        first.Should().BePositive();
        second.Should().BeLessThanOrEqualTo(first, "第二個請求重查的和第一個一樣多");
        many.Should().Be(second, "20 筆和 1 筆一樣多");
    }

    private async Task<long> CreateAsync(string module, Dictionary<string, object?> values, Dictionary<string, object[]>? details = null)
    {
        var res = await _admin.PostAsync($"{Base}/modules/{module}/records",
            new StringContent(JsonSerializer.Serialize(new { values, details = details ?? [] }), System.Text.Encoding.UTF8, "application/json"));
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private static JsonNode Json(object? data) => JsonSerializer.SerializeToNode(data, JsonSerializerOptions.Web)!;

    private static async Task<IReadOnlyList<JsonNode>> ListAsync(IServiceProvider sp, string module)
    {
        var res = await sp.GetRequiredService<ISender>().Send(new GetPagedRecordsRequest(module, 1, 50, null, [], [], null));
        res.IsSuccess.Should().BeTrue(res.Message);
        return Json(res.Data).AsObject().Select(p => p.Value).OfType<JsonArray>().Single(a => a.Count == 0 || a[0] is JsonObject o && o.ContainsKey("values")).ToList()!;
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

    /// <summary>期間鎖定的授權由兩份資料組成（使用者的群組、鎖定組的名單）：撤掉任一份，同 scope 的下一個清單、預覽、歷程請求都要看不到。</summary>
    [Theory]
    [InlineData("grant")]
    [InlineData("member")]
    public async Task V638_PeriodLock_ListPreviewAndHistory(string revoked)
    {
        long group = 0;
        Db(db => group = db.Set<UserGroupMapping>().Where(m => m.UserId == "sales01").Select(m => m.GroupId).First());
        var rig = new PeriodLocks.PeriodLockRig(app);
        var doc = await rig.SetupAsync(lockGroups: [group]);
        void Allow(bool on) => Db(db =>
        {
            if (revoked == "member")
            {
                if (on) db.Set<UserGroupMapping>().Add(new UserGroupMapping { UserId = "sales01", GroupId = group });
                else db.Set<UserGroupMapping>().RemoveRange(db.Set<UserGroupMapping>().Where(m => m.UserId == "sales01" && m.GroupId == group));
                return;
            }
            var id = db.Set<PeriodLockGroup>().Single(g => g.Code == doc.Code).Id;
            if (on) db.Set<PeriodLockGrant>().Add(new PeriodLockGrant { GroupId = id, UserGroupId = group, CanLock = true });
            else db.Set<PeriodLockGrant>().RemoveRange(db.Set<PeriodLockGrant>().Where(g => g.GroupId == id));
        });
        await SameScopeAsync("sales01", async sp =>
        {
            var sender = sp.GetRequiredService<ISender>();
            var list = await sender.Send(new ListPeriodLocksRequest());
            list.IsSuccess.Should().BeTrue(list.Message);
            var listed = ((PeriodLockListResponse)list.Data!).Groups.Any(g => g.Code == doc.Code);
            (await sender.Send(new PreviewPeriodLockRequest(doc.Code, new DateOnly(2020, 1, 31)))).IsSuccess.Should().Be(listed, "預覽");
            (await sender.Send(new GetPeriodLockHistoryRequest(doc.Code, 1, 5))).IsSuccess.Should().Be(listed, "歷程");
            return listed;
        }, () => Allow(false), () => Allow(true));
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
