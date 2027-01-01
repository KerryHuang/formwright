using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.Authorization;
using DynamicModules.Domain.Data;
using DynamicModules.Persistence.Postgres;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace DynamicModules.ApplicationTests.Dynamic.PermissionAxes;

/// <summary>
/// 授權寫入邊界的清單測試（權限軸設計 §7.4 清單測試 1–9，PAX-23）。原始碼掃描照 <see cref="NoBusinessWordsTests"/> 的寫法讀
/// <c>backend/src/**/*.cs</c>（排除 bin、obj），掃描器在 <see cref="AuthorizationWriteScanner"/>；反射用正式組件，模型掃描用
/// <see cref="DynamicDbContext"/> 在 SQLite 與 PostgreSQL 兩個 provider 下的模型。
/// 清單依 2026-11-20 的掃描結果登記；新增項目要改這裡的清單，並在該項後面寫一行理由。
/// </summary>
public class AuthorizationWriteInventoryTests
{
    // ── 登記清單 ──────────────────────────────────────────────────────────────

    private const string App = "DynamicModules.Application/";
    private const string Repo = "DynamicModules.Persistence/Repositories/Dynamic/";
    private const string Seed = "DynamicModules.Persistence/Seed/";

    /// <summary>清單測試 1：宣告 IPermissionAdminRequest 的正式請求（§7.2 表中「再加」與「新」的 13 列，加上套件更新設計 §12 的套用升級、s3b 期間鎖定組定義三個）。</summary>
    private static readonly string[] PermissionAdminRequests =
    [
        "SaveModulePermissionsRequest",          // 模組權限存檔：授權修改本身
        "StartDemoDataRequest",                  // 產生 Demo 資料：等於批次授權（M4）
        "GenerateDemoDataRequest",               // 背景的 Demo 產生，自己再過一次 gate（SuppressFlow 帶不到前台許可）
        "OpenAppRequest", "ReopenAppRequest", "CloseAppRequest", "DeleteAppRequest", // 開關刪應用程式：寫群組權限與欄位可見列
        "SetGroupMembersRequest", "CreateUserRequest", "UpdateUserRequest",          // 成員表
        "DeleteGroupRequest",                    // 刪群組：成員與五種授權列
        "UpdateGroupSystemPrivilegesRequest", "UpdateUserSystemPrivilegesRequest",   // 系統權限代碼列
        "ApplyAppUpgradeRequest",                // 套用升級：新模組、新欄位附帶的群組權限、欄位例外、選項範圍（套件更新設計 §12）
        "PreviewGroupMapRequest", "SetAppGroupMapRequest", // 調整積木包群組對應：預覽會列出目標群組現有的授權，套用寫群組權限、欄位例外、選項範圍（階段 5 設計 §9.3）
        "CreatePeriodLockRequest", "UpdatePeriodLockRequest", "DeletePeriodLockRequest", // 期間鎖定組定義：寫鎖定、解鎖授權（PeriodLockGrant，s3b 設計 §4.7）
        "SetModuleSubjectRequest",               // 資料範圍依據：改了立即改變所有人看得到什麼（HRM 設計 §8.4，U-14）
    ];

    /// <summary>清單測試 2：AuthorizationWriteScope.RunAsync 的呼叫，恰為這四處。</summary>
    private static readonly HashSet<PermitSite> PermitSites =
    [
        new($"{App}Common/Security/PermissionAdminGate.cs", "RunAsync", "Authorized"),            // behavior 與條件式檢查都經 gate（T6）
        new($"{App}Dynamic/AppService/SharedMasters/MasterDesigner.cs", "BindFieldAsync", "Derived"), // 貢獻者區塊新增欄位時複製可見列
        new($"{Repo}DeletionRepository.cs", "RunCleanupAsync", "Cleanup"),                       // 刪模組、刪欄位的清除，結束時驗目標已刪
        new($"{Seed}SeedData.cs", "EnsureSeededAsync", "Seed"),                                 // 啟動種子與升級帶入（PermissionAxesImport）
    ];

    /// <summary>清單測試 3：可以取 Set&lt;守衛型別&gt; 的檔案。</summary>
    private static readonly HashSet<string> GuardSetFiles =
    [
        $"{Repo}PermissionRepository.cs",   // 模組權限、系統權限、成員的讀寫
        $"{Repo}SharedMasterRepository.cs", // 應用程式授權、欄位可見列、動作範圍
        $"{Repo}AccountRepository.cs",      // 帳號的成員與個人權限、刪群組
        $"{Repo}DeletionRepository.cs",     // 刪除清理的兩個批次入口
        $"{Seed}DemoPeople.cs",             // Demo 示範帳號與成員（沿用背景 GenerateDemoDataRequest 的許可）
        $"{Seed}PermissionAxesImport.cs",   // 升級帶入（Seed 許可內）
        $"{Repo}TwoFactorRepository.cs",    // 強制雙因素的群組範圍（UserGroupMapping）只讀：session 判定與存政策時批次清寬限起點（帳號安全設計 §8.7）
        $"{Repo}PeriodLockRepository.cs",   // 期間鎖定組的鎖定、解鎖授權（PeriodLockGrant）讀寫（s3b 設計 §4.2）
    ];

    /// <summary>清單測試 5：四個守衛批次入口與它們該 Demand 的入口值。</summary>
    private static readonly Dictionary<BatchMethod, string> GuardBatchEntries = new()
    {
        [new($"{Repo}PermissionRepository.cs", "ReplaceModuleRowsAsync")] = "ReplaceModuleRows",
        [new($"{Repo}SharedMasterRepository.cs", "ReplaceActionScopesAsync")] = "ReplaceActionScopes",
        [new($"{Repo}DeletionRepository.cs", "PurgeModuleAsync")] = "PurgeModule",
        [new($"{Repo}DeletionRepository.cs", "PurgeFieldsAsync")] = "PurgeFields",
    };

