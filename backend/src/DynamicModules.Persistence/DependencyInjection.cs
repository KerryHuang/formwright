using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Security;
using DynamicModules.Application.Dynamic.DemoService;
using DynamicModules.Application.Dynamic.References;
using DynamicModules.Domain.Data;
using DynamicModules.Domain.Repositories.Dynamic;
using DynamicModules.Persistence.Dynamic.Dialects;
using DynamicModules.Persistence.Dynamic.Query;
using DynamicModules.Persistence.Seed;
using DynamicModules.Persistence.Repositories.Dynamic;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace DynamicModules.Persistence;

public static class DependencyInjection
{
    /// <summary>
    /// SQLite 專屬的註冊（DbContext 選項、方言、交易管理）加上 provider 無關的 repository；
    /// <c>Program.cs</c> 依 <c>Database:Provider</c> 選這個或 PostgreSQL 版（PostgreSQL provider 設計 §5.2）。
    /// </summary>
    public static IServiceCollection AddSqliteDatabase(this IServiceCollection services, IConfiguration configuration)
    {
        // Sqlite:MmapSizeMb（MB，預設 0＝關閉）：每條連線的記憶體對映大小，只在 SQLite 時套用，見 README 的設定說明
        var mmapBytes = long.TryParse(configuration["Sqlite:MmapSizeMb"], out var mmapMb) ? mmapMb * 1024 * 1024 : 0;
        services.AddDbContext<DynamicDbContext>(o =>
        {
            o.UseSqlite(
                configuration.GetConnectionString("Dynamic"),
                b => b.MigrationsAssembly(typeof(DependencyInjection).Assembly.FullName));
            if (mmapBytes > 0) o.AddInterceptors(new SqliteMmapInterceptor(mmapBytes));
        });
        services.AddSingleton<ISqlDialect, SqliteDialect>();
        services.AddSingleton<IReportSqlSnapshot, SqliteReportSqlSnapshot>();
        services.AddScoped<Application.Dynamic.OpsService.Health.IDatabaseHealthProbe, SqliteDatabaseHealthProbe>();
        // 備份快照（備份設計 §5.3）：PostgreSQL 版（pg_dump）在 Persistence.Postgres 註冊
        services.AddScoped<Application.Dynamic.OpsService.Backup.IDatabaseBackup, SqliteDatabaseBackup>();
        services.AddScoped<ITransactionManager, EfTransactionManager>();
        services.AddScoped<IWorkSavepoints, EfWorkSavepoints>();
        services.AddScoped<Application.Dynamic.OpsService.IDatabaseInfo, EfDatabaseInfo>();
        services.AddSingleton<IDatabaseStartupLock, NoDatabaseStartupLock>();
        services.AddSingleton<IDatabaseStartupTuning, SqliteStartupTuning>();
        return services.AddPersistenceRepositories();
    }

