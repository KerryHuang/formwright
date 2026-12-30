using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using DynamicModules.Application.Common;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PermissionAxes;

/// <summary>
/// 等寫入鎖期間資格被撤銷（#569）：請求開始時還是管理員，排到交易時已經不是，寫入要回 403 且什麼都沒寫。
/// 排隊用替換過的交易管理做成固定順序：第一個請求通過交易外的資格檢查、正要開交易時，另一個管理員的請求先撤銷它的資格並提交。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class AdminRevokedWhileWaitingTests : IDisposable
{
    private readonly Pause _pause = new();
    private readonly TestApp _app = new();
    private PaxWorld _world = null!;

    public AdminRevokedWhileWaitingTests() => _app.ExtraServices = s =>
    {
        var original = s.Last(d => d.ServiceType == typeof(ITransactionManager));
        s.RemoveAll<ITransactionManager>();
        s.AddSingleton(_pause);
        s.AddScoped<ITransactionManager>(sp => new PausingTransactions(
            (ITransactionManager)ActivatorUtilities.CreateInstance(sp, original.ImplementationType!), _pause));
    };

    public void Dispose() => _app.Dispose();

    /// <summary>下一個最外層交易開始之前先跑一次 <see cref="Before"/>。</summary>
    private sealed class Pause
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
}
