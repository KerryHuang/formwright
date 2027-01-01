using System.Reflection;
using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Common.Visibility;
using DynamicModules.Application.Dynamic.McpService.Tools;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Repositories.Dynamic;
using MediatR;

namespace DynamicModules.ApplicationTests.Visibility;

/// <summary>
/// 讀取入口沿建構子展開，走不走得到記錄 repository（vg1 設計 §6 VG-A1）。介面取組件內的全部實作；
/// 到關卡、安全邊界、MediatR 轉送就停（被送的請求自己也是入口）。
/// </summary>
internal sealed class RecordReach(IEnumerable<Assembly> assemblies)
{
    private readonly List<Type> _types = assemblies.SelectMany(a => a.GetTypes())
        .Where(t => t is { IsClass: true, IsAbstract: false } && !typeof(Delegate).IsAssignableFrom(t)).ToList();

    /// <summary>
    /// 走到就停的型別 → 理由。安全邊界另由測試檢查公開成員不回傳記錄；關卡與守衛以外的只能是狹義的計算（回數字、id、能不能），
    /// 組文字、組回應、寫錯誤訊息的方法要放在別的型別，走得到它們的入口才會被檢查。
    /// </summary>
    public static readonly IReadOnlyDictionary<Type, string> Boundaries = new Dictionary<Type, string>
    {
        [typeof(IRecordGate)] = "讀者關卡本身",
        [typeof(IDynamicAccessGuard)] = "權限守衛：內部查記錄在不在範圍內，對外只回權限與能不能改",
        [typeof(ScaleFromResolver)] = "金額位數：以系統身分讀來源，只回位數與來源記錄的 id；訊息在 ScaleFromCheck、回應在 AmountScaleResponses",
        [typeof(LookupCandidates)] = "查表候選與啟用判斷：只回 id 集合或能不能選；錯誤訊息在 LookupCandidateCheck",
        [typeof(ISender)] = "轉送的請求自己也是入口",
        [typeof(IMediator)] = "轉送的請求自己也是入口",
    };

    /// <summary>可以持有服務定位器的型別 → 理由；不在這裡的，讀取入口走到就失敗。</summary>
    public static readonly IReadOnlyDictionary<string, string> ServiceLocators = new Dictionary<string, string>
    {
        ["IntegrationReconciler"] = "依宣告找整合的探測器，只判斷整合有沒有在運作",
        ["BackupLocator"] = "依設定挑備份位置的儲存實作，不碰記錄",
        ["LocaleRegistry"] = "語系定義的快取，開自己的 scope 讀語系表",
        ["CachedSystemPolicy"] = "系統政策的快取，開自己的 scope 讀設定表",
        ["AuditLog"] = "失敗時另開 scope 寫稽核列",
        ["HealthCheckEngine"] = "執行系統健康檢查，只回檢查結果",
        ["DirectAlertQueue"] = "系統告警信的寄送佇列",
        ["DataFeedRunner"] = "執行資料饋送的寫入；讀取端只用它判斷有沒有在跑",
        ["RequestBackupHandler"] = "依設定挑備份儲存實作並排入備份",
        ["GetBackupsHandler"] = "依設定挑備份儲存實作，回備份檔資訊",
        ["SweepAttachmentsHandler"] = "清掃孤兒附件前取得和備份互斥的鎖，鎖自己開 scope 續住；讀記錄走建構子注入，另列在待遷移清單",
        ["AutoTransitionExecutor"] = "延後取得寫入 handler，避免循環相依；只在寫入路徑執行",
        ["RestoreDeletedBatchHandler"] = "還原與每筆接回參照各用自己的 scope 與交易送出寫入指令；讀取走建構子注入的 RecordGate",
        ["CreateRecordHandler"] = "執行計畫會回頭呼叫它建單，延後取得計畫執行器避免循環相依；只在新增執行紀錄時取用",
    };

    /// <summary>讀取入口：請求不是交易型的 handler、MCP 工具。Controller 在另一個組件，由原始碼檢查（只注入轉送器）。</summary>
    public IEnumerable<Type> Entries() => _types.Where(t =>
        t.GetInterfaces().Any(i => i.IsGenericType && i.GetGenericTypeDefinition() == typeof(IRequestHandler<,>)
            && !typeof(ITransactionalRequest).IsAssignableFrom(i.GetGenericArguments()[0]))
        || typeof(IMcpTool).IsAssignableFrom(t));

    /// <summary>
    /// 從 <paramref name="entry"/> 走完整張圖的結果。兩種分開收集：Repository 是走到記錄 repository 的第一條路徑（走不到是 null），
    /// Locators 是每一個清單外的服務定位器。待遷移清單只豁免前者，免得已在清單上的入口多注入一個定位器時看不出來。
    /// </summary>
    public (string? Repository, IReadOnlyList<string> Locators) From(Type entry)
    {
        string? repository = null;
        var locators = new List<string>();
        var seen = new HashSet<Type> { entry };
        var queue = new Queue<(Type Type, string Path)>();
        queue.Enqueue((entry, entry.Name));
        while (queue.TryDequeue(out var at))
            foreach (var p in at.Type.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance).SelectMany(c => c.GetParameters()))
            {
                var type = Unwrap(p.ParameterType);
                if (Boundaries.ContainsKey(type)) continue;
                if (type == typeof(IRecordRepository))
                {
                    repository ??= $"{at.Path} → IRecordRepository";
                    continue;
                }
                if (type == typeof(IServiceProvider) || type.Name == "IServiceScopeFactory")
                {
                    if (!ServiceLocators.ContainsKey(at.Type.Name)) locators.Add($"{at.Path} → {type.Name}");
                    continue;
                }
                foreach (var next in Implementations(type).Where(seen.Add)) queue.Enqueue((next, $"{at.Path} → {next.Name}"));
            }
        return (repository, locators);
    }

    private static Type Unwrap(Type t) =>
        t.IsGenericType && t.GetGenericTypeDefinition() is var g && (g == typeof(IEnumerable<>) || g == typeof(Lazy<>) || g == typeof(Func<>))
            ? Unwrap(t.GetGenericArguments()[0]) : t;

    private IEnumerable<Type> Implementations(Type t) =>
        t is { IsInterface: true } or { IsAbstract: true } ? _types.Where(x => !x.IsGenericTypeDefinition && t.IsAssignableFrom(x))
        : _types.Contains(t) ? [t] : [];
}
