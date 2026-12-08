using System.Globalization;
using System.Text.Json;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.AppService;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.DemoService.Commands.GenerateDemoData;
using DynamicModules.Domain.Entities.Dynamic;
using DynamicModules.Domain.Data;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Record = DynamicModules.Domain.Entities.Dynamic.Record;

namespace DynamicModules.ApplicationTests.Dynamic.Demo;

/// <summary>測試輔助：直接以 AsNoTracking 讀 DbContext。</summary>
internal static class DemoDb
{
    public static async Task<List<string>> Snapshot(DynamicDbContext db)
    {
        var modules = await db.Set<Module>().AsNoTracking().ToDictionaryAsync(m => m.Id, m => m.Key);
        var fields = await db.Set<Field>().AsNoTracking().ToDictionaryAsync(f => f.Id, f => f.Key);
        var records = (await db.Set<Record>().AsNoTracking().ToListAsync())
            .OrderBy(r => modules[r.ModuleId], StringComparer.Ordinal).ThenBy(r => r.Id)
            .Select(r => $"{modules[r.ModuleId]}|{r.Title}|{r.ValuesJson}|{r.OwnerUserId}|{r.CreatedUserId}|{r.CreatedTime:O}|{r.ModifiedUserId}|{r.ModifiedTime:O}");
        var history = (await db.Set<RecordHistory>().AsNoTracking().ToListAsync()).OrderBy(h => h.Id)
            .Select(h => $"{h.RecordId}|{h.Operation}|{(h.FieldId is { } id ? fields[id] : null)}|{h.OldValue}|{h.NewValue}|{h.ChangedUserId}|{h.ChangedTime:O}");
        // 附件檔案編號（"id":"<32 位十六進位>"）是上傳時隨機產生的（Guid），內容位元組才是固定的；快照比較時只把這種編號蓋掉
        return [.. records.Concat(history).Select(line => System.Text.RegularExpressions.Regex.Replace(line, "\"id\":\"[0-9a-f]{32}\"", "\"id\":\"<file-id>\""))];
    }

    public static Task<List<Record>> Records(DynamicDbContext db, string moduleKey) =>
        db.Set<Record>().AsNoTracking()
            .Where(r => !r.DeleteFlag && db.Set<Module>().Any(m => m.Id == r.ModuleId && m.Key == moduleKey))
            .OrderBy(r => r.Id).ToListAsync();

    public static async Task<string> FieldKey(DynamicDbContext db, string moduleKey, string label) =>
        (await db.Set<Field>().AsNoTracking()
            .Where(f => db.Set<Module>().Any(m => m.Id == f.ModuleId && m.Key == moduleKey)).ToListAsync())
        .Single(f => f.LabelI18n.Resolve("zh-TW") == label).Key;

    public static string? Text(Record r, string key) =>
        JsonDocument.Parse(r.ValuesJson).RootElement.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    public static DateOnly Date(string? s) => DateOnly.ParseExact(s!, "yyyy-MM-dd", CultureInfo.InvariantCulture);
}

/// <summary>建新庫並產生 Demo 資料，失敗時把訊息帶進斷言。</summary>
internal static class DemoGenerated
{
    public static async Task<DemoTestHost> Create(DateOnly today)
    {
        var host = await DemoTestHost.CreateAsync(today);
        var r = await host.Send(new GenerateDemoDataRequest(today));
        r.IsSuccess.Should().BeTrue(r.Message + string.Join(";", r.Errors.Select(e => $"{e.Key}:{string.Join(",", e.Value)}")));
        return host;
    }
}

/// <summary>各自建新庫產生（確定性、回滾）；一個類別最多產生一次（xUnit 類別內序列，多次產生會串成關鍵路徑）。</summary>
public class DemoGenerationTests
{
    private static Task<DemoTestHost> Generated(DateOnly today) => DemoGenerated.Create(today);