    /// <summary>provider 無關的部分；<see cref="ISqlDialect"/>、<see cref="IReportSqlSnapshot"/>、DbContext、交易管理由 provider 專屬的註冊（或測試）提供。</summary>
    public static IServiceCollection AddPersistenceRepositories(this IServiceCollection services)
    {
        services.AddSingleton<IDatabaseErrors, DatabaseErrors>();
        services.AddScoped<IModuleRepository, ModuleRepository>();
        services.AddScoped<IProgramRepository, ProgramRepository>();
        services.AddScoped<IListViewRepository, ListViewRepository>();
        services.AddScoped<IConversionRepository, ConversionRepository>();
        services.AddScoped<ITraceTotalRepository, TraceTotalRepository>();
        services.AddScoped<IEventRepository, EventRepository>();
        services.AddScoped<IEventFactRepository, EventFactRepository>();
        services.AddPerRequestState<IEventFactRepository>();
        services.AddScoped<ICheckRepository, CheckRepository>();
        services.AddScoped<ILedgerRepository, LedgerRepository>();
        services.AddScoped<IOperationRepository, OperationRepository>();
        services.AddScoped<IPrintTemplateRepository, PrintTemplateRepository>();
        services.AddScoped<IReportRepository, ReportRepository>();
        services.AddScoped<IReportQueryRepository, ReportQueryRepository>();
        services.AddLogging();   // ReportQueryRepository 記退回 warning；已註冊時是空操作
        services.AddScoped<IDashboardRepository, DashboardRepository>();
        services.AddScoped<ISystemSettingRepository, SystemSettingRepository>();
        services.AddScoped<IModulePolicyRepository, ModulePolicyRepository>();
        services.AddScoped<IPermissionRepository, PermissionRepository>();
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<IRecordRepository, RecordRepository>();
        services.AddScoped<IRecordReadSnapshot, RecordReadSnapshot>();
        services.AddScoped<IDeletionRepository, DeletionRepository>();
        services.AddScoped<INumberSequenceRepository, NumberSequenceRepository>();
        services.AddScoped<IRecordHistoryRepository, RecordHistoryRepository>();
        services.AddScoped<IRecordAmendmentRepository, RecordAmendmentRepository>();
        services.AddScoped<IRecordDeleteBatchRepository, RecordDeleteBatchRepository>();
        services.AddScoped<IRecordPurgeRepository, RecordPurgeRepository>();
        services.AddScoped<IModuleTemplateRepository, ModuleTemplateRepository>();
        services.AddScoped<IAppRepository, AppRepository>();
        services.AddScoped<IAppPackageRepository, AppPackageRepository>();
        services.AddScoped<ISharedMasterRepository, SharedMasterRepository>();
        services.AddScoped<ITaskRepository, TaskRepository>();
        services.AddScoped<ITaskRuleRepository, TaskRuleRepository>();
        services.AddScoped<ITaskViewRepository, TaskViewRepository>();
        services.AddScoped<IScheduledJobRepository, ScheduledJobRepository>();
        services.AddScoped<IEventScheduleRunRepository, EventScheduleRunRepository>();
        services.AddScoped<IPlanRepository, PlanRepository>();
        services.AddScoped<IDataFeedRunRepository, DataFeedRunRepository>();
        services.AddScoped<IAuditLogRepository, AuditLogRepository>();
        services.AddScoped<IMcpTokenRepository, McpTokenRepository>();
        services.AddScoped<IMcpConfirmationRepository, McpConfirmationRepository>();
        services.AddScoped<IMcpOAuthRepository, McpOAuthRepository>();
        services.AddScoped<IOpsIncidentRepository, OpsIncidentRepository>();
        services.AddScoped<IOpsCenterSentLogRepository, OpsCenterSentLogRepository>();
        services.AddScoped<IRuleHealthRepository, RuleHealthRepository>();
        services.AddScoped<IHealthCheckRepository, HealthCheckRepository>();
        services.AddScoped<IAlertChannelRepository, AlertChannelRepository>();
        services.AddScoped<IAlertOutboxRepository, AlertOutboxRepository>();
        services.AddScoped<IMailSettingsRepository, MailSettingsRepository>();
        services.AddScoped<IMailOutboxRepository, MailOutboxRepository>();
        services.AddScoped<IAccountTokenRepository, AccountTokenRepository>();
        services.AddScoped<ITwoFactorRepository, TwoFactorRepository>();
        services.AddScoped<IBackupRepository, BackupRepository>();
        services.AddScoped<IOpsLockRepository, OpsLockRepository>();
        services.AddScoped<ILocaleRepository, LocaleRepository>();
        services.AddScoped<ILocalePackRepository, LocalePackRepository>();
        services.AddScoped<IDesignTextRepository, DesignTextRepository>();
        services.AddScoped<INotificationRepository, NotificationRepository>();
        services.AddScoped<IOrganizationRepository, OrganizationRepository>();
        services.AddScoped<IWorkCalendarRepository, WorkCalendarRepository>();
        services.AddScoped<IApprovalFlowRepository, ApprovalFlowRepository>();
        services.AddScoped<IApprovalInstanceRepository, ApprovalInstanceRepository>();
        services.AddScoped<IApprovalDelegateRepository, ApprovalDelegateRepository>();
        services.AddScoped<IPeriodLockRepository, PeriodLockRepository>();
        // 列鎖：PostgreSQL 在 AddPostgresDatabase 先註冊 FOR SHARE／FOR UPDATE 版；其餘（SQLite、自組 DI 的測試）是 no-op
        services.TryAddScoped<IPeriodLockRowLocks, NoPeriodLockRowLocks>();
        services.AddScoped<ReferenceProviderRegistry>();
        services.AddScoped<IDemoPeople, DemoPeopleSeeder>();
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<Domain.Authorization.IAuthorizationChangeProbe, AuthorizationChangeProbe>();
        return services;
    }
}
