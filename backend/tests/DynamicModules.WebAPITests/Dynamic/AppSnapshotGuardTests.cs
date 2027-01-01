using System.Net.Http.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>
/// 應用程式快照（<see cref="AppSnapshots"/>）的 fail-closed 守衛：每個案例都先讓另一個主機把快照暖好，
/// 再證明「不屬於預設 admin 乾淨主機」的情況一律真的開（<c>SnapshotState.Broken</c>），而且結果與沒有快照時相同。
/// </summary>
public sealed class AppSnapshotGuardTests
{
    private const string Url = $"{ApiTestKit.Base}/apps/packages/crm/open";
    private static readonly object Body = new { groupMap = new { sales = new { mode = "skip" }, manager = new { mode = "skip" } } };

    /// <summary>用另一個預設主機開一次，讓這把鍵一定已有快照（已有就直接用）。</summary>
    private static async Task WarmAsync()
    {
        using var warm = new TestApp();
        await AppSnapshots.OpenPackageAsync(warm.AsUser(), Url, Body);
        warm.SnapshotState.Broken.Should().BeFalse("暖快照的主機本身是乾淨的預設主機");
    }

    [Fact]
    public async Task PlainAdminHost_AfterWarm_UsesTheSnapshot()
    {
        await WarmAsync();
        using var app = new TestApp();
        var res = await AppSnapshots.OpenPackageAsync(app.AsUser(), Url, Body);

        res.GetProperty("key").GetString().Should().Be("crm");
        app.SnapshotState.Broken.Should().BeFalse();
        app.SnapshotState.Chain.Should().NotBeEmpty("走了快照路徑（命中或建立）");
    }

    /// <summary>帶連線來源的主機（要接 MCP 的測試）：同一種的共用快照，不和預設主機共用。</summary>
    [Fact]
    public async Task HostWithConnectionSource_SharesOnlyWithItsOwnKind()
    {
        await WarmAsync();
        using var plain = new TestApp();
        await AppSnapshots.OpenPackageAsync(plain.AsUser(), Url, Body);
        using var first = Mcp.McpTestKit.NewSnapshotApp();
        await AppSnapshots.OpenPackageAsync(first.AsUser(), Url, Body);
        using var second = Mcp.McpTestKit.NewSnapshotApp();
        (await AppSnapshots.OpenPackageAsync(second.AsUser(), Url, Body)).GetProperty("key").GetString().Should().Be("crm");

        (first.SnapshotState.Broken, second.SnapshotState.Broken).Should().Be((false, false));
        second.SnapshotState.Restores.Should().Be(1, "第二個主機直接用快照");
        second.SnapshotState.Chain.Should().Be(first.SnapshotState.Chain).And.NotBe(plain.SnapshotState.Chain);
    }