    [Fact]
    public async Task Generate_SameToday_TwiceOnFreshDbs_IdenticalSnapshot()
    {
        // A 在新庫真的產生；B 是共用快照的複本（快照是另一次在新庫的完整產生），兩次產生結果要相同。
        // Sqlite 的 async 實為同步，不用 Task.Run 就會依序跑
        var (hostA, hostB) = (Task.Run(() => Generated(DemoTestHost.Today)), DemoSnapshot.CreateHostAsync());
        await using var a = await hostA;
        await using var b = await hostB;

        var snapshot = await DemoDb.Snapshot(a.Db.Context);
        snapshot.Should().HaveCountGreaterThan(300);
        snapshot.Should().Equal(await DemoDb.Snapshot(b.Db.Context));
        // 維運中心的示範只在 Demo 站（Demo:LoginEnabled）：客戶安裝產生 Demo 資料不寫同意標記與送出紀錄（O3 §13.4）
        (await a.Db.Context.Set<OpsCenterSentLog>().AsNoTracking().AnyAsync()).Should().BeFalse();
        (await a.Db.Context.Set<SystemSetting>().AsNoTracking().AnyAsync(s => s.Key == "opsCenter.telemetryConsent")).Should().BeFalse();
    }

    [Fact]
    public async Task Generate_FailsMidway_RollsBackEverything()
    {
        await using var host = await DemoTestHost.CreateAsync(configure: DemoPeopleTests.WithoutMaintenanceUser);
        var db = host.Db.Context;
        var modules = await db.Set<Module>().AsNoTracking().CountAsync();
        var records = await db.Set<Record>().AsNoTracking().CountAsync();
        var sequences = await db.Set<NumberSequence>().AsNoTracking().CountAsync();
        var first = DemoTimeline.Plan(DemoTestHost.Today, DemoCatalog.ScenariosFor(DemoCatalog.AppIds)).OrderBy(s => s.At).First(s => s.UserId == "maint01");

        var r = await host.Send(new GenerateDemoDataRequest(DemoTestHost.Today));

        r.IsSuccess.Should().BeFalse();
        r.IsConflict.Should().BeFalse();
        r.IsForbidden.Should().BeFalse();
        r.IsNotFound.Should().BeFalse();
        r.Errors["demo"].Single().Should().StartWith($"{first.Label}：");
        (await db.Set<Module>().AsNoTracking().CountAsync()).Should().Be(modules);
        (await db.Set<Record>().AsNoTracking().CountAsync()).Should().Be(records);
        (await db.Set<NumberSequence>().AsNoTracking().CountAsync()).Should().Be(sequences);
    }
}

/// <summary>每一步清掉 change tracker（#200）：只建結構、不跑時間軸，自己一個類別。</summary>
public class DemoGenerationStepScopeTests
{
    [Fact]
    public async Task BeginStep_DropsEntitiesTrackedByEarlierSteps()
    {
        await using var host = await DemoTestHost.CreateAsync();
        var db = host.Db.Context;
        DemoContext? context = null;
        // 和正式的產生指令一樣：一個交易，建示範人員與結構要寫授權資料所以走授權閘門
        await using var tx = await host.Services.GetRequiredService<ITransactionManager>().BeginAsync(CancellationToken.None);
        var built = await host.Services.GetRequiredService<PermissionAdminGate>().RunAsync(async () =>
        {
            await host.Services.GetRequiredService<IDemoPeople>().AddAsync(CancellationToken.None);
            (context, var failed) = await host.Services.GetRequiredService<DemoStructure>().BuildAsync(DemoTestHost.Today, CancellationToken.None);
            return failed ?? ServiceResult.Success();
        }, CancellationToken.None, systemAdminVerified: true);
        built.IsSuccess.Should().BeTrue(built.Message);
        db.ChangeTracker.Entries().Should().NotBeEmpty("建結構會留下追蹤中的實體，否則這個測試驗不到東西");

        context!.BeginStep!();

        // 整段產生共用一個 DbContext：不清掉的話每步的 SaveChanges 要掃過先前所有實體，耗時是清掉的三倍
        db.ChangeTracker.Entries().Should().BeEmpty();
    }
}

/// <summary>建結構階段就回報進度（#256）：看到示範儀表板建齊就中斷（劇本一步都還沒跑），不跑完整產生。</summary>
public class DemoGenerationSetupProgressTests
{
    private sealed class StopAfterStructure : Exception;

    /// <summary>每次回報當下看一眼資料庫；示範儀表板建齊後丟例外中斷，整批回滾。</summary>
    private sealed class Observer(DynamicDbContext db) : IProgress<(int Done, int Total)>
    {
        public List<(int Done, int Total, int Apps)> Seen { get; } = [];

        public void Report((int Done, int Total) value)
        {
            var ids = DemoCatalog.AppIds.ToList();
            Seen.Add((value.Done, value.Total, db.Set<App>().AsNoTracking().Count(a => ids.Contains(a.Key))));
            if (db.Set<Dashboard>().AsNoTracking().Count(d => d.OwnerUserId == null) >= DemoDashboards.All.Count)
                throw new StopAfterStructure();
        }
    }

