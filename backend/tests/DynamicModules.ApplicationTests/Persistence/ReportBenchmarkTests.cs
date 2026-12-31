using System.Diagnostics;
using System.Text.Json;
using DynamicModules.Application;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.Application.Dynamic.FieldService.Commands.AddField;
using DynamicModules.Application.Dynamic.ModuleService.Commands.ActivateModule;
using DynamicModules.Application.Dynamic.ModuleService.Commands.CreateModule;
using DynamicModules.Application.Dynamic.ModuleService.Data;
using DynamicModules.Application.Dynamic.ModuleService.Queries.GetModule;
using DynamicModules.Application.Dynamic.ReportService;
using DynamicModules.Application.Dynamic.ReportService.Data;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Reports;
using DynamicModules.Domain.ValueObjects;
using DynamicModules.Persistence;
using DynamicModules.Persistence.Seed;
using FluentAssertions;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Xunit.Abstractions;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;
using DynamicModules.TestSupport;

namespace DynamicModules.ApplicationTests.Persistence;

/// <summary>
/// 效能基準（spec §5）：1 萬筆主記錄、每筆 3 列子記錄、含分組與去重，暖身 1 次後量 5 次，中位數要在 1 秒內。
/// 暖身那次不計時（排除 JIT、EF 查詢編譯、資料庫快取的冷啟動）；中位數擋不住整段期間的機器負載，要在沒有其他吃 CPU 工作時跑。
/// 預設不跑，用 <c>dotnet test backend --filter Category=Benchmark</c> 執行。
/// </summary>
[Trait("Category", "Benchmark")]
public class ReportBenchmarkTests(ITestOutputHelper output)
{
    private const int MainCount = 10_000;
    private const int ChildPerMain = 3;
    private const int Runs = 5;

    private sealed class FakeUser : ICurrentUser { public string UserId => "admin"; }

    private sealed class FakeTime : IBusinessTime
    {
        public DateTime Now => new(2026, 11, 5, 9, 0, 0);
        public DateOnly Today => DateOnly.FromDateTime(Now);
    }

    private static I18nText Text(string zh) => new([KeyValuePair.Create("zh-TW", zh)]);