    /// <summary>清單測試 5：其餘非守衛的批次方法（每個呼叫的接收者都要追到 Set&lt;具體的非守衛型別&gt;()）。</summary>
    private static readonly HashSet<BatchMethod> NonGuardBatchMethods =
    [
        new($"{Repo}AlertRepositories.cs", "LockAsync"),              // 告警通道（AlertChannel）搶鎖
        new($"{Repo}BackupRepository.cs", "TryClaimAsync"),         // 備份歷程（BackupRun）領工
        new($"{Repo}BackupRepository.cs", "HeartbeatAsync"),        // 備份心跳與步驟
        new($"{Repo}BackupRepository.cs", "RecordSnapshotAsync"),   // 備份快照完成
        new($"{Repo}BackupRepository.cs", "FinishAsync"),           // 備份結束
        new($"{Repo}BackupRepository.cs", "InterruptStaleAsync"),   // 心跳逾時判定中斷
        new($"{Repo}BackupRepository.cs", "InterruptRestoredAsync"), // 還原前留下的執行中紀錄判成中斷
        new($"{Repo}BackupRepository.cs", "TrimAsync"),             // 備份歷程修剪
        new($"{Repo}BackupRepository.cs", "AdoptLocationAsync"),    // 備份狀態（BackupState）採用新位置
        new($"{Repo}BackupRepository.cs", "AcquireAsync"),          // 維運鎖（OpsLock）取得
        new($"{Repo}BackupRepository.cs", "RenewAsync"),            // 維運鎖續鎖
        new($"{Repo}BackupRepository.cs", "ReleaseAsync"),          // 維運鎖放鎖
        new($"{Repo}LocalePackRepository.cs", "DeleteForLocaleAsync"), // 語系覆寫層與預覽（LocalePack／LocalePackPreview）移除語系時清除
        new($"{Repo}LocalePackRepository.cs", "PrunePreviewsAsync"),  // 語系包預覽暫存逾期與超量清除
        new($"{Repo}AlertRepositories.cs", "RecordSuccessAsync"),     // 告警通道送出成功的狀態
        new($"{Repo}AlertRepositories.cs", "RecordFailureAsync"),     // 告警通道送出失敗的狀態
        new($"{Repo}AlertRepositories.cs", "TryClaimAsync"),          // 告警外送佇列（AlertOutbox）認領
        new($"{Repo}AlertRepositories.cs", "DigestPendingAsync"),     // 告警外送佇列併成摘要
        new($"{Repo}AlertRepositories.cs", "AttachToDigestAsync"),    // 告警外送佇列掛到摘要
        new($"{Repo}AlertRepositories.cs", "TryCompleteAsync"),       // 告警外送佇列完成
        new($"{Repo}AlertRepositories.cs", "MarkSentDirectAsync"),    // 告警直送標已送
        new($"{Repo}AlertRepositories.cs", "ClaimForDirectAsync"),    // 告警直送認領
        new($"{Repo}AlertRepositories.cs", "ReleaseDirectAsync"),     // 告警直送釋放
        new($"{Repo}AlertRepositories.cs", "SkipPendingAsync"),       // 告警外送佇列略過
        new($"{Repo}AlertRepositories.cs", "PurgeBatchAsync"),        // 告警外送佇列分批清除
        new($"{Repo}AccountMailRepositories.cs", "TryClaimAsync"),    // 帳號信佇列（MailOutbox）條件式領取，ClaimMailRequest 交易內
        new($"{Repo}AccountMailRepositories.cs", "TryCompleteAsync"), // 帳號信佇列記結果（ClaimedBy 相符才寫），Claim／CompleteMailRequest 交易內
        new($"{Repo}AccountMailRepositories.cs", "SkipUnsentAsync"),  // 改 Email、停用時取消還沒寄的帶連結信，呼叫端交易內
        new($"{Repo}AccountMailRepositories.cs", "PurgeBatchAsync"),  // 帳號信佇列終態（MailOutbox）與過期帳號權杖（AccountToken）分批清除，PurgeOpsBatchRequest 交易＋清理稽核
        new($"{Repo}AccountMailRepositories.cs", "PurgeExpiredDevicesBatchAsync"), // 過期的記住裝置（TrustedDevice）分批清除，同上
        new($"{Repo}TwoFactorRepository.cs", "TryClaimAttemptAsync"),  // 帳號層第二步佔名額（AppUser 兩欄原子更新），刻意在請求交易外立即提交（帳號安全設計 §8.3 複審 N5）
        new($"{Repo}TwoFactorRepository.cs", "ClearFailuresAsync"),    // 第二因素成功清帳號層計數與暫停，ConsumeSecondFactor／CompleteTwoFactorLogin 交易內
        new($"{Repo}TwoFactorRepository.cs", "TryAdvanceStepAsync"),   // TOTP 重放的條件式更新（AppUser.TotpLastStep），同上交易內
        new($"{Repo}TwoFactorRepository.cs", "TryUseRecoveryCodeAsync"), // 復原碼只能用一次（UserRecoveryCode.UsedUtc IS NULL），同上交易內
        new($"{Repo}TwoFactorRepository.cs", "DeleteRecoveryCodesAsync"), // 綁定、關閉、重新產生、管理員重設、救援時刪復原碼，呼叫端交易內（救援在啟動時）
        new($"{Repo}TwoFactorRepository.cs", "DeleteTrustedDevicesAsync"), // 同上刪記住的裝置（TrustedDevice，清理用；失效靠換 stamp）
        new($"{Repo}TwoFactorRepository.cs", "TouchTrustedDeviceAsync"), // 憑記住的裝置登入時記最近使用時間（TrustedDevice.LastUsedUtc），TouchTrustedDeviceRequest 交易內
        new($"{Repo}TwoFactorRepository.cs", "AddTrustedDeviceAsync"), // 記住裝置超過每帳號 20 台時刪最舊（TrustedDevice），CompleteTwoFactorLogin 交易內
        new($"{Repo}TwoFactorRepository.cs", "StartGraceAsync"),       // 強制雙因素的寬限起點（AppUser.TwoFactorGraceStartUtc）條件式寫入，SyncTwoFactorGraceRequest 交易內
        new($"{Repo}TwoFactorRepository.cs", "ClearGraceAsync"),       // 離開強制範圍時清寬限起點，同上交易內
        new($"{Repo}TwoFactorRepository.cs", "ClearGraceOutsideAsync"), // 存強制政策時批次清不在範圍內的寬限起點（F40），UpdateSystemPolicy 交易內的政策 hook
        new($"{Repo}ApprovalRepositories.cs", "TryReplaceDraftAsync"), // 簽核流程（ApprovalFlow）草稿樂觀鎖
        new($"{Repo}ApprovalRepositories.cs", "RemoveAsync"),         // 刪簽核流程的版本（ApprovalFlowVersion）
        new($"{Repo}ApprovalRepositories.cs", "TryBumpRowVersionAsync"), // 簽核實例（ApprovalInstance）列版本
        new($"{Repo}ApprovalRepositories.cs", "TryClaimReminderAsync"), // 簽核任務（ApprovalTask）提醒認領
        new($"{Repo}AuditLogRepository.cs", "PurgeBatchAsync"),       // 稽核紀錄（AuditLogEntry）分批清除
        new($"{Repo}OpsCenterSentLogRepository.cs", "PurgeBatchAsync"), // 維運中心送出紀錄（OpsCenterSentLog）分批清除，PurgeOpsBatchRequest 交易＋清理稽核（O3 §12.3）
        new($"{Repo}EffectsRepositories.cs", "PurgeOlderThanAsync"),  // 操作紀錄（OperationRecord）清除
        new($"{Repo}DataFeedRunRepository.cs", "DeleteByAppAsync"),   // 外部資料來源執行狀態（DataFeedRun）刪除應用程式時清除，DeleteAppRequest 交易內（s2ha）
        new($"{Repo}HealthCheckRepository.cs", "TouchProbeAsync"),    // 健康檢查（HealthCheck）探測時間
        new($"{Repo}HealthCheckRepository.cs", "LockAsync"),          // 健康檢查彙整搶鎖
        new($"{Repo}HealthCheckRepository.cs", "UpdateProjectionAsync"), // 健康檢查狀態投影
        new($"{Repo}HealthCheckRepository.cs", "AdvanceNextDueAsync"), // 健康檢查下次時間
        new($"{Repo}HealthCheckRepository.cs", "PurgeResultsBatchAsync"), // 健康檢查結果（HealthCheckResult）分批清除
        new($"{Repo}McpConfirmationRepository.cs", "TryConsumeAsync"), // MCP 確認碼（McpConfirmation）條件式標記已用，交易內與業務寫入同一交易
        new($"{Repo}McpOAuthRepository.cs", "TryUseCodeAsync"),   // 授權碼（McpOAuthCode.UsedUtc IS NULL）只能換一次；ExchangeMcpOAuthCodeRequest 交易內，先驗碼雜湊、client、redirect、PKCE、政策與上限（mcp4 設計 §6.7）
        new($"{Repo}McpOAuthRepository.cs", "TryRotateAsync"),    // refresh 輪替（McpOAuthToken.RotatedUtc IS NULL）只成功一次；RefreshMcpOAuthTokenRequest 交易內，先驗雜湊、授權未撤銷、client 相符、政策（同上）
        new($"{Repo}OpsIncidentRepository.cs", "TryBumpAsync"),       // 維運事件（OpsIncident）計數
        new($"{Repo}OpsIncidentRepository.cs", "TryRegressAsync"),    // 維運事件退回開啟
        new($"{Repo}OpsIncidentRepository.cs", "TryResolveAsync"),    // 維運事件解決
        new($"{Repo}OpsIncidentRepository.cs", "TryAcknowledgeAsync"), // 維運事件確認
        new($"{Repo}OpsIncidentRepository.cs", "MarkNotifiedAsync"),  // 維運事件通知時間
        new($"{Repo}OpsIncidentRepository.cs", "TryClaimRenotifyAsync"), // 維運事件重新通知認領
        new($"{Repo}OpsIncidentRepository.cs", "ExpireBatchAsync"),   // 維運事件逾期
        new($"{Repo}OpsIncidentRepository.cs", "TrimSamplesAsync"),   // 維運事件樣本（OpsIncidentSample）修剪
        new($"{Repo}OpsIncidentRepository.cs", "PurgeResolvedBatchAsync"), // 已解決的維運事件分批清除
        new($"{Repo}OpsIncidentRepository.cs", "PurgeSamplesBatchAsync"), // 維運事件樣本分批清除
        new($"{Repo}RecordRepository.cs", "RemoveFieldIndexAsync"),   // 記錄索引（RecordIndex）
        new($"{Repo}RecordRepository.cs", "ReplaceIndexAsync"),       // 記錄索引重建
        new($"{Repo}RecordRepository.cs", "ReplaceFieldIndexAsync"),  // 單一欄位的記錄索引重建
        new($"{Repo}RecordRepository.cs", "ClearFieldIndexAsync"),    // 單一欄位的記錄索引清除
        new($"{Repo}RecordRepository.cs", "ShiftDateTimeIndexAsync"), // 改營運時區時平移日期時間索引
        new($"{Repo}RecordPurgeRepository.cs", "ClaimAsync"),         // 刪除批次（RecordDeleteBatch）比對列版本後認領，PurgeDeletedBatchRequest 交易內（v3）
        new($"{Repo}RecordPurgeRepository.cs", "DeleteRecordsAsync"), // 永久清除到期批次的記錄與相依列（任務、簽核實例、變更單、事實、歷程、索引），同上交易＋清理稽核
        new($"{Repo}RecordPurgeRepository.cs", "DeleteBatchAsync"),   // 清完刪掉批次列（RecordDeleteBatch），同上交易內
        new($"{Repo}RecordPurgeRepository.cs", "NotificationsAsync"), // 清除時刪相依的通知（Notification），同上交易內
        new($"{Repo}RuleHealthRepository.cs", "BumpFailureAsync"),    // 規則健康（RuleHealth）失敗計數
        new($"{Repo}RuleHealthRepository.cs", "ResetStreakAsync"),    // 規則健康連續失敗歸零
        new($"{Repo}RuleHealthRepository.cs", "PruneFailuresAsync"),  // 規則失敗列（RuleFailure）修剪
        new($"{Repo}RuleHealthRepository.cs", "TryPauseAsync"),       // 規則自動暫停
        new($"{Repo}RuleHealthRepository.cs", "AddSkippedAsync"),     // 暫停中略過次數
        new($"{Repo}RuleHealthRepository.cs", "TryResumeAsync"),      // 規則恢復
        new($"{Repo}RuleHealthRepository.cs", "DeleteAsync"),         // 刪規則時的健康與失敗列
        new($"{Repo}RuleHealthRepository.cs", "PurgeFailuresBatchAsync"), // 規則失敗列分批清除
        new($"{Repo}ScheduledJobRepository.cs", "TryAcquireAsync"),   // 排程工作（ScheduledJob）租約
        new($"{Repo}ScheduledJobRepository.cs", "HoldsLeaseAsync"),   // 排程工作租約確認
        new($"{Repo}ScheduledJobRepository.cs", "RenewAsync"),        // 排程工作租約續約
        new($"{Repo}ScheduledJobRepository.cs", "FinishAsync"),       // 排程工作完成
        new($"{Repo}TaskRepositories.cs", "TryClaimVersionAsync"),    // 任務（TaskItem）版本認領
        new($"{Repo}TaskRepositories.cs", "TryMarkDueSoonNotifiedAsync"), // 任務即將到期通知
        new($"{Repo}TaskRepositories.cs", "TryMarkOverdueNotifiedAsync"), // 任務逾期通知
        new($"{Repo}TaskRepositories.cs", "LockAsync"),               // 任務規則（TaskRule）搶鎖
        new($"{Repo}TaskRepositories.cs", "MarkAllReadAsync"),        // 通知（Notification）全部已讀
        new($"{Repo}TaskRepositories.cs", "PurgeOlderThanAsync"),     // 通知清除
        new($"{Repo}TaskRepositories.cs", "RemoveBySourceAsync"),     // 依來源刪通知
        new($"{Repo}TaskRepositories.cs", "MarkReadBySourceAsync"),   // 簽核結束收回待簽通知：依來源標已讀（#193）
        new($"{Repo}TaskRepositories.cs", "MarkReadByIdsAsync"),      // AI 標記指定的通知已讀：只改自己的、只改已讀時間（#82）
        new($"{Seed}SeedData.cs", "EnsureSeededAsync"),               // 匿名記錄與個人檢視的 OwnerUserId 改歸 admin（Record、ListView）
    ];