    [Fact]
    public async Task Generate_ReportsEachInstalledApp_BeforeTimelineStarts()
    {
        await using var host = await DemoTestHost.CreateAsync();
        var observer = new Observer(host.Db.Context);
        var timeline = DemoTimeline.Plan(DemoTestHost.Today, DemoCatalog.ScenariosFor(DemoCatalog.AppIds)).Count;

        var run = () => host.Send(new GenerateDemoDataRequest(DemoTestHost.Today, observer));

        await run.Should().ThrowAsync<StopAfterStructure>();
        var seen = observer.Seen;
        (seen[0].Done, seen[0].Apps).Should().Be((1, 0), "示範人員建完、第一個應用程式還沒裝就有第一次回報");
        seen.Select(s => s.Apps).Distinct().Should().Equal(Enumerable.Range(0, DemoCatalog.AppIds.Count + 1), "每裝完一個應用程式至少回報一次");
        seen.Select(s => s.Done).Should().Equal(Enumerable.Range(1, seen.Count));
        // 中斷點是最後一張儀表板那次回報：示範人員 1 次＋建結構，之後才輪到劇本第一步
        seen.Should().HaveCount(1 + DemoStructure.StepCount);
        seen.Select(s => s.Total).Distinct().Should().Equal([seen.Count + timeline + 2], "總數一開始就含建結構、劇本與劇本之後的兩步");
    }
}

/// <summary>跨年那天產生：分布仍成立（自己一個類別，才不和同類別的其他產生串行）。</summary>
public class DemoGenerationNewYearsTests
{
    [Fact]
    public async Task Generate_OnNewYearsDay_SucceedsWithDistributions()
    {
        var today = new DateOnly(2027, 1, 1);
        await using var host = await DemoGenerated.Create(today);
        var db = host.Db.Context;

        var status = await DemoDb.FieldKey(db, "sales-order", "狀態");
        var due = await DemoDb.FieldKey(db, "sales-order", "交期");
        var orderDate = await DemoDb.FieldKey(db, "sales-order", "訂單日期");
        var open = (await db.Set<FieldOption>().AsNoTracking().ToListAsync())
            .Where(o => o.LabelI18n.Resolve("zh-TW") is "已確認" or "已出貨").Select(o => $"opt_{o.Id}").ToHashSet();
        // 報價單轉出的訂單沒有交期，不在這個分布裡
        var orders = (await DemoDb.Records(db, "sales-order")).Where(o => DemoDb.Text(o, orderDate) != null && DemoDb.Text(o, due) != null).ToList();
        orders.Count(o => DemoDb.Date(DemoDb.Text(o, due)) < today && open.Contains(DemoDb.Text(o, status)!))
            .Should().BeGreaterThanOrEqualTo(4);
        var december = orders.Where(o => DemoDb.Date(DemoDb.Text(o, orderDate)).Month == 12).ToList();
        december.Should().NotBeEmpty().And.OnlyContain(o => o.Title.StartsWith("SO-202612-"));

        var machine = await DemoDb.FieldKey(db, "maint-care", "設備");
        var careDate = await DemoDb.FieldKey(db, "maint-care", "保養日期");
        var next = await DemoDb.FieldKey(db, "maint-care", "下次保養日");
        (await DemoDb.Records(db, "maint-care")).GroupBy(c => JsonDocument.Parse(c.ValuesJson).RootElement.GetProperty(machine).GetInt64())
            .Select(g => DemoDb.Date(DemoDb.Text(g.MaxBy(c => DemoDb.Date(DemoDb.Text(c, careDate)))!, next)))
            .Count(d => d >= today && d <= today.AddDays(6)).Should().BeGreaterThanOrEqualTo(2);
    }
}

/// <summary>用共用的產生結果（Today = 2026-11-05）就能驗的部分。</summary>
[Collection(DemoGeneratedCollection.Name)]
public class DemoGenerationSharedTests(DemoGeneratedFixture fx)
{
    /// <summary>附件欄位不列入「全部欄位型別都有值」的檢查：只有設計案的設計圖檔有附件，檔案由 <c>DesignCaseScenario</c> 經上傳指令產生（見 DesignCaseScenarioTests）。</summary>
    private static readonly FieldType[] RecordValueTypes = [.. Enum.GetValues<FieldType>().Where(t => t != FieldType.Attachment)];

