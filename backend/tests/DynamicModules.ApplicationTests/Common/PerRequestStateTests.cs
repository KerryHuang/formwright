using System.Collections;
using System.Reflection;
using DynamicModules.Application;
using DynamicModules.Application.Common;
using DynamicModules.ApplicationTests.Dynamic;
using DynamicModules.ApplicationTests.Persistence;
using DynamicModules.Persistence;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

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
        ["ReferenceProviderRegistry"] = "建構時固定的清單",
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

    private static ServiceCollection Registered()
    {
        var services = new ServiceCollection();
        services.AddApplication();
        services.AddPersistenceRepositories();
        TestDb.AddProviderServices(services);
        return services;
    }

    [Fact]
    public void Every_stateful_service_is_reset_per_request_or_listed_with_a_reason()
    {
        var stateful = Registered().Where(d => d.Lifetime != ServiceLifetime.Singleton).Select(d => d.ImplementationType).OfType<Type>().Distinct()
            .Where(t => Fields(t).Any(HoldsState)).ToList();
        stateful.Should().HaveCountGreaterThan(50, "掃不到就是掃描壞了");

        var reset = stateful.Where(t => typeof(IPerRequestState).IsAssignableFrom(t)).Select(t => t.Name).ToList();
        stateful.Select(t => t.Name).Except(reset).Except(Shared.Keys).Should().BeEmpty("帶狀態的服務要實作 IPerRequestState，或列進 Shared 寫明理由");
        Shared.Keys.Except(stateful.Select(t => t.Name)).Should().BeEmpty("已經沒有狀態或改名的要從名單拿掉");
        Shared.Keys.Intersect(reset).Should().BeEmpty("兩邊只能選一邊");
        Shared.Values.Should().OnlyContain(reason => reason.Length > 0);
    }

    /// <summary>實作了介面卻忘了登記，執行器就歸零不到它；登記的要是這個 scope 用的那一個實例。</summary>
    [Fact]
    public void Every_implementation_is_registered_as_the_instance_of_the_scope()
    {
        using var scope = NewScope();
        var registered = scope.ServiceProvider.GetServices<IPerRequestState>().ToList();
        var declared = new[] { typeof(IPerRequestState).Assembly, typeof(global::DynamicModules.Persistence.DependencyInjection).Assembly }.SelectMany(a => a.GetTypes())
            .Where(t => t is { IsClass: true, IsAbstract: false } && typeof(IPerRequestState).IsAssignableFrom(t)).ToList();

        registered.Select(s => s.GetType()).Should().BeEquivalentTo(declared);
        foreach (var descriptor in Registered().Where(d => d.ImplementationType is { } t && declared.Contains(t)))
            registered.Should().Contain(s => ReferenceEquals(s, scope.ServiceProvider.GetRequiredService(descriptor.ServiceType)), descriptor.ServiceType.Name);
    }

    /// <summary>上面的掃描看不到工廠委派登記的實作型別；它們只能轉交給另外用型別登記的服務，才一樣掃得到。</summary>
    [Fact]
    public void Services_registered_by_a_factory_only_forward_to_a_scanned_one()
    {
        using var scope = NewScope();
        var services = Registered();
        var scanned = services.Select(d => d.ImplementationType).OfType<Type>().ToHashSet();
        var byFactory = services.Where(d => d.Lifetime != ServiceLifetime.Singleton && d.ImplementationFactory is not null && d.ServiceType.Namespace!.StartsWith("DynamicModules", StringComparison.Ordinal))
            .Select(d => d.ServiceType).Distinct().ToList();

        byFactory.Should().NotBeEmpty();
        foreach (var type in byFactory)
            scope.ServiceProvider.GetServices(type).Select(s => s!.GetType()).Except(scanned).Should().BeEmpty(type.Name);
    }

    private static IEnumerable<FieldInfo> Fields(Type type)
    {
        for (var t = type; t?.Namespace?.StartsWith("DynamicModules", StringComparison.Ordinal) == true; t = t.BaseType)
            foreach (var f in t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)) yield return f;
    }

    /// <summary>可以改的欄位，或內容可以改的集合。主建構子捕捉的參數（編譯成 <c>&lt;名稱&gt;P</c>）是注入的服務，不算。</summary>
    private static bool HoldsState(FieldInfo f) =>
        !(f.Name.StartsWith('<') && f.Name.EndsWith(">P"))
        && (!f.IsInitOnly || f.FieldType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(f.FieldType));
}
