using System.Net.Http.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic.PermissionAxes;

/// <summary>
/// #616：手動啟動的 Demo 產生以管理員身分在背景跑，發起人的資格只在按下時查過。背景工作拿到寫入鎖之後要再查一次發起人，
/// 資格不在了就停下、留下原因、什麼都沒寫。真正的產生由 <see cref="StoppingPeople"/> 在第一步攔下，走到那裡就表示沒被資格擋下。
/// </summary>
[Trait("Category", "Postgres")]
public sealed class DemoRequesterRevokedTests : IDisposable
{
    private const string Reached = "測試：開始產生了";
    private const string Generate = $"{Base}/demo-data/generate";

    private readonly AdminRevokedWhileWaitingTests.Pause _pause = new();
    private readonly TestApp _app = new(seedDemoPeople: false);
    private PaxWorld _world = null!;

    /// <summary>先真的寫一個帳號再停下：沒被資格擋下的那次也要整批回滾。</summary>
    private sealed class StoppingPeople(DynamicDbContext db) : IDemoPeople
    {
        public Task<IReadOnlyList<string>> ConflictsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>([]);

        public async Task AddAsync(CancellationToken ct)
        {
            db.Set<AppUser>().Add(new AppUser { UserId = "demo-first", DisplayName = "第一個示範帳號" });
            await db.SaveForTestsAsync(ct);
            throw new InvalidOperationException(Reached);
        }
    }

    public DemoRequesterRevokedTests() => _app.ExtraServices = s =>
    {
        AdminRevokedWhileWaitingTests.PauseTransactions(s, _pause);
        s.RemoveAll<IDemoPeople>();
        s.AddScoped<IDemoPeople, StoppingPeople>();
    };

    public void Dispose() => _app.Dispose();

    public enum Change { Nothing, Demote, Deactivate, LeaveGroup, LoseDesignerAdd, LoseDesignerEdit, LosePermissionAdmin }

    [Theory]
    [InlineData("second", Change.Nothing)]
    [InlineData("second", Change.Demote)]
    [InlineData("second", Change.Deactivate)]
    [InlineData(PaxWorld.Chen, Change.Nothing)]
    [InlineData(PaxWorld.Chen, Change.Deactivate)]
    [InlineData(PaxWorld.Chen, Change.LeaveGroup)]
    [InlineData(PaxWorld.Chen, Change.LoseDesignerAdd)]
    [InlineData(PaxWorld.Chen, Change.LoseDesignerEdit)]
    [InlineData(PaxWorld.Chen, Change.LosePermissionAdmin)]
    public async Task V616_Background_generation_stops_when_the_requester_lost_the_right(string requester, Change change)
    {
        _world = await PaxWorld.CreateAsync(_app, modules: false);
        _world.Db(db =>
        {
            db.Set<AppUser>().Add(new AppUser { UserId = "second", DisplayName = "第二位管理員", IsSystemAdmin = true });
            return db.SaveChanges();
        });
        (int, int, int, int) Rows() => _world.Db(db => (db.Set<AppUser>().Count(), db.Set<PermissionGroup>().Count(), db.Set<Module>().Count(), db.Set<App>().Count()));
        var before = Rows();
        // 發起時資格還在；輪到背景工作開交易之前才撤銷
        var ran = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _pause.Before(async () =>
        {
            try { await ApplyAsync(requester, change); ran.SetResult(); }
            catch (Exception ex) { ran.SetException(ex); throw; }
        });

        (await _world.As(requester).PostAsync(Generate, null)).IsSuccessStatusCode.Should().BeTrue();
        await ran.Task.WaitAsync(TimeSpan.FromSeconds(60));
        var done = await DoneAsync();

        done.State.Should().Be(DemoRunState.Failed);
        done.Message!.Resolve("zh-TW").Should().Be(change == Change.Nothing ? Reached : MessageText.Get("zh-TW", MessageText.DemoRequesterRevoked));
        Rows().Should().Be(before);
        // 原因照看的人的語系顯示，不是產生當下的語系
        foreach (var locale in new[] { "zh-TW", "en-US", "th", "vi" })
            (await ShownAsync(locale)).Should().Be(change == Change.Nothing ? Reached : MessageText.Get(locale, MessageText.DemoRequesterRevoked), locale);
        // 停下之後可以重新發起，不會卡在產生中
        (await _world.As("admin").PostAsync(Generate, null)).IsSuccessStatusCode.Should().BeTrue();
        var again = await DoneAsync();
        (again.State, again.Message!.Resolve("zh-TW"), again.Conflicts.Count).Should().Be((DemoRunState.Failed, Reached, 0));
        again.StartedAt.Should().NotBeNull().And.BeOnOrAfter(done.FinishedAt!.Value);
        again.FinishedAt.Should().NotBeNull();
        Rows().Should().Be(before, "重試那次也整批回滾");
    }

    private async Task<string?> ShownAsync(string locale)
    {
        var client = _world.As("admin");
        client.DefaultRequestHeaders.Add("X-Locale", locale);
        var status = await JsonOf(await client.GetAsync($"{Base}/demo-data"));
        status.GetProperty("state").GetString().Should().Be("failed");
        return status.GetProperty("message").GetString();
    }

    /// <summary>啟動時自動產生沒有發起人，不查。</summary>
    [Fact]
    public async Task V616_Startup_generation_has_no_requester()
    {
        _world = await PaxWorld.CreateAsync(_app, modules: false);
        _app.Services.GetRequiredService<IDemoDataRunner>().TryStart(startup: true).Should().BeTrue();
        (await DoneAsync()).Message!.Resolve("zh-TW").Should().Be(Reached);
    }

    private async Task<DemoRunSnapshot> DoneAsync()
    {
        var runner = _app.Services.GetRequiredService<IDemoDataRunner>();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        while (runner.Current.State == DemoRunState.Running) await Task.Delay(50, limit.Token);
        return runner.Current;
    }

    private async Task ApplyAsync(string user, Change change)
    {
        var admin = _world.As("admin");
        var sent = change switch
        {
            Change.Nothing => null,
            Change.Demote => await admin.PutAsJsonAsync($"{Base}/admin/users/{user}", new { displayName = user, groupIds = Array.Empty<long>(), isSystemAdmin = false }),
            Change.Deactivate => await admin.PostAsync($"{Base}/admin/users/{user}/deactivate", null),
            Change.LeaveGroup => await admin.PutAsJsonAsync($"{Base}/admin/groups/{_world.GBoth}/members", new { userIds = Array.Empty<string>() }),
            _ => await admin.PutAsJsonAsync($"{Base}/admin/groups/{_world.GBoth}/system-privileges", new
            {
                designer = new { read = true, add = change != Change.LoseDesignerAdd, edit = change != Change.LoseDesignerEdit, delete = false },
                permissionAdmin = change != Change.LosePermissionAdmin, organizationAdmin = false
            })
        };
        if (sent is not null) sent.IsSuccessStatusCode.Should().BeTrue(await sent.Content.ReadAsStringAsync());
    }
}
