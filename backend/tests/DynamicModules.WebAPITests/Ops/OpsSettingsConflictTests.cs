using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Dynamic.OpsService.Health;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Ops.AlertKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>告警通道與健康檢查設定兩人同時編輯（#625，規則同寄信設定 #601）：後存的收到 409 stale，先存的內容不被蓋掉。</summary>
[Trait("Category", "Postgres")]
public sealed class OpsSettingsConflictTests(Xunit.Abstractions.ITestOutputHelper output)
{
    private const string Disk = HealthCheckCatalog.StorageDiskFree;

    /// <summary>兩種設定套同一張情境表：存第 n 種值、讀回存著的是第幾種、目前版本。</summary>
    private sealed record Target(
        Func<TestApp, int, string?, bool, Task<HttpResponseMessage>> Put, Func<TestApp, Task<int?>> Stored, Func<TestApp, Task<string>> Version);

    private static Target Of(string name) => name == "channel"
        ? new((app, n, version, invalid) => PutChannel(app, b =>
            {
                b["toAddresses"] = new[] { invalid ? "bad" : $"u{n}@test.invalid" };
                b["version"] = version;
            }),
            async app => (await ChannelRow(app))?.ToAddresses is { } to ? int.Parse(to[1..to.IndexOf('@')]) : null, ChannelVersion)
        : new((app, n, version, invalid) => PutHealth(app, Disk, new() { ["intervalMinutes"] = invalid ? 0 : n, ["version"] = version }),
            async app => (await HealthRow(app, Disk))?.IntervalMinutes, app => HealthVersion(app, Disk));

    private static async Task StaleAsync(HttpResponseMessage res)
    {
        var text = await res.Content.ReadAsStringAsync();
        res.StatusCode.Should().Be(HttpStatusCode.Conflict, text);
        JsonSerializer.Deserialize<JsonElement>(text).GetProperty("code").GetString().Should().Be("stale");
    }