    /// <summary>清單測試 6：用原生 SQL（EF 的 ExecuteSql／FromSql／SqlQuery、Dapper、CreateCommand…）的檔案；逐檔確認不寫守衛表。</summary>
    private static readonly HashSet<string> RawSqlFiles =
    [
        "DynamicModules.Domain/Data/DefinitionWriteInterceptor.cs",         // 只讀命令文字判斷有沒有寫到模組定義表（#264 快取失效），不執行也不改寫 SQL
        "DynamicModules.Persistence/Dynamic/Query/DynamicQueryBuilder.cs",  // 記錄清單查詢（Record、RecordIndex、FieldOption、簽核狀態），只讀
        "DynamicModules.Persistence/Dynamic/Query/ReportQueryBuilder.cs",   // 報表聚合查詢（Record、RecordIndex），只讀
        "DynamicModules.Persistence/Dynamic/Query/ReportSqlSnapshot.cs",    // 報表讀取快照的探測查詢（SQLite），只讀
        "DynamicModules.Persistence/Repositories/Dynamic/RecordRepository.cs", // 以 Dapper 執行記錄清單查詢，只讀
        "DynamicModules.Persistence/Repositories/Dynamic/RecordScopeQuery.cs", // 明細列的上層鍵轉成 Id（RecordIndex），讓上層條件走主鍵，只讀（vg1 U3）
        "DynamicModules.Persistence/Repositories/Dynamic/RecordPurgeRepository.cs", // 以 Dapper 找早已移除的明細列（Record），只讀；刪除走 EF（v3）
        "DynamicModules.Persistence/Repositories/Dynamic/ReportQueryRepository.cs", // 以 Dapper 執行報表聚合，只讀
        "DynamicModules.Persistence/Repositories/Dynamic/PlanRepository.cs", // 計畫來源的加總與索引核對（Record、RecordIndex），只讀
        "DynamicModules.Persistence/SqliteDatabaseHealthProbe.cs",          // PRAGMA quick_check／foreign_key_check
        "DynamicModules.Persistence/SqliteDatabaseBackup.cs",              // 備份：VACUUM INTO、讀備份檔的 PRAGMA quick_check 與 migration 歷程（只寫備份檔）
        "DynamicModules.Persistence/SqliteMmapInterceptor.cs",              // PRAGMA mmap_size
        "DynamicModules.Persistence/DatabaseStartupTuning.cs",              // PRAGMA journal_mode = wal（啟動時，#20）
        "DynamicModules.Persistence.Postgres/PostgresPeriodLockRowLocks.cs", // 期間鎖定組（PeriodLockGroup）的 FOR SHARE／FOR UPDATE 列鎖，只鎖不寫（s3b 設計 D-06）
        "DynamicModules.Persistence.Postgres/PostgresDatabaseBackup.cs",    // 備份：pg_database_size、server_version_num（只讀；快照由外部的 pg_dump 做）
        "DynamicModules.Persistence.Postgres/PostgresReportSqlSnapshot.cs", // SET TRANSACTION READ ONLY 與 statement_timeout
        "DynamicModules.Persistence.Postgres/PostgresStartupLock.cs",       // pg_advisory_lock／unlock（啟動鎖）
        "DynamicModules.Persistence.Postgres/PostgresWriteLockInterceptor.cs", // pg_advisory_xact_lock（全庫寫入鎖）
        "DynamicModules.WebAPI/Setup/SetupChecks.cs",                       // 設定精靈：讀 migration 歷程表筆數判斷是否已有資料（只讀，不碰守衛表）
    ];

