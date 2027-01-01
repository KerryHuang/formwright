using System.Collections;
using System.Reflection;
using System.Text;
using DynamicModules.Application;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Acting;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Time;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Mcp;
using DynamicModules.Persistence.Repositories.Dynamic;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PostgresSetup = DynamicModules.Persistence.Postgres.DependencyInjection;
using SqliteSetup = DynamicModules.Persistence.DependencyInjection;

namespace DynamicModules.ApplicationTests.Common;

/// <summary>
/// 同一個 scope 連送多個請求時（<see cref="SequentialWriter"/>：匯入、Demo 產生器），每個帶狀態的服務都要表態：
/// 每個請求歸零（實作並登記 <see cref="IPerRequestState"/>），或列在 <see cref="Shared"/> 並寫明整批共用為什麼是對的（im1 C-01）。
/// 新增帶狀態的 scoped 服務時這裡會失敗，就是提醒要選一邊。
/// </summary>
public class PerRequestStateTests : DesignerTestBase
{
    private const string Definition = "定義快取：逐筆寫記錄不會改到定義", Paired = "成對進出（using），離開就還原",
        ByGeneration = "比對寫入日誌的 Generation，歸零日誌就換代", OwnRun = "每次執行開頭自己清空",
        WholeBatch = "屬於整批的最外層請求", DesignOnly = "只有設計、升級或維運請求用，不是寫記錄的請求", McpOnly = "MCP 每次呼叫一個 scope，不經連續寫入";

    private static readonly Dictionary<string, string> Shared = new()
    {
        ["AfterCommitActions"] = WholeBatch + "：提交後才執行，整批一次提交",
        ["AuditContext"] = WholeBatch + "：稽核只由最外層寫一列",
        ["OperationContext"] = WholeBatch + "：冪等鍵與操作識別碼",
        ["WriteAcknowledgement"] = WholeBatch + "：使用者確認過的警告，與跨列收集的警告",
        ["ModuleRepository"] = "定義快取：綁交易與定義版次，定義一改就整個丟掉；共用的使用者 id 成對進出（using）",
        ["PolicyReader"] = "政策快取：寫記錄不會改政策，改政策的請求自己 Invalidate",
        ["WorkCalendarLoader"] = "日曆快取：改日曆的請求自己 Invalidate",
        ["DynamicAccessGuard"] = "共用主檔名單與群組成員：寫記錄不會改到，成員以群組為鍵、不綁使用者",
        ["RollupSourceMasks"] = "定義與權限輸入：寫記錄不會改到，權限以（模組, 使用者）為鍵",
        ["PlanReadMask"] = "定義與權限：以（計畫, 使用者）為鍵",
        ["FieldLocks"] = Definition, ["LookupReader"] = Definition, ["SubLineAutoFill"] = Definition, ["ReferenceLockStage"] = Definition,
        ["IntegrationEventGate"] = Definition, ["IntegrationConversionGate"] = Definition, ["PlanAvailability"] = Definition, ["PlanCatalog"] = Definition,
        ["ApprovalNotifier"] = Definition, ["TraceGraph"] = Definition, ["CatchUpPlanner"] = Definition,
        ["StructureCatalog"] = Definition + "，而且比對應用程式清單的實例",
        ["ReferenceProviderRegistry"] = "建構時固定的清單", ["DepartmentReferenceProvider"] = "建構時固定的名稱", ["WorkScheduleReferenceProvider"] = "建構時固定的名稱",
        // 交易與寫入鎖要留到整批結束：整批是同一個交易，鎖跟著交易放開；交易管理本身不存狀態，交易與閘門的許可在最外層手上
        ["DynamicDbContext"] = "整批同一個交易與連線，每步由執行器清掉追蹤的實體；存檔閘門每次 SaveChanges 結束就放開，定義版次只增不減（改過定義就讓快取失效）",
        ["SequentialWriter"] = "執行器自己的包裝，沒有請求的資料",
        ["RecordHistoryWriter"] = "歷程時間：同一批用同一個時間，換了模擬時間會重取",
        ["TaskRuleHealthGate"] = "在途失敗的序號：每次載入規則健康狀況都先覆寫",
        ["WriteResponseRefresh"] = "以請求物件為鍵，處理完或失敗就移除",
        ["SystemIdentity"] = Paired, ["HistoryCause"] = Paired + "；匯入的來由本來就要整批有效", ["AmendmentHistoryScope"] = Paired,
        ["AutoTransitionGrant"] = Paired, ["ScheduledRun"] = Paired, ["TraceTotalRecompute"] = Paired + "（重算批次）", ["TemplatePartnerScan"] = Paired,
        ["PeriodLockIndex"] = ByGeneration, ["PeriodLockWriteContext"] = ByGeneration, ["ConversionLineFilter"] = ByGeneration,
        ["TraceTotalInputs"] = ByGeneration, ["TraceTotalSnapshot"] = ByGeneration,
        ["EffectApplier"] = OwnRun + "（每個事件、每次讀取前）", ["EventValidator"] = OwnRun, ["ApprovalNotifyAudience"] = OwnRun, ["UpgradeFieldMoves"] = OwnRun,
        ["AnnotationChangeContext"] = DesignOnly, ["IntegrationReconciler"] = DesignOnly, ["RetiredFieldGuard"] = DesignOnly, ["PlanInstaller"] = DesignOnly,
        ["OpsMonitorReader"] = DesignOnly,
        ["McpConfirmationScope"] = McpOnly, ["McpWriteScope"] = McpOnly, ["McpAiVisibility"] = McpOnly, ["McpToolInvoker"] = McpOnly,
    };