    /// <summary>只有 DatabaseBusyExceptionHandler 的回應才重送；別種 503（唯讀、受限模式、代理）重送只會把真正的失敗藏起來。</summary>
    [Theory]
    [InlineData(503, "2", "{\"traceId\":\"t\",\"message\":\"m\"}", true)]
    [InlineData(503, null, "{\"traceId\":\"t\",\"message\":\"m\"}", false)]
    [InlineData(503, "2", "{\"traceId\":\"t\",\"message\":\"m\",\"code\":\"databaseReadOnly\"}", false)]
    [InlineData(503, "2", "{\"status\":\"starting\"}", false)]
    [InlineData(503, "2", "{\"message\":\"m\"}", false)]
    [InlineData(503, "2", "<html>Bad gateway</html>", false)]
    [InlineData(500, "2", "{\"traceId\":\"t\",\"message\":\"m\"}", false)]
    public async Task 重送只認資料庫忙碌的回應(int status, string? retryAfter, string body, bool busy)
    {
        using var res = new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) };
        if (retryAfter is not null) res.Headers.Add("Retry-After", retryAfter);

        (await IsBusy(res)).Should().Be(busy);
    }

    public static TheoryData<string, bool> Cases => new() { { "channel", true }, { "channel", false }, { "health", true }, { "health", false } };

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task 兩人讀到同一版_先後儲存_後存的409且不蓋掉(string name, bool configured)
    {
        using var app = App(new FakeMailSender());
        var t = Of(name);
        if (configured) (await t.Put(app, 1, await t.Version(app), false)).EnsureSuccessStatusCode();
        var version = await t.Version(app);

        (await t.Put(app, 2, version, false)).EnsureSuccessStatusCode();
        await StaleAsync(await t.Put(app, 3, version, false));

        (await t.Stored(app)).Should().Be(2);
        // 重新讀到最新版本後就存得進去
        (await t.Put(app, 3, await t.Version(app), false)).EnsureSuccessStatusCode();
        (await t.Stored(app)).Should().Be(3);
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task 同時送出_只有一個成功_留下的是成功那份(string name, bool configured)
    {
        using var app = AtOnceApp(new FakeMailSender());
        var t = Of(name);
        if (configured) (await t.Put(app, 1, await t.Version(app), false)).EnsureSuccessStatusCode();
        var version = await t.Version(app);
        (await RowCount(app, name)).Should().Be(configured ? 1 : 0, "第一次儲存要測的是真的還沒有列");
        if (!configured) version.Should().Be("0");

        var values = Enumerable.Range(2, 6).ToList();
        var results = await AtOnce(values, n => t.Put(app, n, version, false), output.WriteLine);

        var won = results.Select((r, i) => (r, i)).Where(x => x.r.IsSuccessStatusCode).ToList();
        won.Should().ContainSingle();
        foreach (var lost in results.Where(r => !r.IsSuccessStatusCode)) await StaleAsync(lost);
        (await t.Stored(app)).Should().Be(values[won[0].i]);
        (await RowCount(app, name)).Should().Be(1);
    }

    private static async Task<int> RowCount(TestApp app, string name)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
        return name == "channel" ? await db.Set<AlertChannel>().CountAsync() : await db.Set<HealthCheck>().CountAsync(c => c.Code == Disk);
    }

    /// <summary>JSON 裡完全沒有 version 這個鍵（上線前的用戶端），和送 null 一樣 400。</summary>
    [Theory]
    [InlineData("channel", "{\"enabled\":false,\"toAddresses\":[]}")]
    [InlineData("health", "{\"intervalMinutes\":7}")]
    public async Task 省略version_400_不寫入(string name, string json)
    {
        using var app = App(new FakeMailSender());
        var url = name == "channel" ? Channel : $"{OpsIncidentKit.Base}/health-checks/{Disk}";

        var res = await app.AsUser().PutAsync(url, new StringContent(json, System.Text.Encoding.UTF8, "application/json"));

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty("version", out _).Should().BeTrue();
        (await RowCount(app, name)).Should().Be(0);
    }

    /// <summary>並行測試只重送資料庫忙碌；唯讀、連不上的 503 帶 code，要留在結果裡讓測試失敗。</summary>
    [Theory]
    [InlineData("{\"traceId\":\"t\",\"message\":\"m\"}", 3)]
    [InlineData("{\"traceId\":\"t\",\"message\":\"m\",\"code\":\"databaseUnavailable\"}", 1)]
    public async Task AtOnce_只重送資料庫忙碌的503_並留下紀錄(string body, int sends)
    {
        var count = 0;
        List<string> log = [];
        var results = await AtOnce([0], _ =>
        {
            if (++count >= 3) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            var busy = new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(body) };
            busy.Headers.Add("Retry-After", "2");
            return Task.FromResult(busy);
        }, log.Add);

        count.Should().Be(sends);
        log.Should().HaveCount(sends - 1);
        results[0].StatusCode.Should().Be(sends == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK);
    }

    [Theory]
    [InlineData("channel", null)]
    [InlineData("channel", "")]
    [InlineData("channel", "abc")]
    [InlineData("health", null)]
    [InlineData("health", "")]
    [InlineData("health", "abc")]
    public async Task 沒帶版本400_帶錯409_都不寫入(string name, string? version)
    {
        using var app = App(new FakeMailSender());
        var t = Of(name);
        (await t.Put(app, 1, await t.Version(app), false)).EnsureSuccessStatusCode();

        var res = await t.Put(app, 2, version, false);

        if (version is null)
        {
            res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
            (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty("version", out _).Should().BeTrue();
        }
        else await StaleAsync(res);
        (await t.Stored(app)).Should().Be(1);
    }

    /// <summary>版本過期、欄位也填錯：先說內容已被別人改過（409）；版本是最新的就照常回欄位錯誤。</summary>
    [Theory]
    [InlineData("channel", "toAddresses")]
    [InlineData("health", "intervalMinutes")]
    public async Task 版本過期又有欄位錯誤_先回409(string name, string field)
    {
        using var app = App(new FakeMailSender());
        var t = Of(name);
        var old = await t.Version(app);
        (await t.Put(app, 1, old, false)).EnsureSuccessStatusCode();

        await StaleAsync(await t.Put(app, 2, old, true));
        var res = await t.Put(app, 2, await t.Version(app), true);

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("errors").TryGetProperty(field, out _).Should().BeTrue();
        (await t.Stored(app)).Should().Be(1);
    }

    /// <summary>版本只看設定有沒有被存過：寄信結果、檢查結果、補列這些背景寫入同一列，不能讓正在編輯的人存不了。</summary>
    [Fact]
    public async Task 背景寫入同一列_版本不變()
    {
        using var app = App(new FakeMailSender());
        await Configure(app);
        (await PutHealth(app, Disk, new() { ["intervalMinutes"] = 7 })).EnsureSuccessStatusCode();
        var (channel, health) = (await ChannelVersion(app), await HealthVersion(app, Disk));

        app.Time.Advance(TimeSpan.FromMinutes(10));
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            var now = app.Time.GetUtcNow().UtcDateTime;
            var channels = scope.ServiceProvider.GetRequiredService<Domain.Repositories.Dynamic.IAlertChannelRepository>();
            var checks = scope.ServiceProvider.GetRequiredService<Domain.Repositories.Dynamic.IHealthCheckRepository>();
            await channels.LockAsync(AlertChannel.Smtp, now, default);
            await channels.RecordFailureAsync(AlertChannel.Smtp, now, "connect", default);
            await channels.RecordSuccessAsync(AlertChannel.Smtp, now, default);
            await checks.LockAsync(Disk, now, default);
            await checks.UpdateProjectionAsync(Disk, now, HealthStatus.Ok, 1, null, default);
            await checks.AdvanceNextDueAsync(Disk, now.AddHours(1), default);
            (await db.Set<HealthCheck>().AsNoTracking().SingleAsync(c => c.Code == Disk)).LastStatus.Should().Be(HealthStatus.Ok, "背景寫入真的有寫進這一列");
        }

        (await ChannelVersion(app)).Should().Be(channel);
        (await HealthVersion(app, Disk)).Should().Be(health);
    }

    /// <summary>每個檢查各有自己的版本：別人改了另一個檢查，手上這張卡照樣存得進去。</summary>
    [Fact]
    public async Task 健康檢查的版本各自獨立()
    {
        using var app = App(new FakeMailSender());
        var disk = await HealthVersion(app, Disk);
        (await PutHealth(app, HealthCheckCatalog.SchedulerJobs, new() { ["enabled"] = null })).EnsureSuccessStatusCode();

        (await PutHealth(app, Disk, new() { ["intervalMinutes"] = 9, ["version"] = disk })).EnsureSuccessStatusCode();
    }

    [Theory]
    [InlineData("channel")]
    [InlineData("health")]
    public async Task 版本型別不對_400(string name)
    {
        using var app = App(new FakeMailSender());
        var res = name == "channel"
            ? await PutChannel(app, b => b["version"] = 5)
            : await PutHealth(app, Disk, new() { ["intervalMinutes"] = 9, ["version"] = 5 });

        res.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    /// <summary>時鐘沒走或倒退時，下一次的版本仍然不同；沒存過是 "0"。</summary>
    [Fact]
    public void 同一刻連存兩次_版本仍不同()
    {
        var now = new DateTime(2026, 12, 30, 1, 2, 3, DateTimeKind.Utc);
        var first = SettingsVersion.Next(null, now);
        SettingsVersion.Next(first, now).Should().BeAfter(first);
        SettingsVersion.Next(first, now.AddMinutes(-5)).Should().BeAfter(first);
        SettingsVersion.Of(null).Should().Be("0");
    }
}