    [Fact]
    public async Task Run_10k_Main_30k_Child_GroupAndDedupe_Under1s()
    {
        await using var db = await TestDb.CreateAsync();
        await SeedData.EnsureSeededAsync(db.Context);
        await TestPermits.RunForTestsAsync(() => DemoPeople.EnsureAsync(db.Context));
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddPersistenceRepositories();
        TestDb.AddProviderServices(services);
        services.AddScoped(_ => db.Context);
        services.AddScoped<IWorkSavepoints, EfWorkSavepoints>();
        services.AddSingleton<ICurrentUser, FakeUser>();
        services.AddSingleton<IBusinessTime, FakeTime>();
        services.AddSingleton(new AuthSettings(false));
        await using var sp = services.BuildServiceProvider();
        var mediator = sp.GetRequiredService<IMediator>();

        async Task<ModuleDetailResponse> Module(string key) => (ModuleDetailResponse)(await mediator.Send(new GetModuleRequest(key))).Data!;
        async Task<FieldResponse> Add(string key, FieldType type, FieldConfig? config = null) =>
            (FieldResponse)(await mediator.Send(new AddFieldRequest(key, (await Module(key)).Blocks[0].Id, type, Text(type.ToString()), config ?? new FieldConfig()))).Data!;

        await mediator.Send(new CreateModuleRequest("bench-order", Text("訂單"), null, null));
        var amount = await Add("bench-order", FieldType.Decimal);
        var region = await Add("bench-order", FieldType.Text);
        await mediator.Send(new CreateModuleRequest("bench-ship", Text("出貨"), null, null));
        var link = await Add("bench-ship", FieldType.Reference,
            new FieldConfig { RefTarget = new ReferenceTarget(ReferenceTarget.ModuleKind, "bench-order"), Relation = ReferenceRelation.Detail });
        var qty = await Add("bench-ship", FieldType.Integer);
        var warehouse = await Add("bench-ship", FieldType.Text);
        (await mediator.Send(new ActivateModuleRequest("bench-order"))).IsSuccess.Should().BeTrue();
        (await mediator.Send(new ActivateModuleRequest("bench-ship"))).IsSuccess.Should().BeTrue();

        Record NewRecord(long moduleId, object values)
        {
            var r = new Record { ModuleId = moduleId, Title = "r", OwnerUserId = "admin", ValuesJson = JsonSerializer.Serialize(values), RowVersion = "v1" };
            r.StampCreated("admin", new DateTime(2026, 11, 5));
            return r;
        }

        var orderModule = (await Module("bench-order")).Id;
        var shipModule = (await Module("bench-ship")).Id;
        var rnd = new Random(20261105);
        var seed = Stopwatch.StartNew();
        var mains = Enumerable.Range(0, MainCount)
            .Select(i => NewRecord(orderModule, new Dictionary<string, object> { [amount.Key] = 10m, [region.Key] = $"R{i % 10}" })).ToList();
        db.Context.AddRange(mains);
        await db.Context.SaveChangesAsync();
        var kids = mains.SelectMany(m => Enumerable.Range(0, ChildPerMain).Select(_ => NewRecord(shipModule,
            new Dictionary<string, object> { [link.Key] = m.Id, [qty.Key] = 2, [warehouse.Key] = $"W{rnd.Next(5)}" }))).ToList();
        db.Context.AddRange(kids);
        await db.Context.SaveChangesAsync();
        // 明細列靠關係欄位的索引連回表頭（正式寫入一律有）
        db.Context.AddRange(kids.Select((k, i) => new RecordIndex { RecordId = k.Id, FieldId = link.Id, RefKey = mains[i / ChildPerMain].Id.ToString() }));
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();
        seed.Stop();
        output.WriteLine($"寫入 {MainCount} 筆主記錄、{MainCount * ChildPerMain} 筆子記錄：{seed.Elapsed.TotalSeconds:F1} s");

        var main = (FieldResponse f) => new ReportFieldRef("main", f.Id, null);
        var child = (FieldResponse f) => new ReportFieldRef("child", f.Id, null);
        var definition = new ReportDefinition(1, "bench-order", new ReportChild("bench-ship", link.Id), [],
            [new ReportGroup(child(warehouse), null)],
            [new ReportMeasure("sum", "sum", main(amount), null), new ReportMeasure("qty", "sum", child(qty), null), new ReportMeasure("mains", "countMain", null, null)],
            [], null, null, [], "table");

        var runner = sp.GetRequiredService<ReportRunner>();
        var times = new List<double>();
        for (var i = -1; i < Runs; i++) // i = -1 是暖身，只驗正確性、不計時
        {
            var sw = Stopwatch.StartNew();
            var r = await runner.RunAsync(definition, new ReportRunOptions(null, null), CancellationToken.None);
            sw.Stop();
            if (i >= 0) times.Add(sw.Elapsed.TotalMilliseconds);
            else output.WriteLine($"暖身（ms，不計）：{sw.Elapsed.TotalMilliseconds:F0}");
            r.State.Should().Be("ok");
            r.Total!["sum"].Should().Be(MainCount * 10m); // 去重：3 列子記錄不會讓金額變 3 倍
            r.Total["qty"].Should().Be(MainCount * ChildPerMain * 2m);
            r.Total["mains"].Should().Be(MainCount);
            r.Groups.Should().HaveCount(5);
        }
        var median = times.Order().ElementAt(Runs / 2);
        output.WriteLine($"各次（ms）：{string.Join(", ", times.Select(t => t.ToString("F0")))}");
        output.WriteLine($"中位數：{median:F0} ms（{Runs} 次）");
        output.WriteLine($".NET {Environment.Version}");
        median.Should().BeLessThan(1000);
    }