    [Fact]
    public async Task Generate_CoversAllRecordValueFieldTypes()
    {
        fx.Generated();
        var db = fx.Host.Db.Context;
        // 生產、設備保養與品質管理（pb4 從生產搬出）的模組，加上它們用的共用主檔往來對象與設備（客戶與貢獻的欄位在那裡，s2d-1f、pb4 D-04）
        var mesKeys = fx.Host.Services.GetRequiredService<AppCatalog>().BuiltIns
            .Where(p => p.Manifest.Id is DemoCatalog.ProductionAppId or DemoCatalog.MaintenanceAppId or DemoCatalog.QualityAppId)
            .SelectMany(p => p.Modules).Select(m => m.Key).Append("master-partner").Append("master-equipment").ToList();
        var moduleIds = await db.Set<Module>().AsNoTracking().Where(m => mesKeys.Contains(m.Key)).Select(m => m.Id).ToListAsync();
        moduleIds.Should().HaveCount(mesKeys.Count);
        var fields = await db.Set<Field>().AsNoTracking()
            .Where(f => moduleIds.Contains(f.ModuleId) && f.Status == FieldStatus.Active).ToListAsync();
        fields.Select(f => f.Type).Distinct().Should().BeEquivalentTo(RecordValueTypes);

        var filled = (await db.Set<Record>().AsNoTracking().Where(r => moduleIds.Contains(r.ModuleId)).ToListAsync())
            .SelectMany(r => JsonDocument.Parse(r.ValuesJson).RootElement.EnumerateObject())
            .Where(p => p.Value.ValueKind != JsonValueKind.Null).Select(p => p.Name).ToHashSet();
        foreach (var type in RecordValueTypes)
            fields.Should().Contain(f => f.Type == type && filled.Contains(f.Key), $"{type} 要有欄位在某筆記錄有值");
    }

    [Fact]
    public async Task Generate_CreatesPeopleFlaggedAsDemo()
    {
        fx.Generated();

        var users = await fx.Host.Db.Context.Set<AppUser>().AsNoTracking().ToDictionaryAsync(u => u.UserId);
        users["sales01"].IsDemoAccount.Should().BeTrue();
        users["sales01"].PasswordHash.Should().BeNull();
        users["admin"].IsDemoAccount.Should().BeFalse();
    }

    [Fact]
    public void Generate_ReportsProgress()
    {
        fx.Generated();
        var steps = ((DemoGenerateResult)fx.Result.Data!).Steps;

        fx.Progress.Should().HaveCount(steps);
        fx.Progress[^1].Should().Be((steps, steps));
        fx.Progress.Should().OnlyContain(p => p.Total == steps);
    }

    [Fact]
    public void Generate_ProgressCountsSetupAndTimeline_UpByOne()
    {
        fx.Generated();
        var timeline = DemoTimeline.Plan(DemoTestHost.Today, DemoCatalog.ScenariosFor(DemoCatalog.AppIds)).Count;
        var total = fx.Progress[0].Total;

        total.Should().BeGreaterThan(timeline, "建結構也算步數");
        fx.Progress.Select(p => p.Done).Should().Equal(Enumerable.Range(1, total));
        fx.Progress.Should().OnlyContain(p => p.Total == total);
    }
}

/// <summary>平移今天 10 天後，各筆日期同步平移。自己產生兩份（基準與平移後，Task.Run 平行），不掛共用 collection，才不拖長共用產生結果那條串行鏈。</summary>
public class DemoGenerationShiftedTodayTests
{
    [Fact]
    public async Task Generate_ShiftedToday_SameRelativeDates()
    {
        var shifted = DemoTestHost.Today.AddDays(10);
        // 基準（今天）用共用快照的複本，平移後的那份真的產生
        var (baseTask, shiftedTask) = (DemoSnapshot.CreateHostAsync(), Task.Run(() => DemoGenerated.Create(shifted)));
        await using var baseHost = await baseTask;
        await using var host = await shiftedTask;

        async Task<List<DateOnly>> OrderDates(DynamicDbContext db)
        {
            var key = await DemoDb.FieldKey(db, "sales-order", "訂單日期");
            return (await DemoDb.Records(db, "sales-order")).Where(o => DemoDb.Text(o, key) != null).Select(o => DemoDb.Date(DemoDb.Text(o, key))).ToList();
        }
        var before = await OrderDates(baseHost.Db.Context);
        var after = await OrderDates(host.Db.Context);
        after.Should().HaveCount(before.Count).And.Equal(before.Select(d => d.AddDays(10)));
    }
}
