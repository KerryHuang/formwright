using System.Net.Http.Json;
using DynamicModules.Application.Dynamic.MailService;
using DynamicModules.Application.Dynamic.OpsService.Alerts;
using DynamicModules.Application.Dynamic.OpsService.Health;
using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Ops;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static DynamicModules.WebAPITests.Ops.AlertKit;
using static DynamicModules.WebAPITests.Ops.OpsIncidentKit;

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
        else db.Set<AlertChannel>().Add(new AlertChannel { Kind = AlertChannel.Smtp, LastSuccessUtc = at });
        await db.SaveChangesAsync();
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

    /// <summary>健康檢查同一規則：另一台較晚的正常結果已寫入（當時沒有事件列），補寫的舊異常記成已結案、告警信略過。</summary>
    [Fact]
    public async Task Health_OlderFailureAfterLaterOk_RecordedAsResolved_MailSkipped()
    {
        using var app = App(new FakeMailSender());
        await Configure(app);
        await EnsureChecks(app);
        const string code = HealthCheckCatalog.StorageDiskFree;
        var older = At(app, 1);
        var newer = At(app, 2);
        await Send(app, new RecordHealthResultRequest(Observation(code, newer, HealthStatus.Ok, 50, "b"), null));

        await Send(app, new RecordHealthResultRequest(Observation(code, older, HealthStatus.Critical, 1, "a"), null));

        var incident = (await Incidents(app)).Should().ContainSingle().Subject;
        incident.Status.Should().Be(IncidentStatus.Resolved);
        incident.ResolvedReason.Should().Be(IncidentResolvedReason.Recovered);
        (await Outbox(app)).Should().ContainSingle().Which.Status.Should().Be(AlertOutboxStatus.Skipped);
    }
}