    /// <summary>放在唯讀欄位也不算狀態的型別；本身不能有改得了的欄位（下面一併檢查）。</summary>
    private static readonly Dictionary<Type, string> Fixed = new()
    {
        [typeof(McpToolDescriptor)] = "每個 MCP 工具各指向靜態目錄 McpToolCatalog 的一筆說明",
    };

    /// <summary>用工廠登記、但不是轉交給另一個已登記實例的服務：包裝器自己沒有狀態，被包的實作另外列在這裡。</summary>
    private static readonly Dictionary<string, string> Wrapped = new()
    {
        ["IPermissionRepository"] = "ChannelPermissionRepository 包著 PermissionRepository，兩者都沒有可變狀態",
        ["ICurrentUser"] = "ActingCurrentUser 包著主機的目前使用者，每次讀取都現查",
    };

    /// <summary>正式主機的註冊：兩種資料庫各一份（DbContext、交易、鎖都在裡面），加上 Program.cs 之後疊上去的包裝。</summary>
    private static IEnumerable<IServiceCollection> Production()
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:Dynamic"] = "Data Source=:memory:" }).Build();
        foreach (var addDatabase in new Func<IServiceCollection, IConfiguration, IServiceCollection>[]
            { SqliteSetup.AddSqliteDatabase, PostgresSetup.AddPostgresDatabase })
        {
            var services = new ServiceCollection();
            services.AddApplication();
            addDatabase(services, settings);
            services.AddScoped<ICurrentUser, HostUser>();
            services.AddSingleton<IBusinessTime, HostTime>();
            services.AddChannelPermissionMasking();
            services.AddActingOverrides();
            yield return services;
        }
    }

    [Fact]
    public void Every_stateful_service_is_reset_per_request_or_listed_with_a_reason()
    {
        var stateful = Production().SelectMany(Stateful).Distinct().ToList();
        stateful.Should().HaveCountGreaterThan(50, "掃不到就是掃描壞了");

        var reset = stateful.Where(t => typeof(IPerRequestState).IsAssignableFrom(t)).Select(t => t.Name).ToList();
        string.Join("、", stateful.Select(t => t.Name).Except(reset).Except(Shared.Keys)).Should().BeEmpty("帶狀態的服務要實作 IPerRequestState，或列進 Shared 寫明理由");
        string.Join("、", Shared.Keys.Except(stateful.Select(t => t.Name))).Should().BeEmpty("已經沒有狀態或改名的要從名單拿掉");
        Shared.Keys.Intersect(reset).Should().BeEmpty("兩邊只能選一邊");
        Shared.Values.Concat(Fixed.Values).Should().OnlyContain(reason => reason.Length > 0);
        Fixed.Keys.Where(t => Fields(t).Any(f => !f.IsInitOnly)).Should().BeEmpty("固定資料不能有改得了的欄位");
    }

    /// <summary>實作了介面卻忘了登記，執行器就歸零不到它；登記的要是這個 scope 用的那一個實例。</summary>
    [Fact]
    public void Every_implementation_is_registered_as_the_instance_of_the_scope()
    {
        using var scope = NewScope();
        var registered = scope.ServiceProvider.GetServices<IPerRequestState>().ToList();
        var declared = new[] { typeof(IPerRequestState).Assembly, typeof(SqliteSetup).Assembly, typeof(PostgresSetup).Assembly }.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IPerRequestState).IsAssignableFrom(t)).ToList();

        registered.Select(s => s.GetType()).Should().BeEquivalentTo(declared);
        foreach (var descriptor in Production().SelectMany(s => s).Where(d => d.ImplementationType is { } t && declared.Contains(t)))
            registered.Should().Contain(s => ReferenceEquals(s, scope.ServiceProvider.GetRequiredService(descriptor.ServiceType)), descriptor.ServiceType.Name);
    }

    /// <summary>上面的掃描看不到工廠委派登記的實作型別；它們只能轉交給另外用型別登記的那一個實例，才一樣掃得到、也歸零得到。</summary>
    [Fact]
    public void Services_registered_by_a_factory_only_forward_to_the_scanned_instance()
    {
        using var scope = NewScope();
        foreach (var services in Production())
        {
            ByFactory(services).Should().NotBeEmpty();
            NotForwarded(services, scope.ServiceProvider, skip: Wrapped.Keys).Should().BeEmpty("工廠另建一個實例時，執行器歸零的就不是大家在用的那一個");
            Wrapped.Keys.Except(ByFactory(services).Select(t => t.Name)).Should().BeEmpty("已經不用工廠登記的要從名單拿掉");
        }
        new[] { typeof(ChannelPermissionRepository), typeof(PermissionRepository), typeof(ActingCurrentUser) }.Where(IsStateful).Should().BeEmpty("包裝器與被包的實作不能有狀態");
    }

    // ---- 反例：守衛真的抓得到 ----

    [Fact]
    public void Guard_reports_state_that_only_the_production_database_setup_registers()
    {
        foreach (var services in Production()) Stateful(services).Should().Contain(typeof(DynamicDbContext));
    }

    [Theory]
    [InlineData(typeof(HoldsObject), true)]
    [InlineData(typeof(HoldsLazy), true)]
    [InlineData(typeof(HoldsBuilder), true)]
    [InlineData(typeof(HoldsSet), true)]
    [InlineData(typeof(HoldsOwnCopy), true)]
    [InlineData(typeof(HoldsMutable), true)]
    [InlineData(typeof(HoldsNothing), false)]
    public void Guard_reports_mutable_objects_kept_in_read_only_fields(Type type, bool reported)
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.AddScoped(type);
        Stateful(services).Contains(type).Should().Be(reported);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Guard_reports_a_factory_that_builds_its_own_instance(bool forwards)
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.AddScoped<ICounter>(sp => forwards ? sp.GetRequiredService<Counter>() : new Counter());
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        NotForwarded(services, scope.ServiceProvider, []).Should().Equal(forwards ? [] : new[] { nameof(ICounter) });
    }

    private interface ICounter;
    private sealed class Counter : ICounter { public int Count { get; set; } }
    private sealed class HoldsObject { private readonly Counter _seen = new(); public int Seen => _seen.Count; }
    private sealed class HoldsLazy { private readonly Lazy<Counter> _seen = new(() => new Counter()); public int Seen => _seen.Value.Count; }
    private sealed class HoldsBuilder { private readonly StringBuilder _text = new(); public string Text => _text.ToString(); }
    private sealed class HoldsSet { private readonly HashSet<long> _ids = []; public int Ids => _ids.Count; }
    /// <summary>型別有登記，但這一份是自己建的，不是注入的那一個。</summary>
    private sealed class HoldsOwnCopy { private readonly Counter _counter; public HoldsOwnCopy() => _counter = new Counter(); public int Seen => _counter.Count; }
    private sealed class HoldsMutable { public int Seen { get; set; } }
    private sealed class HoldsNothing(Counter counter)
    {
        private readonly Counter _injected = counter;
        private readonly string _name = "x";
        private readonly int? _limit = 3;
        public string Show() => $"{_injected.Count}{_name}{_limit}";
    }

    private sealed class HostUser : ICurrentUser { public string UserId => "admin"; }
    private sealed class HostTime : IBusinessTime { public DateTime Now => default; public DateOnly Today => default; }

    private static bool Ours(Type type) => type.Namespace?.StartsWith("DynamicModules", StringComparison.Ordinal) == true;

    private static List<Type> Stateful(IServiceCollection services) =>
        [.. services.Where(d => d.Lifetime != ServiceLifetime.Singleton).Select(d => d.ImplementationType).OfType<Type>().Distinct().Where(IsStateful)];

    private static List<Type> ByFactory(IServiceCollection services) =>
        [.. services.Where(d => d.Lifetime != ServiceLifetime.Singleton && d.ImplementationFactory is not null && Ours(d.ServiceType)).Select(d => d.ServiceType).Distinct()];

    /// <summary>工廠登記的服務裡，拿到的不是同一個 scope 內某個型別登記的那一個實例的。</summary>
    private static List<string> NotForwarded(IServiceCollection services, IServiceProvider scope, IReadOnlyCollection<string> skip) =>
        [.. ByFactory(services).Where(type => !skip.Contains(type.Name)).Where(type =>
        {
            var given = scope.GetServices(type).ToList();
            return given.Count == 0 || given.Any(s => !services.Where(d => d.ImplementationType == s!.GetType())
                .Any(d => scope.GetServices(d.ServiceType).Any(known => ReferenceEquals(known, s))));
        }).Select(type => type.Name)];

    private static bool IsStateful(Type type)
    {
        var injected = type.GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
            .SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).ToHashSet();
        return Fields(type).Any(f => HoldsState(f, injected));
    }

    private static IEnumerable<FieldInfo> Fields(Type type)
    {
        for (var t = type; t is not null && Ours(t); t = t.BaseType)
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) yield return f;
    }

    /// <summary>
    /// 寧可多報、由名單表態：可以改的欄位都算；唯讀欄位只有三種不算——值本身改不了（數字、文字、列舉、日期）、列在 <see cref="Fixed"/>，或型別就是建構式收進來的服務。
    /// 主建構子捕捉的參數（編譯成 <c>&lt;名稱&gt;P</c>）也是收進來的服務。
    /// </summary>
    private static bool HoldsState(FieldInfo f, IReadOnlySet<Type> injected) =>
        !(f.Name.StartsWith('<') && f.Name.EndsWith(">P"))
        && (!f.IsInitOnly || !IsValue(Nullable.GetUnderlyingType(f.FieldType) ?? f.FieldType) && !Fixed.ContainsKey(f.FieldType) && (!injected.Contains(f.FieldType) || typeof(IEnumerable).IsAssignableFrom(f.FieldType)));

    private static bool IsValue(Type t) => t.IsPrimitive || t.IsEnum || t == typeof(string) || t == typeof(decimal) || t == typeof(DateTime) || t == typeof(DateOnly) || t == typeof(TimeSpan) || t == typeof(Guid);
}