    /// <summary>
    /// s3b4 的查詢成本：1 萬筆單據（日期、金額、類別），同一份資料依序量
    /// 一般分組、四個量值各用一種期間（本期、期初、期末，各期間各查一次）、十列的列結構（含展開、欄分組與公式）。
    /// 列結構每個資料列／展開列各跑一次一般彙總，所以查詢數是資料列數加展開列數，不是窗口數乘列數（見設計 §8.3 的偏離說明）。
    /// 只輸出各自的中位數；這裡的門檻是整體 3 秒內，不是退步比較。
    /// </summary>
    [Fact]
    public async Task Run_10k_WindowedAndStatement_ReportMedians()
    {
        await using var db = await TestDb.CreateAsync();
        await SeedData.EnsureSeededAsync(db.Context);
        await TestPermits.RunForTestsAsync(() => DemoPeople.EnsureAsync(db.Context));
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddPersistenceRepositories();
        TestDb.AddProviderServices(services);
        services.AddScoped(_ => db.Context);
        services.AddScoped<IWorkSavepoints, EfWorkSavepoints>();
        services.AddSingleton<ICurrentUser, FakeUser>();
        services.AddSingleton<IBusinessTime, FakeTime>();
        services.AddSingleton(new AuthSettings(false));
        await using var sp = services.BuildServiceProvider();
        var mediator = sp.GetRequiredService<IMediator>();

        async Task<ModuleDetailResponse> Module(string key) => (ModuleDetailResponse)(await mediator.Send(new GetModuleRequest(key))).Data!;
        async Task<FieldResponse> Add(string key, FieldType type, FieldConfig? config = null) =>
            (FieldResponse)(await mediator.Send(new AddFieldRequest(key, (await Module(key)).Blocks[0].Id, type, Text(type.ToString()), config ?? new FieldConfig()))).Data!;

        await mediator.Send(new CreateModuleRequest("bench-move", Text("異動"), null, null));
        var qty = await Add("bench-move", FieldType.Decimal);
        var day = await Add("bench-move", FieldType.Date);
        var kind = await Add("bench-move", FieldType.Text);
        (await mediator.Send(new ActivateModuleRequest("bench-move"))).IsSuccess.Should().BeTrue();
        var moduleId = (await Module("bench-move")).Id;

        // 基準日 2026-11-05：本期是上個月（2026-10），資料散在前 12 個月
        var rnd = new Random(20261205);
        var rows = Enumerable.Range(0, MainCount).Select(i =>
        {
            var d = new DateTime(2025, 11, 1).AddDays(rnd.Next(0, 360));
            var r = new Record
            {
                ModuleId = moduleId, Title = "r", OwnerUserId = "admin", RowVersion = "v1",
                ValuesJson = JsonSerializer.Serialize(new Dictionary<string, object> { [qty.Key] = rnd.Next(1, 50) * (i % 3 == 0 ? -1m : 1m), [day.Key] = d.ToString("yyyy-MM-dd"), [kind.Key] = $"K{i % 8}" }),
            };
            r.StampCreated("admin", new DateTime(2026, 11, 5));
            return r;
        }).ToList();
        db.Context.AddRange(rows);
        await db.Context.SaveChangesAsync();
        db.Context.ChangeTracker.Clear();

        var main = (FieldResponse f) => new ReportFieldRef("main", f.Id, null);
        var range = new ReportDateRange("lastMonth", null);
        ReportMeasure M(string id, ReportWindow? window = null) => new(id, "sum", main(qty), null, Window: window);
        ReportDefinition Plain(List<ReportMeasure> measures) =>
            new(1, "bench-move", null, [], [new ReportGroup(main(kind), null)], measures, [], main(day), range, [], "table");
        ReportLine Data(string id, ReportExpand? expand = null) =>
            new(id, "data", Text(id), [], null, expand, null, false, 1, false, "number", null);
        ReportLine Formula(string id, string expr) => new(id, "formula", Text(id), null, null, null, expr, false, 0, true, "number", null);
        var statement = new ReportDefinition(1, "bench-move", null, [], [], [M("s")], [], main(day), new ReportDateRange("lastMonths", 6), [], "table",
            Layout: new ReportLayout("statement", new ReportColumnGroup(main(day), "month"),
            [
                new ReportLine("h", "heading", Text("h"), null, null, null, null, false, 0, true, "number", null),
                Data("d1"), Data("d2", new ReportExpand(main(kind), true)), Data("d3"), Data("d4", new ReportExpand(main(kind), true)),
                Data("d5"), Data("d6"), Formula("f1", "{d1} + {d2}"), Formula("f2", "{f1} - {d3}"), Formula("f3", "{f2} / {d1}"),
            ]));

        var cases = new (string Name, ReportDefinition Definition)[]
        {
            ("一般分組（1 個量值）", Plain([M("a")])),
            ("四個量值：本期、期初、期末、本期（3 個期間）", Plain([M("a"), M("open", new ReportWindow("beginning", "beforeRangeStart")), M("close", new ReportWindow("beginning", "rangeEnd")), M("b")])),
            ("列結構：6 個資料列（其中 2 個各展開 8 子列）＋3 個公式列，欄分組 6 個月", statement),
        };
        var runner = sp.GetRequiredService<ReportRunner>();
        var all = new List<double>();
        foreach (var (name, definition) in cases)
        {
            var times = new List<double>();
            for (var i = -1; i < Runs; i++) // i = -1 是暖身
            {
                var sw = Stopwatch.StartNew();
                var r = await runner.RunAsync(definition, new ReportRunOptions(null, null), CancellationToken.None);
                sw.Stop();
                r.State.Should().Be("ok", name);
                if (i >= 0) times.Add(sw.Elapsed.TotalMilliseconds);
            }
            var median = times.Order().ElementAt(Runs / 2);
            all.Add(median);
            output.WriteLine($"{name}：中位數 {median:F0} ms（各次 {string.Join(", ", times.Select(t => t.ToString("F0")))}）");
        }
        output.WriteLine($".NET {Environment.Version}，{MainCount} 筆");
        all.Should().OnlyContain(m => m < 3000);
    }
}

