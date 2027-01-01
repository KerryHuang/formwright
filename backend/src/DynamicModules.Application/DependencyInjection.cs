using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Behaviors;
using DynamicModules.Application.Common.Security;
using DynamicModules.Domain.FieldTypes;
using FluentValidation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace DynamicModules.Application;

public static class DependencyInjection
{
    public static IServiceCollection AddApplication(this IServiceCollection services)
    {
        var assembly = typeof(DependencyInjection).Assembly;
        services.AddMediatR(cfg =>
        {
            cfg.RegisterServicesFromAssembly(assembly);
            cfg.AddOpenBehavior(typeof(DesignerAccessBehavior<,>));
            cfg.AddOpenBehavior(typeof(SystemAdminBehavior<,>));
            // 在系統管理員之後：同時宣告兩者的請求先被「不是系統管理員」擋下，訊息才不會誤導成去要權限設定（T4）
            cfg.AddOpenBehavior(typeof(PermissionAdminBehavior<,>));
            cfg.AddOpenBehavior(typeof(MasterDesignerBehavior<,>));
            cfg.AddOpenBehavior(typeof(ValidationBehavior<,>));
            cfg.AddOpenBehavior(typeof(RuleFailureBehavior<,>));
            cfg.AddOpenBehavior(typeof(ApprovalAlertBehavior<,>));
            cfg.AddOpenBehavior(typeof(TransactionBehavior<,>));
            // 在交易之內、任何寫入之前：拿到寫入鎖後再確認管理資格（#569）與設計器資格（#600）還在
            cfg.AddOpenBehavior(typeof(AdminRecheckBehavior<,>));
            // 在交易之內、其他行為之外：設計請求存檔後跑入帳後仍可補的資格守衛（fl1 §4.3），不符整筆回滾
            cfg.AddOpenBehavior(typeof(AnnotationGuardBehavior<,>));
            // 在交易之內、稽核之外：確認碼的已用標記、業務寫入與確認稽核同一交易（mcp1a 計畫判斷 18）
            cfg.AddOpenBehavior(typeof(Dynamic.McpService.Confirmations.McpConfirmationBehavior<,>));
            // 在交易之內、確認之後、稽核之外：MCP 寫入工具的稽核和業務寫入同交易（mcp2a 計畫判斷 3）
            cfg.AddOpenBehavior(typeof(Dynamic.McpService.Writes.McpWriteAuditBehavior<,>));
            // 在交易之內、冪等之外：稽核和業務寫入同交易（維運設計 §17.2.1）
            cfg.AddOpenBehavior(typeof(AuditBehavior<,>));
            // 在交易之內：寫入鎖已持有，冪等查詢與寫入、事件與驗證才在同一把鎖之下（設計 §2）
            cfg.AddOpenBehavior(typeof(IdempotencyBehavior<,>));
            cfg.AddOpenBehavior(typeof(RecordEffectsBehavior<,>));
        });
        services.AddValidatorsFromAssembly(assembly);
        services.AddSingleton<Common.Security.LoginThrottle>();
        services.AddScoped<Common.IWriteJournal, Common.WriteJournal>();
        services.AddScoped<Common.Behaviors.WriteResponseRefresh>();
        services.AddScoped<Common.AfterCommitActions>();
        services.AddScoped<AnnotationChangeContext>();
        services.AddScoped<Dynamic.EventService.AnnotationEligibility>();
        services.AddScoped<Common.IOperationContext, Common.OperationContext>();
        // 稽核寫入要時鐘與 log；WebAPI 另有註冊（後註冊者優先），自己組 DI 的測試沿用系統時鐘
        services.TryAddSingleton(TimeProvider.System);
        services.AddLogging();
        services.AddScoped<Common.Audit.AuditContext>();
        services.AddScoped<Common.Audit.IAuditLog, Common.Audit.AuditLog>();
        // WebAPI 另註冊讀請求來源 IP 的實作（後註冊者優先）
        services.TryAddScoped<Common.Audit.IRequestOrigin, Common.Audit.NoRequestOrigin>();
        // WebAPI 另註冊讀 X-Locale 的實作（後註冊者優先）；沒有請求的環境（Application 測試）用繁中
        services.TryAddScoped<Common.ICurrentLocale, Common.FallbackCurrentLocale>();
        services.AddScoped<ISystemIdentity, SystemIdentity>();
        services.AddScoped<Common.Visibility.ScheduledRun>();
        services.AddScoped<Common.Visibility.ReaderContext>();
        services.AddScoped<Common.Visibility.IRecordGate, Common.Visibility.RecordGate>();
        services.AddScoped<Dynamic.PolicyService.IPolicyReader, Dynamic.PolicyService.PolicyReader>();
        services.AddSingleton<Common.LocaleRegistry>();
        services.AddSingleton<Common.IInstalledLocales>(sp => sp.GetRequiredService<Common.LocaleRegistry>());
        services.AddSingleton<Dynamic.PolicyService.PolicyOptionSource>();
        services.AddSingleton<Common.RequiredTextGuard>();
        services.AddScoped<Common.RequestLocale>();
        // 核心的參照目標（HRM 設計 §7.1）：部門、班別；外部系統的既有實體由宿主另外註冊
        services.AddScoped<Dynamic.References.IReferenceProvider, Dynamic.References.DepartmentReferenceProvider>();
        services.AddScoped<Dynamic.References.IReferenceProvider, Dynamic.References.WorkScheduleReferenceProvider>();
        services.AddSingleton<Dynamic.PolicyService.CachedSystemPolicy>();
        services.AddSingleton<Common.Localization.IMessageCatalog, Common.Localization.MessageCatalog>();
        // 語系包分析與重驗的輸入：交易內讀最新清單、覆寫層與三個語系政策（i4d1 計畫判斷 25）
        services.AddScoped<Dynamic.LocaleService.Packs.LocaleWorldReader>();
        services.AddScoped<Dynamic.LocaleService.Packs.LocaleVersionSwitch>();
        services.AddScoped<Dynamic.LocaleService.DesignData.DesignTextCatalog>();
        services.AddScoped<Dynamic.LocaleService.DesignData.DesignDataApplier>();
        // 語系包匯入開關：WebAPI 依部署設定註冊（後註冊者優先）；自己組 DI 的測試沿用開放
        services.TryAddSingleton(new Dynamic.LocaleService.Packs.LocalePackSettings(ImportEnabled: true));
        // 改營運時區時同一交易內平移日期時間索引
        services.AddScoped<Dynamic.PolicyService.IPolicyChangeHook, Dynamic.RecordService.TimeZoneChangeHook>();
        // 沒有部署出廠值時用空的；WebAPI 之後註冊讀部署設定檔的實例會蓋過它
        services.TryAddSingleton(Dynamic.PolicyService.PolicyEnvironmentDefaults.Empty);
        services.AddScoped<FieldLocks>();
        services.AddScoped<IDynamicAccessGuard, DynamicAccessGuard>();
        services.AddScoped<ConditionViewerSource>();
        services.AddScoped<RollupSourceMasks>();
        services.AddScoped<PermissionAdminGate>();
        // 預設是畫面通道；WebAPI 之後再註冊 HttpRequestChannel 蓋過它。IPermissionRepository 的通道裝飾不在這裡（判斷 10）
        services.TryAddScoped<IRequestChannel, DefaultRequestChannel>();
        services.AddScoped<Dynamic.AccountService.SystemPrivileges.SystemPrivilegeHolders>();
        services.AddScoped<Dynamic.SchemaService.Queries.GetModuleSchema.ModuleSchemaBuilder>();
        services.AddScoped<Dynamic.References.ReferenceValidator>();
        services.AddScoped<Dynamic.References.ReferenceResolver>();
        services.AddScoped<Dynamic.References.ReferenceFill>();
        services.AddScoped<Dynamic.References.DefaultChainFill>();
        services.AddScoped<Dynamic.RecordService.SubLineAutoFill>();
        services.AddScoped<Dynamic.AllocationService.DueMarks>();
        services.AddScoped<Dynamic.References.LookupReader>();
        services.AddScoped<Dynamic.References.LookupHints>();
        // 外部資料來源（tx1a §7）：來源外掛由外層登錄（IDataFeedProvider），這裡只放清單、執行器與通知
        services.AddSingleton<Dynamic.DataFeedService.DataFeedProviderRegistry>();
        services.AddScoped<Dynamic.DataFeedService.DataFeedRunner>();
        services.AddScoped<Dynamic.DataFeedService.DataFeedNotifier>();
        services.AddScoped<Dynamic.References.LookupFill>();
        services.AddScoped<Dynamic.References.LookupCandidates>();
        services.AddScoped<Dynamic.References.LookupCandidateCheck>();
        services.AddScoped<Dynamic.References.ScaleFromResolver>();
        services.AddScoped<Dynamic.References.AmountScaleResponses>();
        services.AddScoped<Dynamic.References.ScaleFromCheck>();
        services.AddScoped<Dynamic.References.ErrorAudience>();
        services.AddScoped<Dynamic.References.PerUnitPrice>();
        services.AddScoped<Dynamic.References.LinePickSelector>();
        services.AddScoped<Dynamic.References.LinePickStep>();
        services.AddScoped<Dynamic.WorkflowService.WorkflowEnforcer>();
        services.AddScoped<Dynamic.WorkflowService.TransitionAccess>();
        services.AddScoped<Dynamic.ConversionService.ConversionLedger>();
        services.AddScoped<Dynamic.ConversionService.ConversionGuardFilter>();
        services.AddScoped<Dynamic.ConversionService.ConversionParentFilter>();
        services.AddScoped<Dynamic.ConversionService.ConversionLineFilter>();
        services.AddScoped<Dynamic.ConversionService.ConversionGrouper>();
        services.AddScoped<Dynamic.ConversionService.IntegrationConversionGate>();
        services.AddScoped<Dynamic.ConversionService.ConversionValidator>();
        services.AddScoped<Dynamic.EventService.EventValidator>();
        services.AddScoped<Dynamic.EventService.EventHiddenGuard>();
        services.AddScoped<Dynamic.CheckService.CheckValidator>();
        services.AddScoped<Dynamic.LedgerService.LedgerValidator>();
        services.AddScoped<Dynamic.EventService.EventFactLock>();
        services.AddScoped<Dynamic.EventService.RecordOrigin>();
        services.AddScoped<Dynamic.EventService.EffectBudget>();
        services.AddScoped<Dynamic.EventService.EffectWriter>();
        services.AddScoped<Dynamic.AllocationService.AvailabilityCalculator>();
        services.AddScoped<Dynamic.AllocationService.AllocationFieldGuard>();
        services.AddScoped<Dynamic.AllocationService.AvailabilityAccess>();
        services.AddScoped<Dynamic.EventService.EffectApplier>();
        services.AddScoped<Dynamic.EventService.MatchDisclosure>();
        services.AddScoped<Dynamic.EventService.Amend.AmendNotifier>();
        services.AddScoped<Dynamic.EventService.Amend.AmendReconciler>();
        services.AddScoped<Dynamic.EventService.CatchUp.CatchUpPlanner>();
        services.AddScoped<Dynamic.AppService.Integrations.IntegrationEventGate>();
        services.AddScoped<Dynamic.EventService.Manual.RecordActionPlanner>();
        services.AddScoped<Dynamic.AmendService.AmendRequestContext>();
        services.AddScoped<Dynamic.AmendService.AmendmentScope>();
        services.AddScoped<Dynamic.AmendService.AmendmentHistoryScope>();
        services.AddScoped<Dynamic.AmendService.AmendmentRecorder>();
        services.AddScoped<Dynamic.AmendService.AmendmentStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.AmendService.AmendmentStage>());
        services.AddScoped<Dynamic.EventService.EventWhen>();
        services.AddScoped<Dynamic.EventService.EventStage>();
        services.AddScoped<Dynamic.EventService.FactBackstopStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.EventService.FactBackstopStage>());
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.EventService.EventStage>());
        services.AddScoped<Dynamic.AppService.Integrations.IntegrationGuardStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.AppService.Integrations.IntegrationGuardStage>());
        services.AddScoped<Dynamic.CheckService.CheckEvaluator>();
        services.AddScoped<Dynamic.CheckService.CheckIndexer>();
        services.AddScoped<Dynamic.RecordService.IndexBackfillJob>();
        services.AddScoped<Dynamic.CheckService.CheckFieldGuard>();
        services.AddScoped<Dynamic.References.ReferenceLockStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.References.ReferenceLockStage>());
        // 結構（s4p2 K-02）：宣告解析與生效檢查
        services.AddScoped<Dynamic.StructureService.StructureCatalog>();
        services.AddScoped<Dynamic.PlanService.PlanCatalog>();
        services.AddScoped<Dynamic.PlanService.PlanDependencies>();
        services.AddScoped<Dynamic.PlanService.PlanAccess>();
        services.AddScoped<Dynamic.PlanService.PlanAvailability>();
        services.AddScoped<Dynamic.PlanService.PlanSupplyReader>();
        services.AddScoped<Dynamic.PlanService.PlanWritePermit>();
        services.AddScoped<Dynamic.PlanService.PlanRunState>();
        services.AddScoped<Dynamic.PlanService.PlanRunner>();
        services.AddScoped<Dynamic.PlanService.PlanRunGuard>();
        services.AddScoped<Dynamic.PlanService.PlanReadMask>();
        services.AddScoped<Dynamic.PlanService.PlanMaskGuard>();
        services.AddScoped<Dynamic.PlanService.PlanOutputText>();
        services.AddScoped<Dynamic.PlanService.PlanFieldGuard>();
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.PlanService.PlanRunBackstopStage>();
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.PlanService.PlanBaselineStage>();
        services.AddScoped<Dynamic.StructureService.StructureStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.StructureService.StructureStage>());
        services.TryAddScoped<Common.WriteAcknowledgement>();   // WebAPI 先以標頭 X-Acknowledge 註冊（s2g4 C-07）
        services.AddScoped<Dynamic.CheckService.CheckStage>();
        // s2g4 佔用守衛（Order 12）：用掉別人的佔用量時警告或擋
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.AllocationService.AllocationGuardStage>();
        // s4p3 K-10：佔用不鎖來源時，還有佔用的來源列不能改佔用維度、不能刪（Order 9）
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.AllocationService.AllocationSourceInUseStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.CheckService.CheckStage>());
        // s3b1 期間鎖定：入口檢查、後盾（Order 11，排在同序的跨記錄驗證之後）、自動轉移豁免、請求內對照
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockIndex>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockGuard>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockWriteContext>();
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.PeriodLockService.PeriodLockBackstopStage>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockAccess>();
        services.AddScoped<Dynamic.AppService.AppPeriodLockInstaller>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockDesignGuard>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockCounter>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockLookup>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockPreviewer>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockDefinitionValidator>();
        services.AddScoped<Dynamic.PeriodLockService.PeriodLockDefinitionWriter>();
        services.AddScoped<Dynamic.LedgerService.LedgerGate>();
        services.AddScoped<Dynamic.LedgerService.ImmutableDataGuard>();
        services.AddScoped<Dynamic.ModuleService.TitleRewriteGuard>();
        services.AddScoped<Dynamic.ModuleService.ModuleSettingsApplier>();
        services.AddScoped<Dynamic.ApprovalService.PendingApprovalGuard>();
        services.AddScoped<Dynamic.WorkflowService.WorkflowSaveValidator>();
        services.AddScoped<Dynamic.TraceService.TraceTotalDependencies>();
        services.AddScoped<Dynamic.AppService.RetiredFieldGuard>();
        services.AddScoped<Dynamic.TraceService.FulfillsOffset>();
        services.AddScoped<Dynamic.ConversionService.ConversionSourcesVisibility>();
        services.AddScoped<Dynamic.WorkflowService.StateLockGuard>();
        services.AddScoped<Dynamic.WorkflowService.StateEditGate>();
        services.AddScoped<Dynamic.RecordService.RecordEditAccess>();
        services.AddScoped<Dynamic.ApprovalService.LockedDataGuard>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalClosureRecheck>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalPolicies>();
        services.AddScoped<Dynamic.LedgerService.LedgerReverser>();
        services.AddScoped<Dynamic.LedgerService.LedgerBackstopStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.LedgerService.LedgerBackstopStage>());
        services.AddSingleton<Dynamic.EventService.IEffectHandlerRegistry, Dynamic.EventService.EffectHandlerRegistry>();
        services.AddScoped<Dynamic.PrintService.PrintTemplateValidator>();
        services.AddScoped<Dynamic.References.ReferenceDeletePlanner>();
        services.AddScoped<Dynamic.References.EntityReferenceGuard>();
        services.AddScoped<Dynamic.References.FromUserFill>();
        services.AddScoped<Dynamic.References.FromUserSync>();
        services.AddScoped<Dynamic.RecordService.DetailWriter>();
        services.AddScoped<Dynamic.RecordService.DetailReader>();
        services.AddScoped<Dynamic.RecordService.RecordComposer>();
        services.AddScoped<Dynamic.RecordService.RecordHistoryWriter>();
        services.AddScoped<Dynamic.Rollups.FrozenRecordsLoader>();
        services.AddScoped<Dynamic.Rollups.RollupRecalc>();
        services.AddScoped<Dynamic.RecordService.RecordCreator>();
        services.AddScoped<Common.SequentialWriter>();
        // 同一個 scope 連送多個請求時，每個請求前要歸零的狀態（im1 C-01）；事件事實的在 Persistence 登記
        services.AddPerRequestState<Common.IWriteJournal>();
        services.AddPerRequestState<Dynamic.EventService.EffectBudget>();
        services.AddPerRequestState<Dynamic.ApprovalService.ApprovalWriteContext>();
        services.AddPerRequestState<Dynamic.ApprovalService.ApprovalLockService>();
        services.AddPerRequestState<Dynamic.ApprovalService.ApprovalAlert>();
        services.AddPerRequestState<Dynamic.AttachmentService.AttachmentUploadTracker>();
        services.AddPerRequestState<Dynamic.TaskService.TaskWriter>();
        services.AddPerRequestState<Dynamic.TaskService.TaskVisibilityService>();
        services.AddPerRequestState<Dynamic.ReportService.TaskReportSource>();
        services.AddPerRequestState<Dynamic.AmendService.AmendmentScope>();
        services.AddPerRequestState<Dynamic.AmendService.AmendRequestContext>();
        services.AddPerRequestState<Dynamic.PlanService.PlanRunState>();
        services.AddPerRequestState<Dynamic.PlanService.PlanWritePermit>();
        services.AddPerRequestState<Dynamic.OpsService.RulePause.RuleFailureNote>();
        services.AddPerRequestState<Dynamic.PeriodLockService.PeriodLockAccess>();
        services.AddPerRequestState<Dynamic.AllocationService.AvailabilityAccess>();
        services.AddPerRequestState<Dynamic.AllocationService.DueMarks>();
        services.AddPerRequestState<Dynamic.ConversionService.ConversionGrouper>();
        services.AddPerRequestState<ConditionViewerSource>();
        services.AddScoped<Dynamic.ImportService.ImportPlanner>();
        services.AddScoped<Dynamic.ImportService.ImportStatusPlanner>();
        services.AddScoped<Dynamic.RecordService.UpdateInputFill>();
        // 日期時間欄位的營運時區偏移從全系統政策快照讀（每次呼叫取當下的值）
        services.AddSingleton(sp => FieldTypeRegistry.CreateDefault(() => sp.GetRequiredService<Dynamic.PolicyService.CachedSystemPolicy>().BusinessOffset));
        services.AddSingleton<Dynamic.ExportService.ExportOptions>();
        services.AddSingleton<Dynamic.ReportService.ReportOptions>();
        services.AddScoped<Dynamic.ReportService.ReportRunner>();
        services.AddScoped<Dynamic.ReportService.ReportModuleLoader>();
        services.AddScoped<Dynamic.ReportService.ReportAccess>();
        services.AddScoped<Dynamic.DashboardService.DashboardAccess>();
        services.AddScoped<Dynamic.ViewService.ViewReadAccess>();
        services.AddScoped<Dynamic.ViewService.Board.BoardPlanner>();
        services.AddScoped<Dynamic.DashboardService.DashboardCardRunner>();
        services.AddScoped<Dynamic.ReportService.ReportDefinitionValidator>();
        services.AddScoped<Dynamic.ReportService.ReportLimitReader>();
        services.AddScoped<Dynamic.ReportService.TaskReportSource>();
        services.AddSingleton(_ => Dynamic.TemplateService.TemplateCatalog.Load(Dynamic.TemplateService.TemplateCatalog.DefaultDirectory));
        services.AddScoped<Dynamic.TemplateService.ITemplateSource, Dynamic.TemplateService.TemplateSource>();
        services.AddScoped<Dynamic.TemplateService.TemplateInstantiator>();
        services.AddScoped<Dynamic.TemplateService.TemplateExporter>();
        services.AddSingleton(_ => Dynamic.AppService.AppCatalog.Load(Dynamic.AppService.AppCatalog.DefaultDirectory));
        services.AddScoped<Dynamic.AppService.AppPackageSource>();
        services.AddScoped<Dynamic.AppService.AppDependencyChecker>();
        services.AddScoped<Dynamic.AppService.AppOpenPlanner>();
        services.AddScoped<Dynamic.AppService.PackageLimitReader>();
        services.AddScoped<Dynamic.FieldService.BlockColumns>();
        services.AddScoped<Dynamic.AppService.AppResponseBuilder>();
        services.AddScoped<Dynamic.AppService.AppFlowInstaller>();
        services.AddScoped<Dynamic.AppService.Commands.AppOpener>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterSymbols>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterGrants>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterSeedRecords>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterFieldRestrictions>();
        services.AddScoped<Dynamic.AppService.GroupMap.GroupMapPlanner>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterLifecycle>();
        services.AddScoped<Dynamic.AppService.SharedMasters.ContributionOrphans>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterDesigner>();
        services.AddScoped<Dynamic.AppService.SharedMasters.MasterMerger>();
        services.AddScoped<Dynamic.AppService.Integrations.IntegrationReconciler>();
        services.AddScoped<Dynamic.AppService.Integrations.TemplatePartnerScan>();
        services.AddScoped<Dynamic.AttachmentService.AttachmentUploadGate>();
        services.AddScoped<Dynamic.AttachmentService.AttachmentUploadTracker>();
        services.AddScoped<Dynamic.BrandService.BrandLogoWriter>();
        services.AddScoped<Dynamic.AppService.AppExporter>();
        services.AddScoped<Dynamic.AppService.MasterCheckOwnership>();
        services.AddScoped<Dynamic.AppService.AppDeleteInspector>();
        services.AddScoped<Dynamic.AppService.IntegrationUninstallPlanner>();
        services.AddScoped<Dynamic.AppService.Upgrade.UpgradeFlowGuards>();
        services.AddScoped<Dynamic.AppService.Upgrade.UpgradeCodedGuards>();
        services.AddScoped<Dynamic.AppService.Upgrade.UpgradeMasterGrants>();
        services.AddScoped<Dynamic.AppService.Upgrade.UpgradeFieldMoves>();
        services.AddScoped<Dynamic.AppService.Upgrade.AppUpgradePreviewer>();
        services.AddScoped<Dynamic.AppService.Upgrade.AppFlowUpgrader>();
        services.AddScoped<Dynamic.AppService.Upgrade.AppUpgrader>();
        services.AddScoped<Dynamic.FieldService.DesignChangeImpact>();
        services.AddScoped<Dynamic.DemoService.DemoPreflight>();
        services.AddScoped<Dynamic.DemoService.DemoStructure>();
        services.AddScoped<Dynamic.DemoService.DemoOpsCenter>();
        services.AddScoped<Dynamic.DemoService.DemoMcpConnectors>();
        services.AddScoped<Dynamic.DeleteService.DeletePlanner>();
        services.AddScoped<Dynamic.DeleteService.DeleteSourceMask>();
        services.AddScoped<Dynamic.DeleteService.ModuleRemover>();
        services.AddScoped<Dynamic.TaskService.TaskAccess>();
        services.AddScoped<Dynamic.TaskService.TaskSupport>();
        services.AddScoped<Dynamic.TaskService.TaskWriter>();
        services.AddScoped<Dynamic.TaskService.TaskVisibilityService>();
        services.AddScoped<Dynamic.TaskViewService.TaskViewAccess>();
        services.AddScoped<Dynamic.TaskService.TaskBoardService>();
        services.AddScoped<Dynamic.TaskService.ITaskNotifier, Dynamic.NotificationService.TaskNotificationWriter>();
        services.AddScoped<Dynamic.NotificationService.INotificationReminderSource, Dynamic.NotificationService.TaskReminderSource>();
        services.AddScoped<Dynamic.NotificationService.NotificationUpkeepProbe>();
        // 背景排程的工作（JobRunner 依代碼排序依序跑）
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.NotificationService.NotificationUpkeepJob>();
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.EventService.Manual.EventScheduleJob>();
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.PlanService.PlanScheduleJob>();
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.RecordService.Deleted.RecordPurgeJob>();
        services.AddScoped<Dynamic.PlanService.PlanNotifier>();
        services.AddScoped<Dynamic.PlanService.PlanInstaller>();
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.DataFeedService.DataFeedJob>();
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.OpsService.OpsUpkeepJob>();
        services.TryAddSingleton<Dynamic.OpsService.OpsUpkeepOptions>();
        // 維運事件與健康檢查（維運設計 §17.2.2–§17.2.4）：收件匣、狀態板、待補寫佇列都只在本實例記憶體
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.OpsService.Health.OpsMonitorJob>();
        // 廠商維運中心（O3 設計 §7、§8、§12）：地端的匿名回報與新版本查詢；HTTP client 與執行環境由 WebAPI 註冊
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.OpsService.Center.OpsCenterTelemetryJob>();
        services.AddScoped<Dynamic.OpsService.Center.OpsCenterTelemetry>();
        services.AddSingleton<Dynamic.OpsService.Scheduling.IScheduledJob, Dynamic.OpsService.Center.OpsCenterPushJob>();
        services.AddScoped<Dynamic.OpsService.Center.OpsCenterPush>();
        services.AddScoped<Dynamic.OpsService.Center.OpsCenterNotifier>();
        services.TryAddSingleton<Dynamic.OpsService.Center.OpsCenterCheckThrottle>();
        services.AddSingleton<Dynamic.OpsService.Incidents.IncidentInbox>();
        services.AddSingleton<Dynamic.OpsService.Incidents.IIncidentInbox>(sp => sp.GetRequiredService<Dynamic.OpsService.Incidents.IncidentInbox>());
        services.AddSingleton<Dynamic.OpsService.Incidents.IncidentInboxDrain>();
        services.AddScoped<Dynamic.OpsService.Incidents.IncidentRecorder>();
        // 規則失控自動暫停（維運設計 §17.2.7）：在途失敗是整個實例共用的記憶體；故障注入預設空實作，開發環境由 WebAPI 換掉
        services.AddSingleton<Dynamic.OpsService.RulePause.RuleFailureInFlight>();
        services.AddSingleton<Dynamic.OpsService.RulePause.RuleFailureClassifier>();
        services.TryAddSingleton<Dynamic.OpsService.RulePause.ITaskRuleFaultInjector, Dynamic.OpsService.RulePause.NoTaskRuleFaults>();
        services.AddScoped<Dynamic.OpsService.RulePause.RuleFailureNote>();
        services.AddScoped<Dynamic.OpsService.RulePause.TaskRuleHealthGate>();
        services.AddScoped<Dynamic.OpsService.RulePause.RuleIncidents>();
        services.AddScoped<Dynamic.OpsService.RulePause.RulePauseCleanup>();
        services.AddScoped<Dynamic.OpsService.Incidents.OpsNotifier>();
        services.AddScoped<Dynamic.OpsService.Incidents.SecurityIncidents>();
        services.AddSingleton<Dynamic.OpsService.Health.HealthCheckEngine>();
        services.AddSingleton<Dynamic.OpsService.Health.OpsWatchdog>();
        // 產品內備份（備份設計 §6）：部署設定 Backup:Root 由 WebAPI 註冊；沒註冊＝沒設位置。執行器與儲存在 WebAPI
        services.TryAddSingleton(Dynamic.OpsService.Backup.BackupSettings.None);
        services.AddScoped<Dynamic.OpsService.Backup.BackupLocator>();
        services.AddSingleton<Dynamic.OpsService.Monitor.HealthRunGate>();
        services.AddScoped<Dynamic.OpsService.Monitor.OpsMonitorReader>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.DatabaseWritableProbe>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.DiskFreeProbe>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.SchedulerJobsProbe>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.WalSizeProbe>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.IntegrityProbe>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.BackupFreshnessProbe>();
        services.AddSingleton<Dynamic.OpsService.Health.IHealthProbe, Dynamic.OpsService.Health.LoginFailuresProbe>();
        services.TryAddSingleton(Dynamic.OpsService.Health.OpsStoragePaths.None);
        // 告警通道（維運設計 §17.2.6）：寄送佇列在資料庫、直送佇列只在本實例記憶體；SMTP 寄送與密碼加密由 WebAPI 註冊
        services.AddScoped<Dynamic.OpsService.Alerts.AlertOutboxWriter>();
        services.AddSingleton<Dynamic.OpsService.Alerts.DirectAlertQueue>();
        services.AddSingleton<Dynamic.OpsService.Alerts.AlertDispatcher>();
        services.AddSingleton<Dynamic.OpsService.Alerts.SmtpTestGate>();
        services.TryAddSingleton(Dynamic.OpsService.Alerts.AlertMailOptions.None);
        // 核心寄信佇列與帳號 Email（帳號安全設計 §6）：寄送服務（hosted service）在 WebAPI，測試直接呼叫 AccountMailDispatcher 跑一輪
        services.AddSingleton<Dynamic.MailService.MailDeliverySignal>();
        services.AddSingleton<Dynamic.MailService.AccountMailDispatcher>();
        services.AddScoped<Dynamic.MailService.AccountMailWriter>();
        services.AddScoped<Dynamic.AccountService.Email.AccountEmailChanger>();
        services.AddScoped<Dynamic.AccountService.Email.AccountMailAvailability>();
        services.AddSingleton<Dynamic.AccountService.Email.EmailResendGate>();
        // 寄信重設密碼（帳號安全設計 §7）
        services.AddSingleton<Dynamic.AccountService.PasswordReset.AnonymousAccountThrottle>();
        services.AddSingleton<Dynamic.AccountService.PasswordReset.ResetLinkGate>();
        services.AddScoped<Dynamic.AccountService.PasswordReset.PasswordChangeEffects>();
        services.AddScoped<Dynamic.AccountService.PasswordReset.PasswordResetAvailability>();
        services.AddScoped<Common.Security.IReauthVerifier, Common.Security.ReauthVerifier>();
        // 雙因素（帳號安全設計 §8）：第二步憑證次數在記憶體（單一實例）；強制政策與記住的裝置（au1c2，§8.5、§8.7）
        services.AddScoped<Common.Security.SecondFactorVerifier>();
        services.AddSingleton<Common.Security.SecondStepTickets>();
        services.AddScoped<Dynamic.AccountService.TwoFactor.TwoFactorState>();
        services.AddScoped<Dynamic.AccountService.TwoFactor.DemoTwoFactorHints>();
        services.AddScoped<Dynamic.AccountService.TwoFactor.TwoFactorEnforcement>();
        services.AddSingleton<Dynamic.AccountService.TwoFactor.TwoFactorGraceWriteWatch>();
        services.AddScoped<Dynamic.AccountService.TwoFactor.ITwoFactorRequirement, Dynamic.AccountService.TwoFactor.PolicyTwoFactorRequirement>();
        services.AddScoped<Dynamic.AccountService.TwoFactor.TrustedDevices>();
        services.AddScoped<Dynamic.PolicyService.IPolicyChangeHook, Dynamic.AccountService.TwoFactor.TwoFactorPolicyChangeHook>();
        services.AddScoped<Dynamic.NotificationService.INotificationReminderSource, Dynamic.ApprovalService.ApprovalReminderSource>();
        services.AddScoped<Dynamic.TaskRuleService.TaskRuleValidator>();
        services.AddScoped<Dynamic.TaskRuleService.TaskRuleEditor>();
        services.AddScoped<Dynamic.TaskRuleService.TaskRuleApplier>();
        services.AddScoped<Dynamic.TaskRuleService.ManualTaskRules>();
        services.AddScoped<Dynamic.OrganizationService.OrgSnapshotLoader>();
        services.AddScoped<Dynamic.OrganizationService.DepartmentValidator>();
        // 核心工作日曆（HRM 設計 §6）：快照每個請求讀一次；公式環境、簽核期限都從這裡取
        services.AddScoped<Dynamic.WorkCalendarService.WorkCalendarLoader>();
        services.AddScoped<Dynamic.WorkCalendarService.FormulaEnvSource>();
        services.AddScoped<Dynamic.WorkCalendarService.FormulaScheduleCheck>();
        services.AddScoped<Dynamic.WorkCalendarService.WorkScheduleValidator>();
        services.AddScoped<Dynamic.WorkCalendarService.CalendarImportPlanner>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalDueTime>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalDefinitionValidator>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalEditableFields>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalFlowEditor>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalDraftGate>();
        services.AddScoped<Dynamic.PolicyService.RecipientResolver>();
        services.AddScoped<Dynamic.McpService.McpPolicies>();
        services.AddScoped<Dynamic.McpService.Tokens.McpTokenViews>();
        services.AddScoped<Dynamic.McpService.Tokens.McpIssuableScopes>();
        services.AddScoped<Dynamic.McpService.McpTokenRevoker>();
        services.AddScoped<Dynamic.McpService.OAuth.McpOAuthGate>();
        services.AddScoped<Dynamic.McpService.OAuth.McpOAuthGrants>();
        // MCP 工具（mcp1a 判斷 19）：每個工具一筆 IMcpTool，執行器依名稱找
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.WhoAmITool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListModulesTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.DescribeModuleTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.QueryRecordsTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.GetRecordTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.GetRecordHistoryTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListReportsTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.RunReportTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListMyTasksTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.GetTaskTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListApprovalTasksTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.GetRecordApprovalTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListNotificationsTool>();
        // 設計讀取工具（mcp3a，範圍 design.read）；「AI 看不到」的結構性判斷 mcp3b 的寫入守衛也會用
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListDesignModulesTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.DescribeModuleDesignTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.DescribeReportTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListGroupsTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.ListAppsTool>();
        services.AddScoped<Dynamic.McpService.Design.McpDesignAiMask>();
        // 逐項設計寫入（mcp3b，範圍 design.write）：工具送冪等外殼，外殼依工具名稱交給命令；AI 看不到的欄位判斷每個請求一份快取
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.UpdateModuleTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.AddBlockTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.UpdateBlockTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.AddFieldTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.UpdateFieldTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.SetFieldStatusTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.ReorderFieldsTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.AddOptionTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.UpdateOptionTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.SaveRulesTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.SaveViewTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.SaveReportTool>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.UpdateModuleCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.AddBlockCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.UpdateBlockCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.AddFieldCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.UpdateFieldCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.SetFieldStatusCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.ReorderFieldsCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.AddOptionCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.UpdateOptionCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.SaveRulesCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.SaveViewCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.SaveReportCommand>();
        services.AddScoped<Dynamic.McpService.Design.McpAiVisibility>();
        // 整份定義（mcp3c）：預覽是唯讀工具送查詢，建立是外殼的命令；驗證兩者共用
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Read.PreviewModuleDefinitionTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.CreateModulesFromDefinitionTool>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.CreateModulesFromDefinitionCommand>();
        services.AddScoped<Dynamic.McpService.Design.McpDefinitionCheck>();
        // 刪欄位、刪模組（mcp3d）：地板高風險；預演與外殼命令共用 McpDesignDeletePreviewRequest
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.DeleteFieldTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.DeleteModuleTool>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.DeleteFieldCommand>();
        services.AddScoped<Dynamic.McpService.Design.IMcpDesignCommand, Dynamic.McpService.Design.DeleteModuleCommand>();
        services.AddSingleton<Dynamic.McpService.Tools.McpDesignRateGate>();
        // 一般寫入工具（mcp2a 判斷 1、2）
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.CreateRecordTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.UpdateRecordTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.CreateTaskTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.UpdateTaskTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.AddTaskCommentTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.SubmitApprovalTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.WithdrawApprovalTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.MarkNotificationsReadTool>();
        // 出廠高風險、可移出清單的寫入工具（mcp2b）
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.DeleteRecordTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.ApproveTool>();
        services.AddScoped<Dynamic.McpService.Tools.IMcpTool, Dynamic.McpService.Tools.Write.RejectTool>();
        services.AddScoped<Dynamic.McpService.Tools.McpToolInvoker>();
        services.AddScoped<Dynamic.McpService.Confirmations.McpConfirmationScope>();
        services.AddScoped<Dynamic.McpService.Confirmations.McpConfirmationValidator>();
        services.AddScoped<Dynamic.RecordService.Commands.DeleteRecord.DeleteRecordChecks>();
        services.AddScoped<Dynamic.RecordService.Commands.DeleteRecord.DeleteSourceDisclosure>();
        services.AddScoped<Dynamic.RecordService.Deleted.DeletedRetention>();
        services.AddScoped<Dynamic.RecordService.Deleted.DeletedRecordGate>();
        services.AddScoped<Dynamic.RecordService.Deleted.DeletedBatchPresenter>();
        services.AddScoped<Dynamic.RecordService.Deleted.RestoreChecks>();
        services.AddScoped<Dynamic.McpService.Writes.McpWriteScope>();
        services.AddScoped<Dynamic.McpService.Writes.IMcpWriteScope>(sp => sp.GetRequiredService<Dynamic.McpService.Writes.McpWriteScope>());
        services.AddScoped<Dynamic.McpService.Confirmations.IMcpConfirmationScope>(sp =>
            sp.GetRequiredService<Dynamic.McpService.Confirmations.McpConfirmationScope>());
        services.AddScoped<Dynamic.McpService.McpUsage>();
        // 速率與名額保留跨請求共用（單一實例記憶體，判斷 13）
        services.AddSingleton<Dynamic.McpService.Tools.McpRateGate>();
        services.AddScoped<Dynamic.ApprovalService.ApproverResolver>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalWriteContext>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalGate>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalTransitionRunner>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalTaskFactory>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalNotifier>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalHandover>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalGraphEngine>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalEngine>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalApprover>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalActionSupport>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalReader>();
        services.AddScoped<ApprovalHiddenFields>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalReadGrant>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalNotifyAudience>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalNotifyComposer>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalGraphBatchConversion>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalAlert>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalSubmitEligibility>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalPreviewer>();
        services.AddScoped<Dynamic.ApprovalService.ApprovalBackstopStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.ApprovalService.ApprovalBackstopStage>());
        // 轉換數量重驗（pb1 TD-03）：Order 9，排在既有 Order 9 後盾之後；只讀不寫、不依賴同層結果，同值順序不影響結果
        services.AddScoped<Dynamic.ConversionService.ConversionQuantityStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.ConversionService.ConversionQuantityStage>());
        // s2f 逐列容許比例的範圍守衛（Order 9，只讀不寫）
        services.AddScoped<Dynamic.ConversionService.TolerancePercentStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.ConversionService.TolerancePercentStage>());
        // s2e-a 追溯守衛（Order 7）：下游擋上游取消與刪除、鎖定上游擋下游
        services.AddScoped<Dynamic.TraceService.TraceGraph>();
        services.AddScoped<Dynamic.TraceService.TraceMessages>();
        services.AddScoped<Dynamic.TraceService.TraceGuardStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.TraceService.TraceGuardStage>());
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.ConversionService.HeaderSameStage>();
        services.AddScoped<Common.Behaviors.IWriteStage, Dynamic.ConversionService.HeaderSameBackstopStage>();
        // s2e-a 履約欄位（Order 9）：請求範圍的人工輸入與快照，兩個 Order 9 階段（履約、轉換數量）共用，不靠執行順序
        services.AddScoped<Dynamic.TraceService.TraceTotalInputs>();
        services.AddScoped<Dynamic.TraceService.TraceTotalActivity>();
        services.AddScoped<Dynamic.TraceService.TraceTotalCalculator>();
        services.AddScoped<Dynamic.TraceService.TraceTotalSnapshot>();
        services.AddScoped<Dynamic.TraceService.PriorValues>();
        services.AddScoped<Dynamic.TraceService.TraceTotalRecompute>();
        services.AddScoped<Dynamic.TraceService.TraceTotalStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.TraceService.TraceTotalStage>());
        // s2e-b1 自動轉移（Order 10）：單筆授權、歷程來由、共用執行器（Stage 與管線外的整批重算都用）
        services.AddScoped<Dynamic.WorkflowService.Auto.AutoTransitionGrant>();
        services.AddScoped<Dynamic.RecordService.HistoryCause>();
        services.AddScoped<Dynamic.WorkflowService.Auto.AutoTransitionExecutor>();
        services.AddScoped<Dynamic.WorkflowService.Auto.AutoTransitionStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.WorkflowService.Auto.AutoTransitionStage>());
        services.AddScoped<Dynamic.ApprovalService.ApprovalLockService>();
        services.AddScoped<Dynamic.WorkflowService.WorkflowApprovals>();
        services.AddScoped<Dynamic.TaskService.TaskRecordStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.TaskService.TaskRecordStage>());
        services.AddScoped<Dynamic.TaskRuleService.TaskRuleStage>();
        services.AddScoped<Common.Behaviors.IWriteStage>(sp => sp.GetRequiredService<Dynamic.TaskRuleService.TaskRuleStage>());
        return services;
    }
}