    [Fact]
    public async Task ExecuteUpdateBeforeOpen_IsKept_AndHostFallsBackToRealOpen()
    {
        await WarmAsync();
        using var app = new TestApp();
        var admin = app.AsUser();
        using (var scope = app.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppUser>()
                .Where(u => u.UserId == "sales01").ExecuteUpdateAsync(s => s.SetProperty(u => u.MustChangePassword, true));

        await AppSnapshots.OpenPackageAsync(admin, Url, Body);

        app.SnapshotState.Broken.Should().BeTrue("ExecuteUpdate 不經 SaveChanges，也要被偵測成寫入");
        using var check = app.Services.CreateScope();
        check.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppUser>().AsNoTracking()
            .Single(u => u.UserId == "sales01").MustChangePassword.Should().BeTrue("開啟前的修改不能被快照覆蓋");
    }

    [Fact]
    public async Task WriteRequestBeforeOpen_FallsBackToRealOpen()
    {
        await WarmAsync();
        using var app = new TestApp();
        var admin = app.AsUser();
        (await admin.PostAsJsonAsync($"{ApiTestKit.Base}/apps/packages/crm/preview", Body)).Dispose();

        await AppSnapshots.OpenPackageAsync(admin, Url, Body);

        app.SnapshotState.Broken.Should().BeTrue("非 GET 請求一律當寫入");
    }

    [Fact]
    public async Task ClientNoLongerPlainAdmin_IsOpenedForRealAndRejected()
    {
        await WarmAsync();
        using var app = new TestApp();
        var client = app.AsUser();
        client.DefaultRequestHeaders.Remove("X-User");
        client.DefaultRequestHeaders.Add("X-User", "sales01");

        var open = () => AppSnapshots.OpenPackageAsync(client, Url, Body);

        await open.Should().ThrowAsync<Exception>("非 admin 真的經 HTTP 開會被拒，快照不能替它成功");
        app.SnapshotState.Broken.Should().BeTrue();
    }

    [Fact]
    public async Task ClientWithLocaleHeader_IsOpenedForReal()
    {
        await WarmAsync();
        using var app = new TestApp();
        var client = app.AsUser();
        client.DefaultRequestHeaders.Add("X-Locale", "en-US");

        var res = await AppSnapshots.OpenPackageAsync(client, Url, Body);

        res.GetProperty("key").GetString().Should().Be("crm");
        app.SnapshotState.Broken.Should().BeTrue("有語系標頭的 client 不走快照（建立群組與訊息的語系跟請求）");
    }

    [Fact]
    public async Task ForeignWriteDuringBuild_DoesNotPublishTheSnapshot()
    {
        var key = "guard-foreign-" + Guid.NewGuid().ToString("N");
        using var first = new TestApp();
        var result = await AppSnapshots.StepAsync(first.AsUser(), key, async _ =>
        {
            using var scope = first.Services.CreateScope();
            await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppUser>()
                .Where(u => u.UserId == "sales01").ExecuteUpdateAsync(s => s.SetProperty(u => u.MustChangePassword, true));
            return ["{\"n\":1}"];
        });

        result[0].GetProperty("n").GetInt32().Should().Be(1, "真開的結果照常回傳");
        first.SnapshotState.Broken.Should().BeTrue();
        await NextHostMustRunRealAsync(key);
    }

    [Fact]
    public async Task CaptureFailure_KeepsTheRealResult_AndDoesNotPublish()
    {
        var key = "guard-capture-" + Guid.NewGuid().ToString("N");
        AppSnapshots.BeforeCaptureForTests.Value = () => throw new InvalidOperationException("模擬擷取失敗");
        try
        {
            using var first = new TestApp();
            var result = await AppSnapshots.StepAsync(first.AsUser(), key, _ => Task.FromResult(new[] { "{\"n\":2}" }));

            result[0].GetProperty("n").GetInt32().Should().Be(2, "擷取失敗不能讓已成功的真開變成失敗");
            first.SnapshotState.Broken.Should().BeTrue();
        }
        finally { AppSnapshots.BeforeCaptureForTests.Value = null; }
        await NextHostMustRunRealAsync(key);
    }

    [Fact]
    public async Task ForgedOpenTagHeader_IsStillCountedAsForeignWrite()
    {
        await WarmAsync();
        using var app = new TestApp();
        var admin = app.AsUser();
        using var forger = app.CreateClient();
        forger.DefaultRequestHeaders.Add("X-User", "admin");
        forger.DefaultRequestHeaders.Add(TestApp.OpenTagHeader, "1");
        (await forger.PostAsJsonAsync($"{ApiTestKit.Base}/apps/packages/crm/preview", Body)).Dispose();

        await AppSnapshots.OpenPackageAsync(admin, Url, Body);

        app.SnapshotState.Broken.Should().BeTrue("自己帶任意開啟標頭值的寫入請求不是快照的開啟動作，仍算外部寫入");
    }

    [Fact]
    public async Task NestedStepOnTheSameHost_DoesNotDeadlock()
    {
        using var app = new TestApp();
        var admin = app.AsUser();
        var outer = "guard-outer-" + Guid.NewGuid().ToString("N");
        var inner = "guard-inner-" + Guid.NewGuid().ToString("N");

        var run = AppSnapshots.StepAsync(admin, outer, async _ =>
        {
            var nested = await AppSnapshots.StepAsync(admin, inner, _ => Task.FromResult(new[] { "{\"n\":2}" }));
            return [$"{{\"n\":{nested[0].GetProperty("n").GetInt32() - 1}}}"];
        });
        var result = await run.WaitAsync(TimeSpan.FromSeconds(60));

        result[0].GetProperty("n").GetInt32().Should().Be(1);
        app.SnapshotState.Broken.Should().BeTrue("巢狀呼叫直接真開並讓主機脫離快照");
    }

    // ---- #603：固定時鐘的主機、rig 的開啟前置寫入、會計 rig ----

    private static readonly DateTime Instant = new(2026, 12, 16, 10, 0, 0);

    /// <summary>用一個新主機跑一步假的開啟動作，回傳它是不是真的跑了 <c>real</c>（false＝用了快照）。</summary>
    private static async Task<bool> RanRealAsync(string key, DateTime? fixedAt)
    {
        using var app = new TestApp();
        app.Clock.Fixed = fixedAt;
        var ran = false;
        await AppSnapshots.StepAsync(app.AsUser(), key, _ => { ran = true; return Task.FromResult(new[] { "{}" }); });
        return ran;
    }

    [Fact]
    public async Task T603_1_FixedClockHost_ReusesTheSnapshotOfTheSameInstantOnly()
    {
        var key = "guard-clock-" + Guid.NewGuid().ToString("N");

        (await RanRealAsync(key, Instant)).Should().BeTrue("第一個固定在這個時間的主機真的開");
        (await RanRealAsync(key, Instant)).Should().BeFalse("同一個固定時間直接用快照");
        (await RanRealAsync(key, Instant.AddDays(1))).Should().BeTrue("固定時間不同，開啟寫進去的日期可能不同，不能共用");
        (await RanRealAsync(key, null)).Should().BeTrue("真實時間的主機也不能拿固定時間的快照");
    }

    [Fact]
    public async Task T603_1_HostStartedUnderAnotherClock_DoesNotShareTheSnapshot()
    {
        var key = "guard-startclock-" + Guid.NewGuid().ToString("N");
        (await RanRealAsync(key, Instant)).Should().BeTrue();

        using var app = new TestApp();
        var admin = app.AsUser();          // 以真實時間啟動，啟動種子的內容屬於真實時間
        app.Clock.Fixed = Instant;
        var ran = false;
        await AppSnapshots.StepAsync(admin, key, _ => { ran = true; return Task.FromResult(new[] { "{}" }); });

        ran.Should().BeTrue("啟動時的時鐘不同，不能換成另一種起點的資料庫");
    }

    [Fact]
    public async Task T603_2_HostsRestoredFromOneSnapshot_DoNotSeeEachOthersWrites()
    {
        static async Task<TestApp> OpenedAsync()
        {
            var app = new TestApp();
            app.Clock.Fixed = Instant;
            await AppSnapshots.OpenPackageAsync(app.AsUser(), Url, Body);
            app.SnapshotState.Broken.Should().BeFalse("固定時鐘的預設主機走快照路徑");
            return app;
        }
        static List<string> Names(TestApp app)
        {
            using var scope = app.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppUser>().AsNoTracking()
                .Where(u => u.MustChangePassword).Select(u => u.UserId).ToList();
        }

        using var first = await OpenedAsync();
        using var second = await OpenedAsync();
        using (var scope = second.Services.CreateScope())
            await scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<AppUser>()
                .Where(u => u.UserId == "sales01").ExecuteUpdateAsync(s => s.SetProperty(u => u.MustChangePassword, true));
        using var third = await OpenedAsync();

        Names(second).Should().Equal("sales01");
        Names(first).Should().BeEmpty("別的主機的寫入不能出現在這裡");
        Names(third).Should().BeEmpty("之後還原的主機拿到的是乾淨的快照");
    }

    [Fact]
    public async Task T603_3_SalesRig_SecondHostRestoresTheSnapshot_WithTheSalesDepartment()
    {
        static (string? Manager, List<string> Members) Department(TestApp app)
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var dept = db.Set<Department>().AsNoTracking().Single(d => d.Code == "sales");
            return (dept.ManagerUserId, db.Set<UserDepartment>().AsNoTracking().Where(m => m.DepartmentId == dept.Id)
                .Select(m => m.UserId).OrderBy(x => x).ToList());
        }

        using var first = new TestApp();
        await new SalesRig(first).OpenAsync("crm");
        using var second = new TestApp();
        var rig = new SalesRig(second);
        await rig.OpenAsync("crm");

        first.SnapshotState.Broken.Should().BeFalse("開啟前建業務部是開啟步驟的一部分，不算外部寫入");
        second.SnapshotState.Restores.Should().Be(1, "第二個主機直接用快照");
        Department(second).Should().BeEquivalentTo(("manager01", new List<string> { "sales01", "sales02", "sales03" }));
        (await rig.Admin.GetAsync($"{SalesRig.Apps}/crm")).IsSuccessStatusCode.Should().BeTrue();
    }

