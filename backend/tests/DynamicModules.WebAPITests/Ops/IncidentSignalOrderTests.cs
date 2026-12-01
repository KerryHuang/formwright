using System.Net.Http.Json;
using DynamicModules.Application.Dynamic.MailService;
using DynamicModules.Application.Dynamic.OpsService.Alerts;
using DynamicModules.Application.Dynamic.OpsService.Health;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Application.Dynamic.OpsService.Scheduling;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static DynamicModules.WebAPITests.Ops.AlertKit;
using static DynamicModules.WebAPITests.Ops.OpsIncidentKit;
using static DynamicModules.WebAPITests.Ops.SchedulerTestKit;

namespace DynamicModules.WebAPITests.Ops;

/// <summary>#197：各實例的收件匣寫入順序和結果發生順序不同時，事件停在最新結果的狀態（維運設計 §17.2.12）。</summary>
[Trait("Category", "Postgres")]
public class IncidentSignalOrderTests
{
    public static TheoryData<string> Channels => new() { CompleteMailHandler.ChannelCode, CompleteAlertHandler.ChannelCode };

    private static IncidentSignal Channel(string code, DateTime at, bool recovered = false) => new()
    {
        Fingerprint = ErrorFingerprint.ForInfra("infra", code), Source = IncidentSource.Channel, Category = IncidentCategory.Infra,
        Severity = IncidentSeverity.Warning, Code = code, TitleKey = IncidentTitles.ChannelFailed,
        TitleParams = IncidentTitles.Channel(MailSendResult.Auth, 535), OccurredUtc = at, Version = "test", Recovered = recovered,
    };

    /// <summary>寄送結果交易寫下的成功時間：帳號信看佇列的寄出時間，告警信看通道列的最後成功時間。</summary>
    private static Task Succeeded(TestApp app, string code, DateTime at) => Account.AccountMailKit.Db(app, async db =>
    {
        if (code == CompleteMailHandler.ChannelCode)
        {
            db.Set<MailOutbox>().Add(new MailOutbox
            {
                Kind = MailKinds.EmailChanged, UserId = "sales01", ToAddress = "a@test.invalid", Locale = "zh-TW",
                CreatedUtc = at, NextAttemptUtc = at, SentUtc = at, Status = MailOutboxStatus.Sent,
            });
        }
        else if (!await db.Set<AlertChannel>().AnyAsync()) db.Set<AlertChannel>().Add(new AlertChannel { Kind = AlertChannel.Smtp });
        await db.SaveChangesAsync();
        if (code == CompleteAlertHandler.ChannelCode) await new AlertChannelRepository(db).RecordSuccessAsync(AlertChannel.Smtp, at, CancellationToken.None);
    });

