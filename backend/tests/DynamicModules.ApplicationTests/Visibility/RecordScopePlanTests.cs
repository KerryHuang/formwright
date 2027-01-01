using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using Xunit.Abstractions;
using Module = DynamicModules.Domain.Entities.Dynamic.Module;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// 三層範圍條件的執行計畫（vg1 設計第 10 節）：表頭 2 萬、明細 4 萬、子表 8 萬筆時，讀幾列子表只碰相關的列，不掃整張記錄表、索引表，
/// 也不把上層模組的記錄整個讀過。只在 PostgreSQL 跑（FORMWRIGHT_TEST_DB=postgres）。
/// </summary>
[Trait("Category", "Postgres")]
public class RecordScopePlanTests(ITestOutputHelper output) : DesignerTestBase
{
    private const int Heads = 20_000, HeadBase = 1_000_000, LineBase = 2_000_000, SubBase = 3_000_000;

    /// <summary>一次讀最多 50 列子表：每列回到兩層上層，各碰幾列索引與記錄，寬放之後仍遠低於任何一層的總筆數。</summary>
    private const double MaxRowsTouched = 2_000;

    private readonly Capture _capture = new();

    protected override IReadOnlyList<IInterceptor> ExtraInterceptors => [_capture];

    [PostgresFact]
    public async Task U3_Three_layer_scope_reads_touch_only_the_related_rows()
    {
        foreach (var key in new[] { "pl-head", "pl-line", "pl-sub" }) await NewModule(key);
        var lineLink = await MustAdd("pl-line", FieldType.Reference, RefTo("pl-head", ReferenceRelation.Detail), "表頭");
        var subLinkId = (await MustAdd("pl-sub", FieldType.Reference, RefTo("pl-head"), "明細")).Id;
        foreach (var key in new[] { "pl-head", "pl-line", "pl-sub" }) (await Send(new ActivateModuleRequest(key))).IsSuccess.Should().BeTrue();
        var link = Db.Context.Set<Field>().Single(f => f.Id == subLinkId);
        link.Config = link.Config with { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, "pl-line"), Relation = ReferenceRelation.Detail };
        await Db.Context.SaveChangesAsync();
        Db.Context.ChangeTracker.Clear();
        long IdOf(string key) => Db.Context.Set<Module>().Single(m => m.Key == key).Id;
        var (toHead, toLine) = (Db.Context.Set<Field>().AsNoTracking().Single(f => f.Id == lineLink.Id), Db.Context.Set<Field>().AsNoTracking().Single(f => f.Id == subLinkId));
        var sub = IdOf("pl-sub");

        await using var sql = new NpgsqlConnection(Db.PostgresConnectionString);
        await sql.OpenAsync();
        foreach (var (module, start, count) in new[] { (IdOf("pl-head"), HeadBase, Heads), (IdOf("pl-line"), LineBase, Heads * 2), (sub, SubBase, Heads * 4) })
            await ExecuteAsync(sql, $"""
                INSERT INTO "Dynamic_Record" ("Id", "ModuleId", "Title", "ValuesJson", "OwnerUserId", "CreatedUserId", "CreatedTime", "RowVersion", "DeleteFlag")
                SELECT {start} + g, {module}, 'R' || g, '{"{}"}', CASE WHEN (({start} + g) % 2) = 0 THEN 'sales01' ELSE 'admin' END, 'admin', now()::timestamp, md5(g::text), false
                FROM generate_series(1, {count}) g
                """);
        foreach (var (field, child, parent, count) in new[] { (lineLink.Id, LineBase, HeadBase, Heads * 2), (subLinkId, SubBase, LineBase, Heads * 4) })
            await ExecuteAsync(sql, $"""
                INSERT INTO "Dynamic_RecordIndex" ("RecordId", "FieldId", "Seq", "RefKey", "TextTruncated")
                SELECT {child} + g, {field}, 0, ({parent} + (g + 1) / 2)::text, false FROM generate_series(1, {count}) g
                """);
        await ExecuteAsync(sql, "ANALYZE");

