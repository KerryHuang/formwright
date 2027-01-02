using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.RecordService.Commands.CreateRecord;
using DynamicModules.Application.Dynamic.RecordService.Commands.UpdateRecord;
using DynamicModules.Application.Dynamic.RecordService.Data;
using DynamicModules.Application.Dynamic.RecordService.Queries.GetRecord;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Mcp;
using DynamicModules.TestSupport;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// #638：同一個 scope 連送多個請求，中途模組定義被別的請求改了（主體欄位、流程的群組、模組狀態），下一個請求從入口、寫入到落盤後的檢查
/// 都要用資料庫現在的同一份定義，不能一半用新的、一半用上一個請求追蹤到的舊的。資料虛構。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class SameScopeDefinitionTests : IDisposable
{
    private readonly TestApp _app;
    private readonly HttpClient _admin;
    private readonly BetweenRequests _between = new();

    public SameScopeDefinitionTests()
    {
        _app = Mcp.McpTestKit.NewApp(services: s => s.AddSingleton<IPipelineBehavior<GetRecordRequest, ServiceResult>>(_between));
        _admin = _app.AsUser();
    }

    public void Dispose() => _app.Dispose();

    /// <summary>第一次讀完記錄之後執行一次：排在工具的「先讀」與「再改」兩個請求之間。</summary>
    private sealed class BetweenRequests : IPipelineBehavior<GetRecordRequest, ServiceResult>
    {
        public Func<Task>? Once { get; set; }

        public async Task<ServiceResult> Handle(GetRecordRequest request, RequestHandlerDelegate<ServiceResult> next, CancellationToken ct)
        {
            var result = await next();
            if (Once is not { } run) return result;
            Once = null;
            await run();
            return result;
        }
    }

    private void Db(Action<DynamicDbContext> change) => VisibilityTestKit.Db(_app, change);

    private T Read<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private static async Task OkAsync(HttpResponseMessage res) => res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());

    private async Task<(string Key, string Title)> ModuleAsync()
    {
        var key = await CreateModule(_admin);
        await Activate(_admin, key);
        _app.GrantBusinessGroups(key);
        return (key, await TitleKey(_admin, key));
    }

    private async Task<long> CreateAsync(HttpClient client, string module, Dictionary<string, object> values)
    {
        var res = await client.PostAsJsonAsync($"{Base}/modules/{module}/records", new { values });
        await OkAsync(res);
        return (await JsonOf(res)).GetProperty("id").GetInt64();
    }

    private long GroupOf(string user) => Read(db => db.Set<UserGroupMapping>().Where(m => m.UserId == user).OrderBy(m => m.GroupId).Select(m => m.GroupId).First());

    private string RowVersion(long id) => Read(db => db.Set<Record>().AsNoTracking().Single(r => r.Id == id).RowVersion);

    private string? Value(long id, string key) =>
        JsonDocument.Parse(Read(db => db.Set<Record>().AsNoTracking().Single(r => r.Id == id).ValuesJson)).RootElement.TryGetProperty(key, out var v) ? v.ToString() : null;

    private static Dictionary<string, JsonElement?> Values(string key, string value) => new() { [key] = JsonSerializer.SerializeToElement(value) };

    private Task<ServiceResult> UpdateAsync(IServiceProvider sp, long id, string key, string value) =>
        sp.GetRequiredService<ISender>().Send(new UpdateRecordRequest(id, Values(key, value), RowVersion(id)));

    private static async Task ReadRecordAsync(IServiceProvider sp, long id)
    {
        var read = await sp.GetRequiredService<ISender>().Send(new GetRecordRequest(id));
        read.IsSuccess.Should().BeTrue(read.Message);
    }

    /// <summary>每個群組都只看得到自己的。</summary>
    private void OwnOnly(string module) => Db(db =>
    {
        var id = db.Set<Module>().Single(m => m.Key == module).Id;
        db.Set<ModuleDataScope>().RemoveRange(db.Set<ModuleDataScope>().Where(s => s.ModuleId == id));
        foreach (var g in db.Set<PermissionGroup>().ToList()) db.Set<ModuleDataScope>().Add(new ModuleDataScope { ModuleId = id, GroupId = g.Id, Scope = DataScope.Own });
    });

    /// <summary>第一個請求讀到「還沒有主體欄位」，中途設了主體：把自己的記錄轉給同事就移出自己的範圍，整筆要回滾。</summary>
    [Fact]
    public async Task V638_SubjectSetInBetween_ReassignOutOfScope_RolledBack()
    {
        var (key, title) = await ModuleAsync();
        var owner = await AddField(_admin, key, "user");
        OwnOnly(key);
        var id = await CreateAsync(_app.AsUser("sales01"), key, new() { [title] = "我的", [owner.Key] = "sales01" });

        using var acting = ActingScope.Begin("sales01");
        using var scope = _app.Services.CreateScope();
        await ReadRecordAsync(scope.ServiceProvider, id);
        await OkAsync(await _admin.PutAsJsonAsync($"{Base}/modules/{key}/subject", new { personFieldId = owner.Id, departmentFieldId = (long?)null }));

        var moved = await UpdateAsync(scope.ServiceProvider, id, owner.Key, "sales03");
        moved.IsSuccess.Should().BeFalse();
        moved.Code.Should().Be("dynamic.scope.outOfScope");
        Value(id, owner.Key).Should().Be("sales01");
    }

    /// <summary>同一件事走 MCP 的 update_record：工具先讀記錄、再送修改，兩個請求在同一個 scope。</summary>
    [Fact]
    public async Task V638_Mcp_SubjectSetBetweenReadAndWrite_RolledBack()
    {
        Mcp.McpTestKit.EnableMcp(_app);
        const string user = Mcp.McpTestKit.UserId;
        var group = GroupOf("sales01");
        Db(db => db.Set<UserGroupMapping>().Add(new UserGroupMapping { UserId = user, GroupId = group }));
        var (key, title) = await ModuleAsync();
        var owner = await AddField(_admin, key, "user");
        OwnOnly(key);
        var id = await CreateAsync(_app.AsUser(user), key, new() { [title] = "我的", [owner.Key] = user });
        var token = Mcp.McpTestKit.IssueToken(_app, user, McpScopes.Join([McpScopes.BusinessRead, McpScopes.BusinessWrite])).Raw;
        await using var mcp = await Mcp.McpTestKit.ConnectAsync(_app, token);

        var ran = false;
        _between.Once = async () =>
        {
            await OkAsync(await _admin.PutAsJsonAsync($"{Base}/modules/{key}/subject", new { personFieldId = owner.Id, departmentFieldId = (long?)null }));
            ran = true;
        };
        var result = await mcp.CallToolAsync("update_record", new Dictionary<string, object?>
        {
            ["recordId"] = id, ["rowVersion"] = RowVersion(id), ["values"] = new Dictionary<string, object> { [owner.Key] = "sales03" },
            ["idempotencyKey"] = "k-" + Guid.NewGuid().ToString("N"),
        });
        ran.Should().BeTrue("中途真的改了定義");
        result.StructuredContent!.Value.TryGetProperty("error", out _).Should().BeTrue(result.StructuredContent.Value.GetRawText());
        Value(id, owner.Key).Should().Be(user);
    }

    /// <summary>流程的可修改群組、可轉移群組在中途改掉：不限 → 限定別組、原本有我 → 拿掉，都要擋；原本沒有我 → 加進來，要放行。</summary>
    [Theory]
    [InlineData("edit", "any", "other", false)]
    [InlineData("edit", "mine", "other", false)]
    [InlineData("edit", "other", "mine", true)]
    [InlineData("move", "any", "other", false)]
    [InlineData("move", "mine", "other", false)]
    [InlineData("move", "other", "mine", true)]
    public async Task V638_WorkflowGroupsChangedInBetween(string what, string before, string after, bool allowed)
    {
        var (key, title) = await ModuleAsync();
        var status = await AddField(_admin, key, "enum");
        async Task<long> OptionAsync(string name)
        {
            var res = await _admin.PostAsJsonAsync($"{Base}/fields/{status.Id}/options", new { label = new Dictionary<string, string> { ["zh-TW"] = name }, color = (string?)null });
            await OkAsync(res);
            return (await JsonOf(res)).GetProperty("id").GetInt64();
        }
        var draft = await OptionAsync("草稿");
        var sent = await OptionAsync("送出");
        long mine = GroupOf("sales01"), other = 0;
        Db(db => other = db.Set<PermissionGroup>().Where(g => !db.Set<UserGroupMapping>().Any(m => m.UserId == "sales01" && m.GroupId == g.Id)).OrderBy(g => g.Id).First().Id);
        long[] Groups(string who) => who switch { "mine" => [mine], "other" => [other], _ => [] };
        async Task SaveAsync(string who) => await OkAsync(await _admin.PutAsJsonAsync($"{Base}/modules/{key}/workflow", new
        {
            statusFieldId = status.Id, initialOptionId = draft,
            states = new object[] { new { optionId = draft, editGroupIds = what == "edit" && who != "any" ? Groups(who) : null }, new { optionId = sent } },
            transitions = new[] { new { from = draft, to = sent, groupIds = what == "move" ? Groups(who) : [] } },
        }));
        await SaveAsync(before);
        var id = await CreateAsync(_admin, key, new() { [title] = "一筆" });
        var (field, value) = what == "edit" ? (title, "改過") : (status.Key, $"opt_{sent}");
        var original = Value(id, field);

        using var acting = ActingScope.Begin("sales01");
        using var scope = _app.Services.CreateScope();
        await ReadRecordAsync(scope.ServiceProvider, id);
        await SaveAsync(after);

        var res = await UpdateAsync(scope.ServiceProvider, id, field, value);
        res.IsSuccess.Should().Be(allowed, res.Message);
        Value(id, field).Should().Be(allowed ? value : original);
    }

    /// <summary>第一次就讀到「已關閉」，中途重開：下一個請求可以寫入；再關閉又不行。</summary>
    [Fact]
    public async Task V638_ClosedFirst_ReopenedInBetween_Writable()
    {
        var (key, title) = await ModuleAsync();
        var id = await CreateAsync(_app.AsUser("sales01"), key, new() { [title] = "一筆" });
        void Set(ModuleStatus status) => Db(db =>
        {
            var module = db.Set<Module>().Single(m => m.Key == key);
            module.Status = status;
            module.TouchVersion("admin", new DateTime(2026, 1, 1));
        });
        Set(ModuleStatus.Closed);

        using var acting = ActingScope.Begin("sales01");
        using var scope = _app.Services.CreateScope();
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        await ReadRecordAsync(scope.ServiceProvider, id);
        (await UpdateAsync(scope.ServiceProvider, id, title, "關閉時")).IsSuccess.Should().BeFalse();
        Set(ModuleStatus.Active);
        var changed = await UpdateAsync(scope.ServiceProvider, id, title, "重開後");
        changed.IsSuccess.Should().BeTrue(changed.Message);
        var added = await sender.Send(new CreateRecordRequest(key, Values(title, "重開後新增")));
        added.IsSuccess.Should().BeTrue(added.Message);
        Set(ModuleStatus.Closed);
        (await UpdateAsync(scope.ServiceProvider, id, title, "又關閉")).IsSuccess.Should().BeFalse();
        Value(id, title).Should().Be("重開後");
    }

    /// <summary>請求裡再送的請求不換代：外層手上的定義還是追蹤中的同一份，改了照樣存得進去。</summary>
    [Fact]
    public async Task V638_NestedRequest_KeepsTrackedDefinitions()
    {
        var (key, _) = await ModuleAsync();
        using var acting = ActingScope.Begin("admin");
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var epoch = scope.ServiceProvider.GetRequiredService<GrantEpoch>();
        using (epoch.Enter())
        {
            var module = await db.Set<Module>().Include(m => m.Blocks).ThenInclude(b => b.Fields).SingleAsync(m => m.Key == key);
            await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GetRecordRequest(0));
            db.Entry(module).State.Should().Be(EntityState.Unchanged);
            (await db.Set<Module>().SingleAsync(m => m.Key == key)).Should().BeSameAs(module);
        }
    }

    /// <summary>上一個請求留下還沒存的定義修改：換代不可以丟掉它。</summary>
    [Fact]
    public async Task V638_UnsavedDefinition_SurvivesTheNextRequest()
    {
        var (key, _) = await ModuleAsync();
        using var acting = ActingScope.Begin("admin");
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        var module = await db.Set<Module>().Include(m => m.Blocks).ThenInclude(b => b.Fields).SingleAsync(m => m.Key == key);
        module.Blocks[0].Fields[0].Sequence = 77;
        await scope.ServiceProvider.GetRequiredService<ISender>().Send(new GetRecordRequest(0));
        db.SaveForTests();
        Read(d => d.Set<Field>().Single(f => f.Id == module.Blocks[0].Fields[0].Id).Sequence).Should().Be(77);
    }
}
