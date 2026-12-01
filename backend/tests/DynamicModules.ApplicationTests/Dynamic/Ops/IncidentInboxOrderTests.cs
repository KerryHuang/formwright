using DynamicModules.Application.Dynamic.OpsService.Incidents;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace DynamicModules.ApplicationTests.Dynamic.Ops;

/// <summary>#164：寄送結果的「失敗」與「恢復」都走收件匣，同指紋合併不能蓋掉先後順序。</summary>
public class IncidentInboxOrderTests
{
    private static readonly DateTime At = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);

    private static IncidentSignal Signal(int second, bool recovered = false) => new()
    {
        Fingerprint = "f", Source = IncidentSource.Channel, Category = IncidentCategory.Infra, Severity = IncidentSeverity.Warning,
        Code = "c", TitleKey = "t", OccurredUtc = At.AddSeconds(second), Version = "1", Recovered = recovered,
    };

    [Fact]
    public void FailureAndRecovery_KeptInOrder_SameKindStillMerged()
    {
        var inbox = new IncidentInbox();
        foreach (var s in new[] { Signal(1), Signal(2), Signal(3, recovered: true), Signal(4, recovered: true), Signal(5) }) inbox.Post(s);

        inbox.Count.Should().Be(3);
        inbox.Drain().Select(s => (s.Recovered, s.Count)).Should().Equal((false, 2L), (true, 2L), (false, 1L));
        inbox.Count.Should().Be(0);
    }

    /// <summary>#197：寫不進去的批次放回時是原子的，flush 期間別的執行緒一直 Post，順序仍是先進先寫、一筆不少。</summary>
    [Fact]
    public async Task FailedBatch_PutBackAheadOfConcurrentPosts()
    {
        const int before = 500, during = 400;
        for (var round = 0; round < 20; round++)
        {
            var inbox = new IncidentInbox();
            var drain = new IncidentInboxDrain(inbox, new Unavailable(), NullLogger<IncidentInboxDrain>.Instance);
            IncidentSignal Numbered(int i) => Signal(i) with { Fingerprint = $"f{i}" };
            for (var i = 0; i < before; i++) inbox.Post(Numbered(i));

            var poster = Task.Run(() =>
            {
                for (var i = before; i < before + during; i++)
                {
                    inbox.Post(Numbered(i));
                    Thread.SpinWait(200);
                }
            });
            while (!poster.IsCompleted) await drain.FlushAsync(CancellationToken.None);
            await poster;

            inbox.Drain().Select(s => s.Fingerprint).Should().Equal(Enumerable.Range(0, before + during).Select(i => $"f{i}"), $"第 {round} 輪");
        }
    }

    /// <summary>資料庫連不上：每一筆寫入都失敗。</summary>
    private sealed class Unavailable : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => throw new InvalidOperationException("db down");
    }
}
