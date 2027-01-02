using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Entities.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>事件結果（連動記錄清單）的查詢次數不隨筆數增加，沖銷照舊分得出來（#639）。</summary>
[Trait("Category", "Postgres")]
public sealed class RecordEffectsQueryTests(ITestOutputHelper output)
{
    [Fact]
    public async Task Effects_QueryCount_DoesNotGrowWithItems_639()
    {
        var reads = new SqlReads();
        using var app = new TestApp();
        app.Interceptors.Add(reads);
        var admin = app.AsUser();
        var key = await CreateModule(admin);
        var title = await TitleKey(admin, key);
        await Activate(admin, key);
        var ids = new List<long>();
        for (var i = 0; i < 12; i++)
        {
            var res = await admin.PostAsJsonAsync($"{Base}/modules/{key}/records", new { values = new Dictionary<string, object> { [title] = $"單{i}" } });
            res.StatusCode.Should().Be(HttpStatusCode.Created, await res.Content.ReadAsStringAsync());
            ids.Add((await JsonOf(res)).GetProperty("id").GetInt64());
        }

        // 事實直接放進資料庫：來源 0 有 2 筆、來源 1 有 8 筆，各有一半是沖銷
        void Facts(long source, IReadOnlyList<long> targets)
        {
            using var scope = app.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DynamicDbContext>();
            for (var i = 0; i < targets.Count; i++)
            {
                db.Set<EventFact>().Add(new EventFact
                {
                    EventKey = "ev", EffectCode = $"e{i}", SourceRecordId = source, ItemKey = targets[i], TargetRecordId = targets[i],
                    OperationId = "op", CreatedTime = new DateTime(2027, 1, 1, 0, 0, i)
                });
                if (i % 2 == 1) db.Set<LedgerReversal>().Add(new LedgerReversal { OriginalRecordId = source * 1000 + i, ReversalRecordId = targets[i], CreatedTime = new DateTime(2027, 1, 1) });
            }
            db.SaveChanges();
        }
        Facts(ids[0], ids[2..4]);
        Facts(ids[1], ids[4..12]);

        async Task<(int Count, List<string> Kinds)> EffectsAsync(long id)
        {
            reads.Sql.Clear();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            var res = await admin.GetAsync($"{Base}/records/{id}/effects");
            watch.Stop();
            var count = reads.Sql.Count;
            res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());
            output.WriteLine($"{id}: {count} 個查詢，{watch.ElapsedMilliseconds} ms\n{reads.Summary()}");
            var items = (await JsonOf(res)).GetProperty("items").EnumerateArray().ToList();
            return (count, items.Select(x => $"{x.GetProperty("targetRecordId").GetInt64()}:{x.GetProperty("kind").GetString()}").ToList());
        }

        var (small, smallKinds) = await EffectsAsync(ids[0]);
        var (large, largeKinds) = await EffectsAsync(ids[1]);

        small.Should().BeGreaterThan(0, "量不到查詢時，前後相等沒有意義");
        large.Should().Be(small, "查詢次數和事實筆數無關");
        smallKinds.Should().Equal($"{ids[2]}:create", $"{ids[3]}:reverse");
        largeKinds.Should().Equal(ids.Skip(4).Select((id, i) => $"{id}:{(i % 2 == 1 ? "reverse" : "create")}"));
    }
}