    /// <summary>清單測試 8：WebAPI 可以引用 DbContext 的檔案（且不得出現守衛型別）。</summary>
    private static readonly HashSet<string> WebApiDbFiles =
    [
        "DynamicModules.WebAPI/Program.cs",                    // 組 DI、啟動 migrate 與種子
        "DynamicModules.WebAPI/Security/AdminBootstrap.cs",    // 首次啟動建立 admin 帳號
        "DynamicModules.WebAPI/Setup/UpgradeGuard.cs",         // 容器升級判斷：只讀已套用與待套用的 migration 清單
    ];

    /// <summary>不是 EF 的 Set&lt;X&gt;：ASP.NET 的 HttpContext.Features.Set（上傳大小限制）。</summary>
    private static readonly HashSet<(string, string)> NonEfSetCalls =
    [
        ("DynamicModules.WebAPI/Controllers/v3/Dynamic/UploadGuard.cs", "IFormFeature"),
    ];

    // ── 原始碼與模型 ──────────────────────────────────────────────────────────

    internal static string SrcRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "DynamicModules.Application"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("找不到 backend"), "src");
    }

    internal static List<ScanSource> Sources()
    {
        var src = SrcRoot();
        return Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(src, f).Replace('\\', '/'))
            .Where(p => !p.Split('/').Any(part => part is "bin" or "obj"))
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new ScanSource(p, File.ReadAllText(Path.Combine(src, p))))
            .ToList();
    }

    internal static IModel SqliteModel()
    {
        using var db = new DynamicDbContext(new DbContextOptionsBuilder<DynamicDbContext>().UseSqlite("DataSource=:memory:").Options);
        return db.Model;
    }

    internal static IModel PostgresModel()
    {
        var options = (DbContextOptions<DynamicDbContext>)PostgresDatabase.Configure(new DbContextOptionsBuilder<DynamicDbContext>(),
            "Host=localhost;Database=unused", new PostgresWriteSettings(PostgresWriteSettings.DefaultLockTimeoutSeconds)).Options;
        using var db = new DynamicDbContext(options);
        return db.Model;
    }

    private static bool IsGuardEntity(IReadOnlyEntityType e) => e.GetTableName() is { } t && AuthorizationTables.Guarded.Contains(t);

    /// <summary>守衛實體的 CLR 名稱，加上只被守衛實體繼承的基底型別（例如 ProgramPrivilege）。</summary>
    internal static HashSet<string> GuardTypeNames(IModel model)
    {
        var entities = model.GetEntityTypes().ToList();
        var names = entities.Where(IsGuardEntity).Select(e => e.ClrType.Name).ToHashSet();
        var bases = entities.Where(IsGuardEntity).SelectMany(e => Bases(e.ClrType)).Distinct()
            .Where(b => entities.Where(e => b.IsAssignableFrom(e.ClrType)).All(IsGuardEntity));
        names.UnionWith(bases.Select(b => b.Name));
        return names;
    }

    private static IEnumerable<Type> Bases(Type t)
    {
        for (var b = t.BaseType; b is not null && b != typeof(object); b = b.BaseType) yield return b;
    }

    internal static ScanRegistry Registry(IModel model) => new()
    {
        GuardTypes = GuardTypeNames(model),
        EntityTypes = model.GetEntityTypes().Select(e => e.ClrType.Name).ToHashSet(),
        NonEfSetCalls = NonEfSetCalls,
        PermitSites = PermitSites,
        GuardSetFiles = GuardSetFiles,
        GuardBatchEntries = GuardBatchEntries,
        NonGuardBatchMethods = NonGuardBatchMethods,
        RawSqlFiles = RawSqlFiles,
        WebApiDbFiles = WebApiDbFiles,
    };

    private static ScanResult ScanSrc() => AuthorizationWriteScanner.Scan(Sources(), Registry(SqliteModel()));

    private static IEnumerable<string> Matching(ScanResult r, params string[] keywords) =>
        r.Violations.Where(v => keywords.Any(v.Contains));

    /// <summary>違規全部列進失敗訊息（FluentAssertions 只印前幾筆）。</summary>
    private static void None(IEnumerable<string> violations)
    {
        var list = violations.ToList();
        list.Should().BeEmpty("違規共 {0} 筆：\n{1}", list.Count, string.Join("\n", list));
    }

    // ── 測試 ──────────────────────────────────────────────────────────────────

    [Fact]
    public void Scan_is_not_vacuous()
    {
        var sources = Sources();
        sources.Count.Should().BeGreaterThan(500);
        sources.Should().Contain(s => s.Path.StartsWith("DynamicModules.Persistence/Migrations/", StringComparison.Ordinal));
        sources.Should().Contain(s => s.Path.StartsWith("DynamicModules.Persistence.Postgres/Migrations/", StringComparison.Ordinal));
        GuardTypeNames(SqliteModel()).Should().Contain(["FieldGrant", "UserGroupMapping", "GroupProgramPrivilege", "ProgramPrivilege"]);
    }

    /// <summary>清單測試 1：實作 IPermissionAdminRequest 的正式型別恰為 §7.2 的 13 個加上套用升級，共 14 個。</summary>
    [Fact]
    public void PAX23_1_PermissionAdminRequests_AreExactlyTheListed()
    {
        var assemblies = new[]
        {
            typeof(IPermissionAdminRequest).Assembly, typeof(AuthorizationTables).Assembly,
            typeof(DynamicModules.Persistence.DependencyInjection).Assembly, typeof(PostgresDatabase).Assembly,
        };
        var declared = assemblies.SelectMany(a => a.GetTypes())
            .Where(t => !t.IsInterface && typeof(IPermissionAdminRequest).IsAssignableFrom(t)).Select(t => t.Name).ToList();
        declared.Should().BeEquivalentTo(PermissionAdminRequests);
        PermissionAdminRequests.Should().HaveCount(20);

        // WebAPI 組件不在測試專案的參照內，改看原始碼：除了 Application 之外沒有人宣告它
        Sources().Where(s => !s.Path.StartsWith(App, StringComparison.Ordinal) && AuthorizationWriteScanner.CodeOf(s.Text).Contains("IPermissionAdminRequest"))
            .Select(s => s.Path).Should().BeEmpty();
    }

    /// <summary>
    /// 管理類的寫入都要包交易，資格才會在拿到寫入鎖之後再查一次（#569，AdminRecheckBehavior）。
    /// 不包交易的恰為下列幾個：只排工作、寄測試信或跑檢查；清附件分批自己開交易，每批拿到鎖之後自己重查（AttachmentSweepRaceTests 的撤銷案例）。
    /// 新增管理類寫入時實作 ITransactionalRequest，不要加進清單。
    /// </summary>
    [Fact]
    public void AdminWrites_AreTransactional_SoTheRightsAreRechecked_569()
    {
        ExactlyNonTransactional(t => typeof(ISystemAdminRequest).IsAssignableFrom(t) || typeof(IOrganizationAdminRequest).IsAssignableFrom(t) || typeof(IPermissionAdminRequest).IsAssignableFrom(t),
                // 讀取
                "Dynamic.DashboardService.Queries.AdminGetDashboard.AdminGetDashboardRequest",
                "Dynamic.DashboardService.Queries.AdminGetDashboards.AdminGetDashboardsRequest",
                "Dynamic.AccountService.Queries.AdminListGroups.AdminListGroupsRequest",
                "Dynamic.McpService.Tokens.AdminListMcpTokensRequest",
                "Dynamic.AccountService.Queries.AdminListUsers.AdminListUsersRequest",
                "Dynamic.DashboardService.Queries.AdminPreviewCard.AdminPreviewCardRequest",
                "Common.Security.CheckSystemAdminRequest",
                "Dynamic.AppService.Queries.ExportAppRequest",
                "Dynamic.AppService.Queries.GetAppDeleteCheckRequest",
                "Dynamic.AppService.GroupMap.GetAppGroupMapRequest",
                "Dynamic.AppService.Queries.GetAppPackageRequest",
                "Dynamic.AppService.Queries.GetAppPackagesRequest",
                "Dynamic.AppService.Queries.GetAppRequest",
                "Dynamic.AppService.Queries.GetAppsRequest",
                "Dynamic.OpsService.Audit.GetAuditActionsRequest",
                "Dynamic.OpsService.Audit.GetAuditRequest",
                "Dynamic.OpsService.Backup.GetBackupRunRequest",
                "Dynamic.OpsService.Backup.GetBackupsRequest",
                "Dynamic.LocaleService.Queries.GetDesignScopes.GetDesignScopesRequest",
                "Dynamic.AccountService.Queries.GetGroupImpact.GetGroupImpactRequest",
                "Dynamic.OpsService.Monitor.GetHealthCheckResultsRequest",
                "Dynamic.OpsService.Monitor.GetIncidentRequest",
                "Dynamic.LocaleService.Queries.GetLocaleTemplate.GetLocaleTemplateRequest",
                "Dynamic.LocaleService.Queries.GetLocales.GetLocalesRequest",
                "Dynamic.MailService.GetMailSettingsRequest",
                "Dynamic.OpsService.Center.GetOpsCenterSentRequest",
                "Dynamic.OpsService.Center.GetOpsCenterStatusRequest",
                "Dynamic.OpsService.GetOpsInfoRequest",
                "Dynamic.OpsService.Monitor.GetOpsOverviewRequest",
                "Dynamic.OpsService.Alerts.GetSmtpChannelRequest",
                "Dynamic.PolicyService.GetSystemPoliciesRequest",
                "Dynamic.OpsService.Audit.ListAuditRequest",
                "Dynamic.OpsService.Monitor.ListHealthChecksRequest",
                "Dynamic.OpsService.Monitor.ListIncidentsRequest",
                "Dynamic.AccountService.Email.ListMailOutboxRequest",
                "Dynamic.OpsService.Center.ListOpsCenterSentRequest",
                "Dynamic.OrganizationService.ListOrganizationPeopleRequest",
                "Dynamic.PlanService.ListPlanSettingsRequest",
                "Dynamic.AppService.Queries.PreviewAppUpgradeRequest",
                "Dynamic.WorkCalendarService.PreviewCalendarImportRequest",
                "Dynamic.AppService.GroupMap.PreviewGroupMapRequest",
                "Dynamic.AppService.Queries.PreviewOpenAppRequest",
                "Dynamic.PeriodLockService.PreviewPeriodLockDefinitionRequest",
                // 不寫資料庫、只排工作，或自己分批開交易
                "Dynamic.DemoService.Commands.StartDemoData.StartDemoDataRequest",
                "Dynamic.AttachmentService.SweepAttachmentsRequest",
                "Dynamic.MailService.SendMailSettingsTestRequest",
                "Dynamic.OpsService.Alerts.SendSmtpTestRequest",
                "Dynamic.OpsService.Backup.RequestBackupRequest",
                "Dynamic.OpsService.Monitor.RunHealthCheckRequest",
                "Dynamic.OpsService.Center.CheckOpsCenterUpdateRequest");   // 向維運中心查有沒有新版
    }

    /// <summary>
    /// 設計器寫入也要包交易，資格才會在拿到寫入鎖之後再查一次（#600）。不包交易的恰為下列幾個：只驗證、只掃描、只探測，或只排工作。
    /// 新增設計器寫入時實作 ITransactionalRequest，不要加進清單。
    /// </summary>
    [Fact]
    public void DesignerWrites_AreTransactional_SoTheRightsAreRechecked_600()
    {
        ExactlyNonTransactional(t => typeof(IDesignerRequest).IsAssignableFrom(t) || typeof(IMasterDesignRequest).IsAssignableFrom(t),
                // 讀取
                "Dynamic.DeleteService.Queries.CheckDelete.CheckDeleteRequest",
                "Dynamic.AppService.Queries.ExportAppRequest",
                "Dynamic.TemplateService.Queries.ExportTemplate.ExportTemplateRequest",
                "Dynamic.FieldService.Queries.GetAnnotationEligibility.GetAnnotationEligibilityRequest",
                "Dynamic.AppService.Queries.GetAppDeleteCheckRequest",
                "Dynamic.AppService.GroupMap.GetAppGroupMapRequest",
                "Dynamic.AppService.Queries.GetAppPackageRequest",
                "Dynamic.AppService.Queries.GetAppPackagesRequest",
                "Dynamic.AppService.Queries.GetAppRequest",
                "Dynamic.ApprovalService.GetApprovalFlowRequest",
                "Dynamic.ApprovalService.GetApprovalFlowsRequest",
                "Dynamic.AppService.Queries.GetAppsRequest",
                "Dynamic.CheckService.GetChecksRequest",
                "Dynamic.ConversionService.Queries.GetConversionGroupOptions.GetConversionGroupOptionsRequest",
                "Dynamic.ConversionService.Queries.GetConversionWhereOptions.GetConversionWhereOptionsRequest",
                "Dynamic.ConversionService.Queries.GetConversions.GetConversionsRequest",
                "Dynamic.DemoService.Queries.GetDemoDataStatus.GetDemoDataStatusRequest",
                "Dynamic.McpService.Design.GetDesignReportRequest",
                "Dynamic.EventService.GetEventsRequest",
                "Dynamic.PermissionService.Queries.GetGroups.GetGroupsRequest",
                "Dynamic.LedgerService.GetLedgerRequest",
                "Dynamic.McpService.Design.GetModuleAiMaskRequest",
                "Dynamic.PermissionService.Queries.GetModulePermissions.GetModulePermissionsRequest",
                "Dynamic.PolicyService.GetModulePoliciesRequest",
                "Dynamic.ModuleService.Queries.GetModule.GetModuleRequest",
                "Dynamic.ModuleService.Queries.GetModules.GetModulesRequest",
                "Dynamic.SchemaService.Queries.GetPreviewSchema.GetPreviewSchemaRequest",
                "Dynamic.PrintService.GetPrintTemplateDefinitionsRequest",
                "Dynamic.FieldService.Queries.GetRollupSources.GetRollupSourcesRequest",
                "Dynamic.RuleService.Queries.GetRules.GetRulesRequest",
                "Dynamic.TaskRuleService.GetTaskRulesRequest",
                "Dynamic.TemplateService.Queries.GetTemplates.GetTemplatesRequest",
                "Dynamic.WorkflowService.Queries.GetWorkflow.GetWorkflowRequest",
                "Dynamic.EntityService.Queries.ListEntities.ListEntitiesRequest",
                "Dynamic.AppService.Queries.PreviewAppUpgradeRequest",
                "Dynamic.ApprovalService.PreviewApprovalDraftRequest",
                "Dynamic.ApprovalService.PreviewApprovalFlowRequest",
                "Dynamic.AppService.GroupMap.PreviewGroupMapRequest",
                "Dynamic.McpService.Design.PreviewModuleDefinitionRequest",
                "Dynamic.AppService.Queries.PreviewOpenAppRequest",
                // 不寫資料庫
                "Dynamic.ApprovalService.ValidateApprovalFlowRequest",   // 只驗證草稿
                "Dynamic.CheckService.ScanCheckRequest",              // 只掃描既有資料
                "Dynamic.DemoService.Commands.StartDemoData.StartDemoDataRequest",          // 只排背景工作；背景的 GenerateDemoDataRequest 包交易並重查權限設定
                "Dynamic.McpService.Design.McpDefinitionProbeRequest",
                "Dynamic.McpService.Design.McpDesignAccessProbe"); // 只探測權限與定義
    }

    /// <summary>
    /// 沒包交易的請求逐一列名，不看名稱開頭：取名 Get、Check 的寫入也要被抓到（#600 第二輪）。多一個或少一個都不過，差異印在訊息裡。
    /// 名稱帶命名空間（省略共同的 DynamicModules.Application.）：別處同名的請求才不會被當成已登記（第三輪）。
    /// </summary>
    private static void ExactlyNonTransactional(Func<Type, bool> kind, params string[] expected)
    {
        None(Differences(typeof(IDesignerRequest).Assembly.GetTypes()
            .Where(t => t is { IsInterface: false, IsAbstract: false } && !typeof(ITransactionalRequest).IsAssignableFrom(t) && kind(t)), expected));
    }

    private static IEnumerable<string> Differences(IEnumerable<Type> types, IReadOnlyCollection<string> expected)
    {
        const string root = "DynamicModules.Application.";
        var actual = types.Select(t => t.FullName!.StartsWith(root, StringComparison.Ordinal) ? t.FullName[root.Length..] : t.FullName).ToList();
        return actual.Except(expected).Order(StringComparer.Ordinal).Select(n => $"沒列名：{n}")
            .Concat(expected.Except(actual).Order(StringComparer.Ordinal).Select(n => $"已不存在或已包交易：{n}"));
    }

    private sealed record CheckDeleteRequest;

    /// <summary>別的命名空間多一個同名的請求，也要當成沒列名（#600 第三輪）。</summary>
    [Fact]
    public void NonTransactionalList_TellsSameNamedRequestsApart_600()
    {
        var real = typeof(DynamicModules.Application.Dynamic.DeleteService.Queries.CheckDelete.CheckDeleteRequest);
        string[] expected = ["Dynamic.DeleteService.Queries.CheckDelete.CheckDeleteRequest"];
        Differences([real], expected).Should().BeEmpty();
        Differences([real, typeof(CheckDeleteRequest)], expected).Should().ContainSingle().Which.Should().StartWith("沒列名：");
    }

    /// <summary>
    /// 判斷資格要讀資料庫現在的帳號（#600 第二輪）：同一個 DbContext 已經追蹤的那一筆停在先前的值，別人剛撤銷的資格看不到。
    /// 追蹤讀取只留給要改帳號本身的 handler（檔案 → 次數）；只判斷或只讀的一律用不追蹤的 GetAsync。
    /// </summary>
    [Fact]
    public void TrackedAccounts_AreOnlyReadToBeModified_600()
    {
        var actual = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in Sources().Where(s => s.Path.StartsWith(App, StringComparison.Ordinal) || s.Path.StartsWith("DynamicModules.WebAPI/", StringComparison.Ordinal)))
        {
            var code = AuthorizationWriteScanner.CodeOf(s.Text);
            var names = System.Text.RegularExpressions.Regex.Matches(code, @"IAccountRepository\s+(\w+)").Select(m => m.Groups[1].Value).Distinct();
            var count = names.Sum(n => System.Text.RegularExpressions.Regex.Matches(code, $@"\b{n}\s*\.\s*GetTrackedAsync\(").Count)
                + System.Text.RegularExpressions.Regex.Matches(code, @"GetRequiredService<IAccountRepository>\(\)\s*\.\s*GetTrackedAsync\(").Count;
            if (count > 0) actual[s.Path] = count;
        }
        const string account = App + "Dynamic/AccountService/";
        var expected = new Dictionary<string, int>
        {
            [account + "Commands/ChangePassword/ChangePasswordHandler.cs"] = 1,
            [account + "Commands/DemoLogin/DemoLoginHandler.cs"] = 1,        // 清掉「要改密碼」
            [account + "Commands/Login/LoginHandler.cs"] = 1,                // 歸零失敗次數與鎖定
            [account + "Commands/ResetPassword/ResetPasswordHandler.cs"] = 1,
            [account + "Commands/SetUserActive/SetUserActiveHandler.cs"] = 1,
            [account + "Commands/UpdateUser/UpdateUserHandler.cs"] = 1,
            [account + "Email/AccountEmailHandlers.cs"] = 3,                 // 管理員改、本人改、驗證成功
            [account + "PasswordReset/PasswordResetHandlers.cs"] = 1,        // 用連結重設
            [account + "TwoFactor/TwoFactorHandlers.cs"] = 5,                // 開始綁定、轉正、停用、管理員重設、示範帳號的金鑰
            [App + "Dynamic/ThemeService/Commands/UpdateMyTheme/UpdateMyThemeHandler.cs"] = 1,
        };
        None(actual.Where(a => expected.GetValueOrDefault(a.Key) != a.Value).Select(a => $"{a.Key}：{a.Value} 處，登記 {expected.GetValueOrDefault(a.Key)} 處")
            .Concat(expected.Keys.Except(actual.Keys).Select(k => $"{k}：已不存在")));
    }

    /// <summary>
    /// 不經 IDesignerRequest、自己查設計器資格的位置恰為下列幾處（#600）：寫入的那幾個都在交易型請求的 handler 內，查到的已是鎖內的狀態。
    /// 新增位置時優先改宣告 IDesignerRequest。
    /// </summary>
    [Fact]
    public void DesignerActions_AreOnlyReadFromTheRegisteredFiles_600()
    {
        Sources().Where(s => AuthorizationWriteScanner.CodeOf(s.Text).Contains("DesignerActionsAsync(", StringComparison.Ordinal)).Select(s => s.Path)
            .Should().BeEquivalentTo(
                $"{App}Common/Security/IDynamicAccessGuard.cs", $"{App}Common/Security/DynamicAccessGuard.cs",
                $"{App}Common/Behaviors/DesignerAccessBehavior.cs",                       // 共用判斷 DesignerCheck
                $"{App}Dynamic/DemoService/Commands/StartDemoData/StartDemoDataHandler.cs", // 只排工作
                $"{App}Dynamic/DemoService/Commands/GenerateDemoData/GenerateDemoDataHandler.cs", // 背景產生：交易內、寫入前重查發起人（#616）
                $"{App}Dynamic/McpService/Design/McpDesignCommands.cs",                   // MCP 寫入外殼的交易內
                $"{App}Dynamic/McpService/Tokens/McpIssuableScopes.cs",                   // 可發的權杖範圍；每次使用權杖時另外再查
                $"{App}Dynamic/PermissionService/Queries/GetMe/GetMeHandler.cs",          // 只讀
                $"{App}Dynamic/ViewService/Commands/CreateView/CreateViewHandler.cs",     // 以下三個：共用檢視，交易型請求
                $"{App}Dynamic/ViewService/Commands/UpdateView/UpdateViewHandler.cs",
                $"{App}Dynamic/ViewService/Commands/DeleteView/DeleteViewHandler.cs");
        foreach (var t in new[]
                 {
                     typeof(DynamicModules.Application.Dynamic.ViewService.Commands.CreateView.CreateViewRequest),
                     typeof(DynamicModules.Application.Dynamic.ViewService.Commands.UpdateView.UpdateViewRequest),
                     typeof(DynamicModules.Application.Dynamic.ViewService.Commands.DeleteView.DeleteViewRequest),
                 })
            t.Should().Implement<ITransactionalRequest>();
    }

    /// <summary>清單測試 2：開許可的位置恰為四處、種類相符；src 不得使用測試許可。</summary>
    [Fact]
    public void PAX23_2_PermitSites_AreExactlyTheRegistered()
    {
        var r = ScanSrc();
        None(Matching(r, "開許可", "測試許可", "許可種類", "AuthorizationWriteScope"));
        r.PermitSites.Should().BeEquivalentTo(PermitSites);
    }

    /// <summary>清單測試 3：Set&lt;守衛型別&gt; 只在登記檔案；沒有不具體的 Set&lt;T&gt;、Set(typeof…)；不交出守衛型別的查詢型別。</summary>
    [Fact]
    public void PAX23_3_GuardEntities_OnlyFromRegisteredFiles()
    {
        var r = ScanSrc();
        None(Matching(r, "的檔案取 Set<", "型別參數不是具體", "Set(typeof", "交出守衛型別"));
        r.GuardSetFiles.Should().BeEquivalentTo(GuardSetFiles);
    }

    /// <summary>清單測試 4：沒有任何 navigation 指向守衛型別（兩個 provider 的模型）。</summary>
    [Fact]
    public void PAX23_4_NoNavigationTargetsAGuardEntity()
    {
        foreach (var model in new[] { SqliteModel(), PostgresModel() })
        {
            var hits = model.GetEntityTypes()
                .SelectMany(e => e.GetNavigations().Cast<INavigationBase>().Concat(e.GetSkipNavigations())
                    .Where(n => IsGuardEntity(n.TargetEntityType)).Select(n => $"{e.ClrType.Name}.{n.Name} → {n.TargetEntityType.ClrType.Name}"))
                .ToList();
            hits.Should().BeEmpty();
        }
    }

    /// <summary>清單測試 5：每個呼叫批次指令的方法都登記；守衛入口先 Demand；非守衛方法的接收者追得到 Set&lt;具體非守衛型別&gt;()；ExecuteUpdate 方法不碰守衛欄。</summary>
    [Fact]
    public void PAX23_5_BatchMethods_AreRegisteredAndTraceable()
    {
        var r = ScanSrc();
        None(Matching(r, "批次"));
        r.BatchMethods.Should().BeEquivalentTo(GuardBatchEntries.Keys.Concat(NonGuardBatchMethods));
    }

    /// <summary>清單測試 6：原生 SQL 的使用檔案恰為登記清單；字串常值不含守衛表名（設定、常數檔、migration 三處例外）。</summary>
    [Fact]
    public void PAX23_6_RawSql_OnlyInRegisteredFiles_AndNoGuardTableLiterals()
    {
        var r = ScanSrc();
        None(Matching(r, "原生 SQL", "守衛表名"));
        r.RawSqlFiles.Should().BeEquivalentTo(RawSqlFiles);
    }

    /// <summary>清單測試 7：migration 不得對守衛表或 Dynamic_Field 寫資料。</summary>
    [Fact]
    public void PAX23_7_Migrations_WriteNoGuardData()
    {
        var r = ScanSrc();
        None(Matching(r, "migration"));
    }

    /// <summary>清單測試 8：Application 不引用 DbContext；WebAPI 只有登記的三個檔案引用，且不出現守衛型別。</summary>
    [Fact]
    public void PAX23_8_Layers()
    {
        var r = ScanSrc();
        None(Matching(r, "Application 不得", "WebAPI"));
        r.WebApiDbFiles.Should().BeEquivalentTo(WebApiDbFiles);
    }

    /// <summary>清單測試 9：表名像授權表的實體都在守衛表或排除清單；守衛表常數的每張表都在模型裡（兩個 provider）。</summary>
    [Fact]
    public void PAX23_9_AuthorizationLikeTables_AreGuardedOrExcluded()
    {
        string[] words = ["Privilege", "Permission", "Scope", "Grant", "GroupMapping"];
        foreach (var model in new[] { SqliteModel(), PostgresModel() })
        {
            var tables = model.GetEntityTypes().Select(e => e.GetTableName()).OfType<string>().ToHashSet();
            tables.Where(t => words.Any(t.Contains) && !AuthorizationTables.Guarded.Contains(t) && t != AuthorizationTables.PermissionGroup)
                .Should().BeEmpty();
            AuthorizationTables.Guarded.Append(AuthorizationTables.Field).Append(AuthorizationTables.PermissionGroup)
                .Where(t => !tables.Contains(t)).Should().BeEmpty();
        }
    }

    /// <summary>清單沒有過期：登記了但掃不到的項目（例如方法改名）也算失敗。</summary>
    [Fact]
    public void PAX23_Registry_HasNoStaleEntries()
    {
        None(AuthorizationWriteScanner.Stale(ScanSrc(), Registry(SqliteModel())));
    }

    /// <summary>整體：所有違規一次列出（個別測試只看自己那一條的關鍵字）。</summary>
    [Fact]
    public void PAX23_AllChecks_ReportNoViolations()
    {
        None(ScanSrc().Violations);
    }
}
