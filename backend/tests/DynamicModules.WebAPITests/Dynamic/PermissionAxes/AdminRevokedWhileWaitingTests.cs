using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.AccountService.Commands.DeleteGroup;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddBlock;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using FluentAssertions;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PermissionAxes;

/// <summary>
/// 等寫入鎖期間資格被撤銷（管理資格 #569、設計器資格 #600）：請求開始時還是管理員，排到交易時已經不是，寫入要回 403 且什麼都沒寫。
/// 排隊用替換過的交易管理做成固定順序：第一個請求通過交易外的資格檢查、正要開交易時，另一個管理員的請求先撤銷它的資格並提交。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AdminRevokedWhileWaitingTests : IDisposable
{
    private readonly Pause _pause = new();
    private readonly TestApp _app = new();
    private PaxWorld _world = null!;

    public AdminRevokedWhileWaitingTests() => _app.ExtraServices = s => PauseTransactions(s, _pause);

    internal static void PauseTransactions(IServiceCollection s, Pause pause)
    {
        var original = s.Last(d => d.ServiceType == typeof(ITransactionManager));
        s.RemoveAll<ITransactionManager>();
        s.AddSingleton(pause);
        s.AddScoped<ITransactionManager>(sp => new PausingTransactions(
            (ITransactionManager)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), pause));
    }

    public void Dispose() => _app.Dispose();

    /// <summary>下一個最外層交易開始之前先跑一次 <see cref="Before"/>。</summary>
    internal sealed class Pause
    {
        private Func<Task>? _before;
        public void Before(Func<Task> action) => _before = action;
        public Func<Task>? Take() => Interlocked.Exchange(ref _before, null);
        public bool Ran => _before is null;
    }

    private sealed class PausingTransactions(ITransactionManager inner, Pause pause) : ITransactionManager
    {
        public bool IsActive => inner.IsActive;

        public async Task<ITransactionScopeHandle> BeginAsync(CancellationToken ct)
        {
            if (!inner.IsActive && pause.Take() is { } before) await before();
            return await inner.BeginAsync(ct);
        }
    }

    private T Db<T>(Func<DynamicDbContext, T> read)
    {
        using var scope = _app.Services.CreateScope();
        return read(scope.ServiceProvider.GetRequiredService<DynamicDbContext>());
    }

    private async Task SetUpAsync()
    {
        _world = await PaxWorld.CreateAsync(_app, modules: false);
        using var scope = _app.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        db.Set<AppUser>().Add(new AppUser { UserId = "second", DisplayName = "第二位管理員", IsSystemAdmin = true });
        await db.SaveChangesAsync();
    }

    private async Task OkAsync(Task<HttpResponseMessage> send)
    {
        var res = await send;
        res.IsSuccessStatusCode.Should().BeTrue(await res.Content.ReadAsStringAsync());
    }

    private Task DemoteAsync(string user) => OkAsync(_world.As("admin").PutAsJsonAsync($"{Base}/admin/users/{user}",
        new { displayName = user, groupIds = Array.Empty<long>(), isSystemAdmin = false }));

    private Task DeactivateAsync(string user) => OkAsync(_world.As("admin").PostAsync($"{Base}/admin/users/{user}/deactivate", null));

    public enum Revoke { Demote, Deactivate }

    /// <summary>系統管理員的寫入：群組成員、刪除群組、使用者、系統權限、部門（組織管理）。</summary>
    [Theory]
    [InlineData("members", Revoke.Demote)]
    [InlineData("members", Revoke.Deactivate)]
    [InlineData("deleteGroup", Revoke.Demote)]
    [InlineData("user", Revoke.Demote)]
    [InlineData("systemPrivileges", Revoke.Demote)]
    [InlineData("department", Revoke.Demote)]
    public async Task SystemAdmin_RevokedWhileWaiting_403_NothingWritten(string write, Revoke revoke)
    {
        await SetUpAsync();
        var group = _world.GDesign;
        List<string> State() => Db(db => db.Set<UserGroupMapping>().AsNoTracking().Where(m => m.GroupId == group).Select(m => "m:" + m.UserId).ToList()
            .Concat(db.Set<PermissionGroup>().AsNoTracking().Where(g => g.Id == group).ToList().Select(g => "g:" + g.Key))
            .Concat(db.Set<GroupProgramPrivilege>().AsNoTracking().Where(p => p.GroupId == group).ToList().Select(p => $"p:{p.ProgramCode}:{p.CanRead}{p.CanEdit}"))
            .Concat(db.Set<AppUser>().AsNoTracking().Where(u => u.UserId == "li").ToList().Select(u => $"u:{u.DisplayName}:{u.IsSystemAdmin}"))
            .Concat(db.Set<Department>().AsNoTracking().ToList().Select(d => $"d:{d.Id}")).Order(StringComparer.Ordinal).ToList());
        var before = State();
        var second = _world.As("second");
        _pause.Before(() => revoke == Revoke.Demote ? DemoteAsync("second") : DeactivateAsync("second"));

        var res = write switch
        {
            "members" => await second.PutAsJsonAsync($"{Base}/admin/groups/{group}/members", new { userIds = new[] { "li" } }),
            "deleteGroup" => await second.DeleteAsync($"{Base}/admin/groups/{group}"),
            "user" => await second.PutAsJsonAsync($"{Base}/admin/users/li", new { displayName = "改名", groupIds = Array.Empty<long>(), isSystemAdmin = true }),
            "systemPrivileges" => await second.PutAsJsonAsync($"{Base}/admin/groups/{group}/system-privileges",
                new { designer = new { read = true, add = false, edit = false, delete = false }, permissionAdmin = true, organizationAdmin = false }),
            _ => await second.PostAsJsonAsync($"{Base}/departments", new { code = "d-new", name = new Dictionary<string, string> { ["zh-TW"] = "新部門" }, parentId = (long?)null, managerUserId = (string?)null, sortOrder = 0, active = true })
        };

        _pause.Ran.Should().BeTrue();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        State().Should().Equal(before);
    }

    /// <summary>模組權限存檔看「權限設定」：非系統管理員靠群組取得，等待期間被移出群組。</summary>
    [Fact]
    public async Task ModulePermissions_PermissionAdminRevokedWhileWaiting_403_NothingWritten()
    {
        await SetUpAsync();
        var module = await CreateModule(_world.As("admin"));
        await Activate(_world.As("admin"), module);
        var chen = _world.As(PaxWorld.Chen);
        var body = JsonNode.Parse(await _world.As("admin").GetStringAsync($"{Base}/modules/{module}/permissions"))!;
        body["groups"]!.AsArray().Clear();
        body["groups"]!.AsArray().Add(System.Text.Json.JsonSerializer.SerializeToNode(PaxWorld.Grp(_world.GBoth, PaxWorld.Priv(read: true, edit: true))));
        int Rows() => Db(db => db.Set<GroupProgramPrivilege>().AsNoTracking().Count(p => p.GroupId == _world.GBoth && p.ProgramCode != SystemProgramCodes.Designer && p.ProgramCode != SystemProgramCodes.PermissionAdmin));
        Rows().Should().Be(0);
        _pause.Before(() => OkAsync(_world.As("admin").PutAsJsonAsync($"{Base}/admin/groups/{_world.GBoth}/members", new { userIds = new[] { "li" } })));

        var res = await chen.PutAsJsonAsync($"{Base}/modules/{module}/permissions", body);

        _pause.Ran.Should().BeTrue();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        (await JsonOf(res)).GetProperty("code").GetString().Should().Be("permissionAdminRequired");
        Rows().Should().Be(0);
        // 資格還在的人照常存得進去
        (await _world.As("admin").PutAsJsonAsync($"{Base}/modules/{module}/permissions", body)).StatusCode.Should().Be(HttpStatusCode.OK);
        Rows().Should().Be(1);
    }

    /// <summary>積木包開啟：巢狀請求很多的入口也一樣，整包都沒開。</summary>
    [Fact]
    public async Task OpenApp_RevokedWhileWaiting_403_NothingOpened()
    {
        await SetUpAsync();
        _pause.Before(() => DemoteAsync("second"));

        var res = await _world.As("second").PostAsJsonAsync($"{Base}/apps/packages/inventory/open", OpenAppBenchmarkTests.CreateAllGroups("inventory"));

        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        Db(db => db.Set<App>().Count()).Should().Be(0);
    }

    /// <summary>改整合的通知群組（#576）：等待期間被降級，通知群組、登記與稽核都沒動。</summary>
    [Theory]
    [InlineData(Revoke.Demote)]
    [InlineData(Revoke.Deactivate)]
    public async Task IntegrationNotify_RevokedWhileWaiting_403_NothingWritten_576(Revoke revoke)
    {
        await SetUpAsync();
        var admin = _world.As("admin");
        foreach (var json in new[] { AppUpgradeIntegrationNotifyTests.SrcPackage, AppUpgradeIntegrationNotifyTests.JobPackage("1.0.0", ["gx"]) })
            await OkAsync(admin.PostAsync($"{Base}/apps/packages/import", new StringContent(json, System.Text.Encoding.UTF8, "application/json")));
        await OkAsync(admin.PostAsJsonAsync($"{Base}/apps/packages/{AppUpgradeIntegrationNotifyTests.Src}/open", new { groupMap = new Dictionary<string, object>() }));
        await OkAsync(admin.PostAsJsonAsync($"{Base}/apps/packages/{AppUpgradeIntegrationNotifyTests.Job}/open",
            new { groupMap = new Dictionary<string, object>
                { ["gx"] = new { mode = "map", groupId = _world.GDesign }, ["gy"] = new { mode = "skip" }, ["idle"] = new { mode = "skip" } } }));
        await OkAsync(admin.PutAsJsonAsync($"{Base}/apps/{AppUpgradeIntegrationNotifyTests.Job}/integrations/fromSrc", new { enabled = true }));
        List<string> State() => Db(db => db.Set<ModuleEvent>().AsNoTracking().ToList().Select(e => $"e:{e.Key}:{string.Join(",", e.Definition.Amend?.NotifyGroupIds ?? [])}")
            .Concat(db.Set<AppIntegration>().AsNoTracking().ToList().Select(i => i.ItemsJson!))
            .Append($"a:{db.Set<AuditLogEntry>().Count(a => a.Action == "app.integrationNotify" && a.Result == AuditResult.Success)}").ToList());
        var before = State();
        var detail = await JsonOf(await admin.GetAsync($"{Base}/apps/{AppUpgradeIntegrationNotifyTests.Job}"));
        var token = detail.GetProperty("integrations")[0].GetProperty("notifyEvents")[0].TryGetProperty("token", out var t) ? t.GetString() : null;
        var second = _world.As("second");
        _pause.Before(() => revoke == Revoke.Demote ? DemoteAsync("second") : DeactivateAsync("second"));

        var res = await second.PutAsJsonAsync($"{Base}/apps/{AppUpgradeIntegrationNotifyTests.Job}/integrations/fromSrc/events/{AppUpgradeIntegrationNotifyTests.Event}/notify",
            new { groupIds = new[] { _world.GBoth }, token });

        _pause.Ran.Should().BeTrue();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        State().Should().Equal(before);
    }

    // ── 設計器資格（#600）。所有設計器寫入由 DesignerAccessBehaviorTests 窮舉；這裡走完整 API 確認主要路徑 ──

    /// <summary>模組、區塊、欄位、檢視：會被設計器寫入改到的東西都看。</summary>
    private List<string> DesignState() => Db(db =>
        db.Set<Module>().AsNoTracking().ToList().Select(m => $"m:{m.Key}:{m.Version}:{m.Status}:{m.NameI18n.Resolve("zh-TW")}")
            .Concat(db.Set<Block>().AsNoTracking().ToList().Select(b => $"b:{b.Id}:{b.LabelI18n.Resolve("zh-TW")}"))
            .Concat(db.Set<Field>().AsNoTracking().ToList().Select(f => $"f:{f.Id}:{f.Status}:{f.LabelI18n.Resolve("zh-TW")}"))
            .Concat(db.Set<ListView>().AsNoTracking().ToList().Select(v => $"v:{v.Id}")).Order(StringComparer.Ordinal).ToList());

    private static Dictionary<string, string> Zh(string text) => new() { ["zh-TW"] = text };

    [Theory]
    [InlineData("createModule", Revoke.Demote)]
    [InlineData("createModule", Revoke.Deactivate)]
    [InlineData("deactivateModule", Revoke.Demote)]
    [InlineData("deleteModule", Revoke.Demote)]
    [InlineData("addBlock", Revoke.Demote)]
    [InlineData("addField", Revoke.Demote)]
    [InlineData("addField", Revoke.Deactivate)]
    [InlineData("fieldStatus", Revoke.Demote)]
    [InlineData("deleteField", Revoke.Demote)]
    [InlineData("sharedView", Revoke.Demote)]
    public async Task Designer_RevokedWhileWaiting_403_NothingWritten_600(string write, Revoke revoke)
    {
        await SetUpAsync();
        var admin = _world.As("admin");
        var module = await CreateModule(admin);
        var (fieldId, _, blockId) = await AddField(admin, module, "text");
        await Activate(admin, module);
        // 共用檢視先過模組的讀取權，設計器資格由 handler 自己看
        await OkAsync(admin.PutAsJsonAsync($"{Base}/modules/{module}/permissions", new { groups = new[] { PaxWorld.Grp(_world.GBoth, PaxWorld.Priv(read: true)) } }));
        await OkAsync(admin.PutAsJsonAsync($"{Base}/admin/groups/{_world.GBoth}/members", new { userIds = new[] { PaxWorld.Wang } }));
        var before = DesignState();
        var wang = _world.As(PaxWorld.Wang);
        _pause.Before(() => revoke == Revoke.Demote
            ? RemoveDesignerAsync()
            : DeactivateAsync(PaxWorld.Wang));

        var res = write switch
        {
            "createModule" => await wang.PostAsJsonAsync($"{Base}/modules", new { key = NewKey(), name = Zh("新模組") }),
            "deactivateModule" => await wang.PostAsync($"{Base}/modules/{module}/deactivate", null),
            "deleteModule" => await wang.DeleteAsync($"{Base}/modules/{module}?purged=0"),
            "addBlock" => await wang.PostAsJsonAsync($"{Base}/modules/{module}/blocks", new { label = Zh("新區塊") }),
            "addField" => await wang.PostAsJsonAsync($"{Base}/modules/{module}/fields", new { blockId, type = "text", label = Zh("新欄位"), config = new { } }),
            "fieldStatus" => await wang.PutAsJsonAsync($"{Base}/fields/{fieldId}/status", new { status = "Inactive" }),
            "deleteField" => await wang.DeleteAsync($"{Base}/fields/{fieldId}?purged=0"),
            _ => await wang.PostAsJsonAsync($"{Base}/modules/{module}/views",
                new { name = Zh("共用"), shared = true, columns = new[] { fieldId }, sort = Array.Empty<object>(), isDefault = false }),
        };

        _pause.Ran.Should().BeTrue();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        DesignState().Should().Equal(before);

        // 兩個群組的設計器權限都收回，模組讀取權留著
        async Task RemoveDesignerAsync()
        {
            foreach (var group in new[] { _world.GDesign, _world.GBoth })
                await OkAsync(admin.PutAsJsonAsync($"{Base}/admin/groups/{group}/system-privileges",
                    new { designer = new { read = false, add = false, edit = false, delete = false }, permissionAdmin = false, organizationAdmin = false }));
        }
    }

    /// <summary>等待期間資格沒被動到的設計者照常寫得進去：重查不會誤擋。</summary>
    [Fact]
    public async Task Designer_StillEntitledAfterWaiting_Writes_600()
    {
        await SetUpAsync();
        _pause.Before(() => DemoteAsync("second"));

        var res = await _world.As(PaxWorld.Wang).PostAsJsonAsync($"{Base}/modules", new { key = NewKey(), name = Zh("新模組") });

        _pause.Ran.Should().BeTrue();
        res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
    }

    /// <summary>共用主檔的設計另外要系統管理員：等待期間被降級、但還留著設計器權限，一樣擋下。</summary>
    [Fact]
    public async Task MasterDesigner_DemotedButStillDesigner_403_NothingWritten_600()
    {
        await SetUpAsync();
        var admin = _world.As("admin");
        var module = await CreateModule(admin);
        _world.Write(db => db.Set<App>().Add(new App
        {
            Key = "pax-master", Kind = AppKind.Master, NameI18n = new([KeyValuePair.Create("zh-TW", "測試主檔")]), PackageVersion = "1.0.0", Source = "imported",
            RowVersion = "r", Modules = [new AppModule { Code = "m", ModuleId = db.Set<Module>().Single(m => m.Key == module).Id }],
        }));
        _world.Write(db => db.Set<UserGroupMapping>().Add(new UserGroupMapping { GroupId = _world.GDesign, UserId = "second" }));
        var before = DesignState();
        _pause.Before(() => OkAsync(admin.PutAsJsonAsync($"{Base}/admin/users/second",
            new { displayName = "second", groupIds = new[] { _world.GDesign }, isSystemAdmin = false })));

        var res = await _world.As("second").PostAsJsonAsync($"{Base}/modules/{module}/blocks", new { label = Zh("新區塊") });

        _pause.Ran.Should().BeTrue();
        res.StatusCode.Should().Be(HttpStatusCode.Forbidden, await res.Content.ReadAsStringAsync());
        DesignState().Should().Equal(before);
    }

    /// <summary>
    /// 同一個請求裡帳號已經被追蹤（例：先送過一次管理請求），之後才被降級：巢狀的主檔寫入只有交易外那一層檢查，
    /// 要讀資料庫現在的值，不能用追蹤中的舊值；系統管理寫入另有鎖內重查，兩種都要擋下（#600 第二輪）。
    /// </summary>
    [Theory]
    [InlineData("master")]
    [InlineData("systemAdmin")]
    public async Task TrackedAccount_DemotedLater_NestedWrite_403_600(string write)
    {
        await SetUpAsync();
        var module = await MasterModuleAsync();
        var before = DesignState();
        using var scope = _app.Services.CreateScope();
        using var acting = ActingScope.Begin("second");
        var tracked = await scope.ServiceProvider.GetRequiredService<IAccountRepository>().GetTrackedAsync("second", default);
        tracked!.IsSystemAdmin.Should().BeTrue();
        await OkAsync(_world.As("admin").PutAsJsonAsync($"{Base}/admin/users/second",
            new { displayName = "second", groupIds = new[] { _world.GDesign }, isSystemAdmin = false }));

        // 外層交易先開著（同 MCP 設計寫入的外殼）：巢狀的設計請求在鎖內不再重查，只剩 MasterDesignerBehavior 這一層
        var sender = scope.ServiceProvider.GetRequiredService<ISender>();
        var res = await ActivatorUtilities.CreateInstance<TransactionBehavior<OuterWrite, ServiceResult>>(scope.ServiceProvider).Handle(new OuterWrite(),
            () => write == "master"
                ? sender.Send(new AddBlockRequest(module, new([KeyValuePair.Create("zh-TW", "新區塊")]), Designer: true))
                : sender.Send(new DeleteGroupRequest(_world.GDesign)), default);

        res.IsForbidden.Should().BeTrue();
        DesignState().Should().Equal(before);
        Db(db => db.Set<PermissionGroup>().Any(g => g.Id == _world.GDesign)).Should().BeTrue();
    }

    private sealed record OuterWrite : ITransactionalRequest;

    private async Task<string> MasterModuleAsync()
    {
        var module = await CreateModule(_world.As("admin"));
        _world.Write(db => db.Set<App>().Add(new App
        {
            Key = "pax-master", Kind = AppKind.Master, NameI18n = new([KeyValuePair.Create("zh-TW", "測試主檔")]), PackageVersion = "1.0.0", Source = "imported",
            RowVersion = "r", Modules = [new AppModule { Code = "m", ModuleId = db.Set<Module>().Single(m => m.Key == module).Id }],
        }));
        return module;
    }
}
