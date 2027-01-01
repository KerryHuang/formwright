using System.Diagnostics;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.FieldTypes;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.TestSupport;
using FluentAssertions;
using Xunit.Abstractions;

namespace DynamicModules.ApplicationTests.Dynamic;

/// <summary>
/// T-IM06c 量測：一次匯入 1000 列（出廠上限）的時間。預設不跑，用 <c>--filter FullyQualifiedName~ImportBenchmarkTests</c> 執行；
/// PostgreSQL 另設 <c>FORMWRIGHT_TEST_DB=postgres</c>，列數用 <c>IMPORT_BENCH_ROWS</c> 改。只斷言筆數，不斷言時間。
/// </summary>
[Trait("Category", "Benchmark")]
public class ImportBenchmarkTests(ITestOutputHelper output) : ImportWriteTestBase
{
    private static readonly int Rows = int.TryParse(Environment.GetEnvironmentVariable("IMPORT_BENCH_ROWS"), out var n) ? n : 1000;

    private async Task Measure(string scenario, string module, string[] lines)
    {
        var preview = Stopwatch.StartNew();
        (await Preview(module, lines)).Errors.Should().BeEmpty();
        preview.Stop();
        var commit = Stopwatch.StartNew();
        var result = await MustImport(module, lines);
        commit.Stop();
        result.Created.Should().Be(Rows);
        output.WriteLine($"{scenario}，{Rows} 列：預覽 {preview.Elapsed.TotalSeconds:F1} 秒、匯入 {commit.Elapsed.TotalSeconds:F1} 秒");
    }

    private static IEnumerable<int> Each => Enumerable.Range(1, Rows);

    [Fact]
    public async Task Plain_module()
    {
        var s = await BuildStock("ba");
        await Measure("沒有事件", s.Move, [$"{K(s.MoveTitle)},品項,數量", .. Each.Select(i => $"r{i},A{i % 20},{i}")]);
    }

    [Fact]
    public async Task Module_with_events_and_a_transition()
    {
        var s = await BuildStock("bb");
        await AddEvent(Event("bb-post", s.Doc, OnTransition(s.DocDone),
            Create("post", s.Move, null, Const(s.MoveTitle, "\"過帳\""), Const(s.MoveItem, "\"A\""), Const(s.MoveQty, "1"))));
        await AddCheck("bb-min", s.Move, [s.MoveItem], s.MoveQty, "gte", 0, "庫存不足");
        await Measure("有事件、檢查與狀態轉移", s.Doc, [$"{K(await Title(s.Doc))},狀態", .. Each.Select(i => $"r{i},已完成")]);
        Records(s.Move).Should().HaveCount(Rows);
    }

    [Fact]
    public async Task References_by_number_without_an_index()
    {
        await NewModule("bc-partner");
        await MustAdd("bc-partner", FieldType.AutoNumber, new FieldConfig { Format = "C-{0000}" }, "編號");
        await Send(new ActivateModuleRequest("bc-partner"));
        await MustImport("bc-partner", [K(await Title("bc-partner")), .. Each.Select(i => $"往來對象 {i}")]);
        await NewModule("bc-order");
        await MustAdd("bc-order", FieldType.Reference, RefTo("bc-partner"), "客戶");
        await Send(new ActivateModuleRequest("bc-order"));
        await Measure("參照填編號（編號沒有索引，目標筆數同列數）", "bc-order",
            [$"{K(await Title("bc-order"))},客戶", .. Each.Select(i => $"o{i},C-{i:0000}")]);
    }
}
