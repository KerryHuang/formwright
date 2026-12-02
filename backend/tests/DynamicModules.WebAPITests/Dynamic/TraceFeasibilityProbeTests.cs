using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Dynamic.RecordService;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using static DynamicModules.WebAPITests.Dynamic.ApiTestKit;

namespace DynamicModules.WebAPITests.Dynamic;

/// <summary>測試主機多掛兩個只記錄日誌的寫入階段：Order 7（追溯守衛的位置）與 Order 9（履約重算的位置）。</summary>
public sealed class TraceProbeApp : TestApp
{
    /// <summary>每次寫入請求跑到該階段時，日誌的快照（Order → 合併後的項目、輸入界線）。</summary>
    public ConcurrentQueue<(int Order, IReadOnlyList<JournalEntry> Merged, IReadOnlyList<JournalEntry> Input)> Seen { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureServices(s =>
        {
            s.AddScoped<IWriteStage>(sp => new Probe(7, sp.GetRequiredService<IWriteJournal>(), Seen));
            s.AddScoped<IWriteStage>(sp => new Probe(9, sp.GetRequiredService<IWriteJournal>(), Seen));
        });
    }

    private sealed class Probe(int order, IWriteJournal journal,
        ConcurrentQueue<(int, IReadOnlyList<JournalEntry>, IReadOnlyList<JournalEntry>)> seen) : IWriteStage
    {
        public int Order => order;

        public Task<ServiceResult?> RunAsync(CancellationToken ct)
        {
            seen.Enqueue((order, JournalView.Merge(journal.Entries),
                JournalView.Merge(journal.Entries.Where(e => e.Seq <= journal.InputSeqEnd))));
            return Task.FromResult<ServiceResult?>(null);
        }
    }
}

/// <summary>
/// s2e-a 可行性門檻（s2e 設計 §9.2 V1、V4）：
/// V1：Order 9 的階段在日誌裡看得到彙總的靜默寫入，寫入前值是第一次寫入前、寫入後值是彙總終值。
/// V4：Order 7 的階段只看輸入界線內的項目，就分得出使用者這次的刪列（DetailWriter 軟刪）、取消（狀態轉到取消類）與改掛（追溯欄位改值）。
/// </summary>
[Trait("Category", "Postgres")]
public class TraceFeasibilityProbeTests : IClassFixture<TraceProbeApp>
{
    private readonly TraceProbeApp _app;
    private readonly ConversionQuantityRig _rig;

    public TraceFeasibilityProbeTests(TraceProbeApp app)
    {
        _app = app;
        _rig = new ConversionQuantityRig(app);
    }

    private static decimal? Num(string? json, string key) =>
        json is null ? null : RecordValueProcessor.Parse(json).TryGetValue(key, out var v) && v is { } e && e.ValueKind == System.Text.Json.JsonValueKind.Number
            ? e.GetDecimal() : null;

    private (IReadOnlyList<JournalEntry> Merged, IReadOnlyList<JournalEntry> Input) Last(int order)
    {
        var hit = _app.Seen.Where(s => s.Order == order).Last();
        return (hit.Merged, hit.Input);
    }

    [Fact]
    public async Task V1_Order9_SeesSilentRollupWrite_WithFirstBeforeAndFinalAfter()
    {
        var c = await _rig.SetupAsync();
        var lineModule = await JsonOf(await _rig.Admin.GetAsync($"{Base}/modules/{c.SrcLine}"));
        var detailId = lineModule.GetProperty("blocks").EnumerateArray().SelectMany(b => b.GetProperty("fields").EnumerateArray())
            .First(f => f.GetProperty("type").GetString() == "reference").GetProperty("id").GetInt64();
        var rollup = await AddField(_rig.Admin, c.Src, "rollup",
            new { rollup = new { sourceFieldId = detailId, function = "sum", aggregateFieldId = c.LineQtyId } });
        var s = await _rig.NewSourceAsync(c, "PO-9001", 10);

        // 同一請求改兩次相關量：改既有列 10 → 15、新增一列 7；彙總應從 10 直接看到終值 22
        var record = await _rig.GetAsync(s.Id);
        var row = record.GetProperty("details").GetProperty(c.SrcLine)[0];
        _app.Seen.Clear();
        var res = await _rig.Admin.PutAsJsonAsync($"{Base}/records/{s.Id}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [c.SrcLine] =
                [
                    new { id = s.LineId, values = new Dictionary<string, object> { [c.LineQty] = 15 }, rowVersion = row.GetProperty("rowVersion").GetString() },
                    new { values = new Dictionary<string, object> { [c.LineTitle] = "墊片", [c.LineQty] = 7 } }
                ]
            }
        });
        res.StatusCode.Should().Be(HttpStatusCode.OK, await res.Content.ReadAsStringAsync());

        var (merged, _) = Last(9);
        var header = merged.Single(e => e.RecordId == s.Id);
        Num(header.BeforeValues, rollup.Key).Should().Be(10m);
        Num(header.AfterValues, rollup.Key).Should().Be(22m);
        merged.Should().Contain(e => e.RecordId == s.LineId && e.Kind == JournalKind.Modified);
        merged.Count(e => e.Kind == JournalKind.Added).Should().Be(1, "新增的那一列");
    }

    [Fact]
    public async Task V4_Order7_InputEntries_DistinguishRowDelete_Cancel_Relink()
    {
        var c = await _rig.SetupAsync(lineTrace: true);
        var key = await _rig.DefineAsync(c);
        var s = await _rig.NewSourceAsync(c, "PO-9002", 10);
        var target = await _rig.ConvertAsync(s, key, (s.LineId, 4));
        var lineIds = await _rig.TargetLineIdsAsync(c, target);

        // 刪列（DetailWriter 軟刪）：輸入界線內有該列的 BeforeDeleted false → AfterDeleted true
        var record = await _rig.GetAsync(target);
        var row = record.GetProperty("details").GetProperty(c.DstLine)[0];
        _app.Seen.Clear();
        (await _rig.Sales.PutAsJsonAsync($"{Base}/records/{target}", new
        {
            values = new { }, rowVersion = record.GetProperty("rowVersion").GetString(),
            details = new Dictionary<string, object[]>
            {
                [c.DstLine] = [new { id = lineIds[0], rowVersion = row.GetProperty("rowVersion").GetString(), _delete = true }]
            }
        })).StatusCode.Should().Be(HttpStatusCode.OK);
        var (_, input) = Last(7);
        input.Should().Contain(e => e.RecordId == lineIds[0] && !e.BeforeDeleted && e.AfterDeleted);

        // 取消：表頭狀態從草稿到作廢出現在輸入界線內
        _app.Seen.Clear();
        await ConversionQuantityRig.OkAsync(await _rig.SetStatusAsync(c, target, c.Void));
        (_, input) = Last(7);
        var cancel = input.Single(e => e.RecordId == target);
        RecordValueProcessor.Parse(cancel.BeforeValues!)[c.DstStatus]!.Value.GetString().Should().Be($"opt_{c.Draft}");
        RecordValueProcessor.Parse(cancel.AfterValues)[c.DstStatus]!.Value.GetString().Should().Be($"opt_{c.Void}");
    }
}