    private static DateTime At(TestApp app, int minutes) => app.Time.GetUtcNow().UtcDateTime.AddMinutes(minutes - 60);

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task OlderFailureAfterLaterRecovery_StaysResolved_NoNotification(string code)
    {
        using var app = new TestApp();
        var (a, drainA) = Inbox(app);
        var (b, drainB) = Inbox(app);
        await Record(app, Channel(code, At(app, 0)));
        var notified = (await Notifications(app)).Count;
        a.Post(Channel(code, At(app, 1)));
        await Succeeded(app, code, At(app, 2));
        b.Post(Channel(code, At(app, 2), recovered: true));

        await drainB.FlushAsync(CancellationToken.None);
        await drainA.FlushAsync(CancellationToken.None);

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Resolved);
        incident.ResolvedUtc.Should().BeCloseTo(At(app, 2), TimeSpan.FromMilliseconds(1));
        incident.ReopenCount.Should().Be(0);
        (await Notifications(app)).Should().HaveCount(notified);
    }

    /// <summary>恢復先寫進來時還沒有事件列：晚到的舊失敗照常開事件、通知（和照順序寫一樣），同一交易結案。</summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task RecoveryBeforeAnyIncident_OlderFailureRecordedAsResolved(string code)
    {
        using var app = new TestApp();
        var (a, drainA) = Inbox(app);
        var (b, drainB) = Inbox(app);
        a.Post(Channel(code, At(app, 1)));
        await Succeeded(app, code, At(app, 2));
        b.Post(Channel(code, At(app, 2), recovered: true));

        await drainB.FlushAsync(CancellationToken.None);
        (await Incidents(app)).Should().BeEmpty();
        await drainA.FlushAsync(CancellationToken.None);

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Resolved);
        incident.ResolvedReason.Should().Be(IncidentResolvedReason.Recovered);
        incident.ResolvedUtc.Should().BeCloseTo(At(app, 2), TimeSpan.FromMilliseconds(1));
        (await Notifications(app)).Should().NotBeEmpty();
    }

    /// <summary>上一次中斷已結案，新的失敗在較晚的成功之後才寫進來：算一次回歸，停在已結案。</summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task ShortOutageAfterResolved_RecordedAsRegressionAndResolved(string code)
    {
        using var app = new TestApp();
        await Record(app, Channel(code, At(app, 0)));
        await Record(app, Channel(code, At(app, 1), recovered: true));
        await Succeeded(app, code, At(app, 5));

        await Record(app, Channel(code, At(app, 4)));

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Resolved);
        incident.ReopenCount.Should().Be(1);
        incident.OccurrenceCount.Should().Be(2);
    }

    /// <summary>事件未結（已確認）時晚到的舊失敗：次數照加；恢復訊號遺失了也依恢復水位結案。</summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task OlderFailureOnUnresolved_RecoveryRecorded_CountedAndResolved(string code)
    {
        using var app = new TestApp();
        var id = (await Record(app, Channel(code, At(app, 0)))).IncidentId!.Value;
        (await app.AsUser().PostAsJsonAsync($"{Base}/incidents/{id}/acknowledge", new { expectedStatus = "open" })).EnsureSuccessStatusCode();
        await Succeeded(app, code, At(app, 2));

        await Record(app, Channel(code, At(app, 1)));

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Resolved);
        incident.OccurrenceCount.Should().Be(2);
        incident.ReopenCount.Should().Be(0);
    }

    [Theory]
    [MemberData(nameof(Channels))]
    public async Task OlderRecoveryAfterLaterFailure_StaysOpen(string code)
    {
        using var app = new TestApp();
        var (a, drainA) = Inbox(app);
        var (b, drainB) = Inbox(app);
        await Record(app, Channel(code, At(app, 0)));
        await Succeeded(app, code, At(app, 1));
        a.Post(Channel(code, At(app, 1), recovered: true));
        b.Post(Channel(code, At(app, 2)));

        await drainB.FlushAsync(CancellationToken.None);
        await drainA.FlushAsync(CancellationToken.None);

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Open);
        incident.OccurrenceCount.Should().Be(2);
    }

    /// <summary>清掉超過保留天數的寄送紀錄之後恢復水位還在，而且不倒退。</summary>
    [Fact]
    public async Task MailPurgedBetweenFlushes_RecoveryStillKnown_NeverMovesBack()
    {
        using var app = new TestApp();
        var clock = new ManualClock(Start);
        SetTime(app, Start);
        var now = Start.UtcDateTime;
        var runner = Runner(app, clock, app.Services.GetServices<IScheduledJob>().Where(j => j.Key == "ops.upkeep"));
        await runner.EnsureJobsAsync(CancellationToken.None);
        async Task SentLongAgoQueuedThenPurged(DateTime sentUtc)
        {
            // 建立很久、剛剛才寄成功的待寄信：保留天數看建立時間，下一輪就清掉
            await Account.AccountMailKit.Db(app, async db =>
            {
                db.Set<MailOutbox>().Add(new MailOutbox
                {
                    Kind = MailKinds.EmailChanged, UserId = "sales01", ToAddress = "a@test.invalid", Locale = "zh-TW",
                    CreatedUtc = now.AddDays(-40), NextAttemptUtc = now, SentUtc = sentUtc, Status = MailOutboxStatus.Sent,
                });
                await db.SaveChangesAsync();
            });
            clock.Advance(TimeSpan.FromMinutes(61));
            await runner.TickAsync(CancellationToken.None);
            await Account.AccountMailKit.Db(app, async db => (await db.Set<MailOutbox>().CountAsync()).Should().Be(0, "寄送紀錄已清掉"));
        }
        const string code = CompleteMailHandler.ChannelCode;
        var (a, drainA) = Inbox(app);
        var (b, drainB) = Inbox(app);
        a.Post(Channel(code, now.AddMinutes(-10)));
        b.Post(Channel(code, now.AddMinutes(-5), recovered: true));
        await drainB.FlushAsync(CancellationToken.None);

        await SentLongAgoQueuedThenPurged(now.AddMinutes(-5));
        await drainA.FlushAsync(CancellationToken.None);

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Resolved);

        // 再清掉一封寄出時間更早的：水位留在較晚的那次
        await SentLongAgoQueuedThenPurged(now.AddMinutes(-30));
        await Record(app, Channel(code, now.AddMinutes(-4)));
        (await Incidents(app)).Single().Status.Should().Be(IncidentStatus.Open, "比水位新的失敗照常開著");
        await Record(app, Channel(code, now.AddMinutes(-4), recovered: true));
        await Record(app, Channel(code, now.AddMinutes(-4.5)));
        (await Incidents(app)).Single().Status.Should().Be(IncidentStatus.Resolved);
        await using var scope = app.Services.CreateAsyncScope();
        (await scope.ServiceProvider.GetRequiredService<IMailOutboxRepository>().LastSentUtcAsync(CancellationToken.None))
            .Should().BeCloseTo(now.AddMinutes(-5), TimeSpan.FromMilliseconds(1));
    }

    [Fact]
    public async Task AlertChannelLastSuccess_OnlyMovesForward()
    {
        using var app = new TestApp();
        var t = app.Time.GetUtcNow().UtcDateTime;
        await Account.AccountMailKit.Db(app, async db =>
        {
            db.Set<AlertChannel>().Add(new AlertChannel { Kind = AlertChannel.Smtp });
            await db.SaveChangesAsync();
            var channels = new AlertChannelRepository(db);
            async Task<DateTime?> Succeed(DateTime at)
            {
                await channels.RecordSuccessAsync(AlertChannel.Smtp, at, CancellationToken.None);
                return (await channels.GetAsync(AlertChannel.Smtp, CancellationToken.None))!.LastSuccessUtc;
            }
            (await Succeed(t)).Should().BeCloseTo(t, TimeSpan.FromMilliseconds(1), "原本沒有值");
            (await Succeed(t.AddMinutes(2))).Should().BeCloseTo(t.AddMinutes(2), TimeSpan.FromMilliseconds(1));
            (await Succeed(t.AddMinutes(1))).Should().BeCloseTo(t.AddMinutes(2), TimeSpan.FromMilliseconds(1), "較舊的成功後寫不倒退");
        });
    }

    /// <summary>時間截到微秒後相同就算同時：照寫入順序處理（先失敗後恢復→已結案；恢復水位同時的失敗→開著）。</summary>
    [Theory]
    [MemberData(nameof(Channels))]
    public async Task SameMicrosecond_TreatedAsSimultaneous_WriteOrderWins(string code)
    {
        using var app = new TestApp();
        var at = At(app, 0);
        at = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));
        await Succeeded(app, code, at.AddTicks(7));

        await Record(app, Channel(code, at.AddTicks(3)));
        (await Incidents(app)).Single().Status.Should().Be(IncidentStatus.Open);
        await Record(app, Channel(code, at.AddTicks(1), recovered: true));
        (await Incidents(app)).Single().Status.Should().Be(IncidentStatus.Resolved);
    }

    /// <summary>
    /// 健康檢查：另一台較晚的正常先寫、這台較早的嚴重異常後寫。這台仍在線、沒有恢復結果，事件開著、告警信照寄
    /// （取最糟者，<c>HealthCheckTests.C10</c>）；它自己回到正常才結案。
    /// </summary>
    [Fact]
    public async Task Health_LaterOkWrittenFirst_EarlierCriticalStaysOpenUntilThatInstanceRecovers()
    {
        using var app = App(new FakeMailSender());
        await Configure(app);
        await EnsureChecks(app);
        const string code = HealthCheckCatalog.StorageDiskFree;
        Task Write(string instance, int minutes, HealthStatus status) =>
            Send(app, new RecordHealthResultRequest(Observation(code, At(app, minutes), status, status == HealthStatus.Ok ? 3000 : 100, instance), null));

        await Write("B", 2, HealthStatus.Ok);
        await Write("A", 1, HealthStatus.Critical);

        (await Incidents(app)).Should().ContainSingle().Which.Status.Should().Be(IncidentStatus.Open);
        (await Outbox(app)).Should().ContainSingle().Which.Status.Should().Be(AlertOutboxStatus.Pending);
        await Write("B", 3, HealthStatus.Ok);
        (await Incidents(app)).Single().Status.Should().Be(IncidentStatus.Open);
        await Write("A", 4, HealthStatus.Ok);
        (await Incidents(app)).Single().Status.Should().Be(IncidentStatus.Resolved);
    }
}