    [Fact]
    public void T603_3_OwnWrite_OutsideASnapshotStep_StillCountsAsForeign()
    {
        using var app = new TestApp();
        _ = app.AsUser();
        var before = app.ForeignWriteMark;

        AppSnapshots.OwnWrite(app, () => SalesRig.EnsureSalesDepartment(app));

        app.ForeignWriteMark.Should().BeGreaterThan(before, "快照步驟以外不能藏寫入，否則之後的還原會蓋掉它");
    }

    [Fact]
    public async Task T603_4_AccountingRig_SecondHostRestoresTheSnapshot_WithMembersAssigned()
    {
        static async Task<List<string>> ClerksAsync(HttpClient admin)
        {
            var groups = await ApiTestKit.JsonOf(await admin.GetAsync($"{ApiTestKit.Base}/admin/groups"));
            var id = groups.EnumerateArray().Single(g => g.GetProperty("nameI18n").GetProperty("zh-TW").GetString() == "會計人員").GetProperty("id").GetInt64();
            using var scope = TestApp.OwnerOf(admin)!.Services.CreateScope();
            return scope.ServiceProvider.GetRequiredService<DynamicDbContext>().Set<UserGroupMapping>().AsNoTracking()
                .Where(x => x.GroupId == id).Select(x => x.UserId).ToList();
        }

        using var first = new TestApp();
        first.Clock.Fixed = Instant;
        var opened = await AccountingRig.OpenAsync(first.AsUser());
        using var second = new TestApp();
        second.Clock.Fixed = Instant;
        var restored = await AccountingRig.OpenAsync(second.AsUser());

        second.SnapshotState.Restores.Should().Be(1, "第二個主機直接用快照");
        restored.Key("sinv").Should().Be(opened.Key("sinv"));
        (await restored.F("sinv")).Should().BeEquivalentTo(await opened.F("sinv"));
        (await ClerksAsync(restored.Admin)).Should().Equal(AccountingRig.Clerk);
    }