        var records = Svc<IRecordRepository>();
        var ids = Enumerable.Range(1, 50).Select(i => (long)SubBase + i).ToList();
        var keys = Enumerable.Range(1, 25).Select(i => (LineBase + i).ToString(CultureInfo.InvariantCulture)).ToList();
        var slow = new List<string>();
        foreach (var (name, header) in new[] { ("全部", RecordScope.All), ("只看建立者", RecordScope.Owners(["sales01"])) })
        {
            var scope = header.UnderParent(toHead).UnderParent(toLine).And(header); // 同 DetailChain.RowsOf
            // 子表第 g 筆的上層是明細第 (g+1)/2 筆，再上層同理；id 是偶數的建立者才是 sales01，根表頭與列自己都要符合
            long[] Expected(IEnumerable<long> of) => [.. of.Where(id => header.IsAll || id % 2 == 0 && ((id - SubBase + 1) / 2 + 1) / 2 % 2 == 0)];
            await CheckAsync($"{name}／單一上層", Expected([SubBase + 7, SubBase + 8]), async () => (await records.ListByRefInScopeAsync(subLinkId, keys[3], scope, default)).Rows.Select(r => r.Id));
            await CheckAsync($"{name}／25 個上層", Expected(ids), async () => (await records.ListByRefKeysInScopeAsync(subLinkId, keys, scope, default)).Matches.Select(m => m.Record.Id));
            await CheckAsync($"{name}／50 個 id 取值", Expected(ids), async () => (await records.ListInScopeAsync(sub, ids, scope, default)).Select(r => r.Id));
            await CheckAsync($"{name}／50 個 id 只判斷", Expected(ids), async () => await records.ListVisibleIdsAsync(sub, ids, scope, default));
        }
        // U4：只有 id 時先查屬於哪個模組，再依模組讀
        await CheckAsync("50 個 id 定位", ids, async () => (await records.LocateAsync(ids, default)).Select(r => r.Id));
        slow.Should().BeEmpty(string.Join("\n\n", slow));

        async Task CheckAsync(string name, IReadOnlyCollection<long> expected, Func<Task<IEnumerable<long>>> query)
        {
            _capture.Last = null;
            expected.Should().NotBeEmpty(name);
            (await query()).Should().BeEquivalentTo(expected, name);
            var (text, parameters) = _capture.Last ?? throw new InvalidOperationException(name + "：沒有攔到查詢");
            var plan = JsonDocument.Parse(await ExplainAsync(sql, "EXPLAIN (ANALYZE, FORMAT JSON) " + text, parameters)).RootElement[0];
            var scans = Scans(plan.GetProperty("Plan")).ToList();
            var touched = scans.Sum(s => s.Rows);
            var summary = $"{name}：{plan.GetProperty("Execution Time").GetDouble():0.0} ms，碰 {touched:0} 列；" + string.Join("、", scans.Select(s => $"{s.Node} {s.Table} {s.Rows:0}"));
            output.WriteLine(summary);
            if (touched > MaxRowsTouched || scans.Any(s => s.Node == "Seq Scan" && s.Table is "Dynamic_Record" or "Dynamic_RecordIndex")) slow.Add(summary + "\n" + text);
        }
    }

    /// <summary>計畫裡每個掃描節點實際讀出的列數（含被條件濾掉的），乘上執行次數。</summary>
    private static IEnumerable<(string Node, string Table, double Rows)> Scans(JsonElement node)
    {
        double Of(string name) => node.TryGetProperty(name, out var v) ? v.GetDouble() : 0;
        if (node.TryGetProperty("Relation Name", out var table))
            yield return (node.GetProperty("Node Type").GetString()!, table.GetString()!,
                (Of("Actual Rows") + Of("Rows Removed by Filter") + Of("Rows Removed by Index Recheck")) * Of("Actual Loops"));
        if (node.TryGetProperty("Plans", out var plans))
            foreach (var child in plans.EnumerateArray().SelectMany(Scans)) yield return child;
    }

    private static async Task ExecuteAsync(NpgsqlConnection sql, string text)
    {
        await using var command = new NpgsqlCommand(text, sql);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<string> ExplainAsync(NpgsqlConnection sql, string text, IReadOnlyList<NpgsqlParameter> parameters)
    {
        await using var command = new NpgsqlCommand(text, sql);
        foreach (var p in parameters) command.Parameters.Add(p.Clone());
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private sealed class Capture : DbCommandInterceptor
    {
        public (string Text, IReadOnlyList<NpgsqlParameter> Parameters)? Last { get; set; }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command is NpgsqlCommand pg) Last = (pg.CommandText, pg.Parameters.Select(p => p.Clone()).ToList());
            return new ValueTask<InterceptionResult<DbDataReader>>(result);
        }
    }
}