    private static async Task NextHostMustRunRealAsync(string key)
    {
        using var second = new TestApp();
        var ran = false;
        await AppSnapshots.StepAsync(second.AsUser(), key, _ => { ran = true; return Task.FromResult(new[] { "{}" }); });
        ran.Should().BeTrue("沒發布的快照不能被別的主機用");
    }

    [Theory]
    [InlineData("SELECT 1", false)]
    [InlineData("  select * from x", false)]
    [InlineData("-- c\nSELECT 1", false)]
    [InlineData("/* c */ PRAGMA foreign_keys=ON", false)]
    [InlineData("BEGIN", false)]
    [InlineData("INSERT INTO x VALUES (1)", true)]
    [InlineData("UPDATE x SET a=1", true)]
    [InlineData("DELETE FROM x", true)]
    [InlineData("WITH t AS (SELECT 1) DELETE FROM x", true)]
    [InlineData("SELECTED", true)]
    [InlineData("SELECT 1; UPDATE x SET a=1", true)]
    [InlineData("SELECT 1; SELECT 2", true)]
    [InlineData("SELECT 1;", false)]
    [InlineData("EXPLAIN ANALYZE UPDATE x SET a=1", true)]
    [InlineData("EXPLAIN SELECT 1", true)]
    [InlineData("WITH x AS (UPDATE y SET a=1 RETURNING *) SELECT * FROM x", true)]
    [InlineData("SELECT \"UpdatedAt\", updated_at FROM x", false)]
    [InlineData("SELECT * FROM x WHERE note = 'please update me'", true)]
    [InlineData("SELECT replace(a, 'b', 'c') FROM x", true)]
    [InlineData("", true)]
    public void WriteCommandClassifier_TreatsAnythingUnsureAsWrite(string text, bool write) =>
        TestApp.IsWriteCommand(text).Should().Be(write);
}
