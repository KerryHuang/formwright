import type { DataScope, Privileges,
  AccountEmail, AccountSecurity, LoginResult, TwoFactorProof, TwoFactorSetup, AdminGroup, AdminUser, MailOutboxPage, AttachmentSettings, PrintTemplateDefinition, PrintTemplateOption, UploadedAttachment, DeleteCheck, DeleteTargetRef, AdminUserCreate, AdminUserUpdate, AuthOptions, AuthUser, ConditionNode, ConvertBody, ConvertedRecord, Conversion, ConversionGroupOptions, ConversionWhereSource, DesignerField, DetailRowPayload, DynamicRecord, EntitySummary, FieldConfig, FieldType, Group, GroupImpact, I18nText, LightPage, LineOptionPage, ListView, Me, MenuItem, ModuleDetail, ModulePermissions, ModuleSchema, RecordConversion,
  ImportPreview, ImportResult, PagedResponse, RecordAmendment, RecordHistoryEntry, RelatedTab, Rule, RollupSource, AnnotationEligibility, SystemPrivileges, User, ViewSort, Workflow, WorkflowResponse, RowPreview, RowPreviewBody,
} from 'src/domain/dynamic/types';
import type {
  AdminDashboardDetail, AdminDashboardItem, CardResult, DashboardCard, DashboardDetail, DashboardLayout, DashboardList,
} from 'src/domain/dynamic/dashboard-types';
import type {
  CatalogModule, DrillResult, ModuleCatalog, ReportDatasetItem, ReportDateRange, ReportDefinition, ReportDetail, ReportItem, ReportResult, ReportRunFilter, ReportShareTarget, StatementDrill,
} from 'src/domain/dynamic/report-types';
import type { AvailabilityHint, AvailabilityQuery, AvailabilityReport, AvailableAmount, SuggestionResponse } from 'src/domain/dynamic/availability';
import type { PlanScheduleInput, PlanSetting, PlanSettings } from 'src/domain/dynamic/plan-types';
import type { MeTheme, SiteThemeInput, ThemeChoice, ThemeDefaults } from 'src/domain/theme/theme-model';
import type { LogoVariant } from 'src/services/theme/brand-logo';
import type { Department, DepartmentInput, OrganizationPerson } from 'src/domain/dynamic/organization';
import type { CheckDefinition, LedgerBody, LedgerConfig, LedgerPoliciesBody, ModuleCheck, ModuleEvent, RecordEffects, RecordLedger } from 'src/domain/dynamic/events-ledger';
import type {
  NotificationList, RecordTasks, TaskCapabilities, TaskComment, TaskCounts, TaskDetail, TaskInput, TaskListFilter, TaskListTab, TaskPage, TaskPatch,
  TaskUpdateResult,
} from 'src/domain/dynamic/task-types';
import type {
  ApprovalActionResult, ApprovalBox, ApprovalInboxFilter, ApprovalListFilter, ApprovalInboxItem, ApprovalPreview, ApproveBody, RecordApproval, RejectBody,
  SubmitApprovalBody, SubmitApprovalResult, TransferBody, WithdrawBody, CancelBody, ReassignBody, AddSignBody, ApprovalDelegate, ApprovalDelegateBody, MyApprovalDelegate,
} from 'src/domain/dynamic/approval-types';
import type { ApprovalDraftPreviewBody, ApprovalFlow, ApprovalFlowDraftInput, ApprovalFlowInput, ApprovalFlowPublishResult, ApprovalFlowValidation } from 'src/domain/dynamic/approval-flow-types';
import type {
  BoardColumnPage, BoardSource, GanttSource, TaskBoardConfig, TaskBoardData, TaskGanttData, TaskMoveBody, TaskMoveResult, TaskScheduleBody,
  TaskScheduleResult, TaskViewConfig, TaskViewDetail, TaskViewKind, TaskViewList, TaskViewShareKind, TaskViewShareTargets,
} from 'src/domain/dynamic/task-board-types';
import type { TaskRule, TaskRuleInput } from 'src/domain/dynamic/task-rule-draft';
import type { ApplyLocalePackResult, DesignScopes, LocaleAdminList, LocalePackReportData, LocaleTemplateOptions } from 'src/domain/dynamic/locale-pack-types';
import type {
  McpCreateBody, McpInfo, McpOAuthApproveBody, McpOAuthInspect, McpOAuthRedirect, McpToken, McpTokenCall, McpTokenCreated, McpTokenKind,
} from 'src/domain/mcp/mcp-types';
import type { DataFeed } from 'src/domain/dynamic/data-feed-types';
import type { DeletedBatch, DeletedBatchPreview, RestoreResult } from 'src/domain/dynamic/deleted-records';
import type { ExplodeResult } from 'src/domain/dynamic/structure';
import type { RecordBoard, RecordBoardConfig, RecordBoardPage, RecordBoardQuery, ViewDisplay } from 'src/domain/dynamic/record-board';
import type { PeriodLockDefinition, PeriodLockHistoryPage, PeriodLockList, PeriodLockPreview } from 'src/domain/dynamic/period-lock-types';
import type { CalendarDayKind, CalendarImportResult, WorkCalendar, WorkScheduleInput } from 'src/domain/dynamic/work-calendar-types';
import type { EffectivePolicies, ModulePolicy, PolicyValue, SystemPolicy } from 'src/domain/dynamic/policy-types';
import type {
  AuditAction, AuditDetail, AuditFilter, AuditList, HealthCheckConfig, HealthCheckState, HealthCheckUpdate, HealthResults, IncidentDetail, IncidentFilter,
  BackupOverview, BackupRun, IncidentList, IncidentSummary, MailSettings, MailSettingsInput, MailTestResult, OpsCenterStatus, OpsOverview, SentLogDetail, SentLogList, SmtpChannel, SmtpChannelInput,
} from 'src/domain/ops/ops-types';
import { http, throwIfBlobError, type WarningContext } from './http';
import {
  normalizeBoard, normalizeBoardPage, normalizeGantt, normalizeMoveResult, normalizeScheduleResult, normalizeShareTargets, normalizeViewDetail,
  normalizeViewList, normalizeNotificationList, normalizeRecordTasks, normalizeTaskCapabilities, normalizeTaskComment, normalizeTaskDetail, normalizeTaskPage,
  normalizeTaskRule, normalizeTaskUpdate,
} from './task-normalize';

/** Request config for write calls: the key makes a retried request take effect once (server: Dynamic_Operation). */
const idem = (key?: string) => (key ? { headers: { 'Idempotency-Key': key } } : undefined);

const deletePath = (t: DeleteTargetRef) =>
  t.kind === 'module' ? `/modules/${encodeURIComponent(t.key)}` : `/${t.kind}s/${t.id}`;

export interface ModuleSummary {
  id: number;
  key: string;
  programCode: string;
  name: I18nText;
  icon?: string;
  section?: I18nText;
  titleFieldId?: number;
  status: string;
  version: number;
  kind?: 'standalone' | 'extension';
  hostEntityKey?: string;
  detailOf?: string;
  subjectPersonFieldId?: number | null;
  subjectDepartmentFieldId?: number | null;
  /** 所屬積木包名稱，只有清單帶；自己設計的模組沒有。 */
  appName?: I18nText;
}

export interface TemplateFieldSummary {
  code: string;
  label: I18nText;
  type: string;
  locked: boolean;
  /** Qualified `<module>.<field>`. */
  dependsOn: string[];
}
export interface TemplateModuleSummary {
  code: string;
  key: string;
  name: I18nText;
  detailOf?: string;
  fields: TemplateFieldSummary[];
}
export interface TemplateSummary {
  key: string;
  name: I18nText;
  description?: I18nText;
  source: 'builtIn' | 'imported';
  modules: TemplateModuleSummary[];
}
export interface AppRequirement { id: string; modules: string[] }
export interface AppPackageSummary {
  id: string;
  version: string;
  name: I18nText;
  description?: I18nText;
  icon?: string;
  vendor?: string;
  source: 'builtIn' | 'imported';
  /** Package kind from the API; templates are listed in their own section and never get an update hint. */
  kind: 'app' | 'template';
  requires: { apps: AppRequirement[] };
  groups: { code: string; name: I18nText }[];
  modules: TemplateModuleSummary[];
  /** Status of the opened app made from this package; null when never opened. */
  status: 'Open' | 'Closed' | null;
  /** Import only: re-importing a shared master merges into it; warnings list what was kept, renamed or not merged. */
  merged?: boolean;
  warnings?: string[];
  /** Set when the opened (or closed) app or a shared master it uses has a newer candidate package. */
  upgrade?: AppUpgradeHint | null;
}

export interface AppUpgradeHint {
  /** Null when only a shared master has a new version. */
  toVersion: string | null;
  masters: { id: string; toVersion: string }[];
}

export interface UpgradeProperty {
  name: string;
  locale: string | null;
  base: unknown;
  new: unknown;
  current: unknown;
  result: string;
}

export interface AttachedPermission {
  groupId: number;
  groupName: string;
  effect: string;
  grants: boolean;
  scope?: string | null;
}

export type UpgradeCategory = 'newOnly' | 'customerOnly' | 'both' | 'added' | 'customerDeleted' | 'removedInNew'
  | 'excludedAtOpen' | 'skippedBefore' | 'noBaseline' | 'unmatched';

export interface UpgradeImpact { code: string; count?: number | null; detail?: string | null }

export interface UpgradeItem {
  id: string;
  section: string;
  module: string | null;
  label: I18nText | null;
  category: UpgradeCategory;
  defaultSelected: boolean;
  applicable: boolean;
  reason: string | null;
  dependsOn: string[];
  properties: UpgradeProperty[];
  attachedPermissions: AttachedPermission[];
  /** 現況是否已有這個物件（沒有基準時用來判斷套用會不會取代客戶改過的內容）。 */
  inCurrent: boolean;
  /** reason 是 affectsData 時，沒有值的記錄數（§6.4、A12b）。 */
  affectedRecords?: number | null;
  /** 給原因文字代入的補充（workflowInvalid 的驗證訊息等，套件更新設計 §9.6.4）。 */
  detail?: string | null;
  /** 不擋、只說明的影響（§9.6.4）。 */
  impacts?: UpgradeImpact[] | null;
}

export interface UpgradeGroup {
  code: string;
  name: I18nText;
  reason: 'new' | 'stale' | 'skipped';
  choice: { mode: string; groupId?: number | null };
}

export interface UpgradeMasterPreview {
  id: string;
  name: I18nText;
  fromVersion: string;
  toVersion: string;
  hasBaseline: boolean;
  groups: UpgradeGroup[];
  items: UpgradeItem[];
  counts: Record<string, number>;
}

export interface UpgradeGroupChoice { mode: 'map' | 'create' | 'skip'; groupId?: number | null }
export interface UpgradeBody {
  groupMap?: Record<string, UpgradeGroupChoice>;
  moduleKeys?: Record<string, string>;
  /** Group mapping per shared master updated along (master id → code → choice; §9.6.3). */
  masterGroupMap?: Record<string, Record<string, UpgradeGroupChoice>>;
}
/** `masters`: ticked item ids per shared master (master id → item ids without the `master:` prefix; §9.6.3, T35). */
export interface UpgradeApplyBody extends UpgradeBody { token: string; items: string[]; masters?: Record<string, string[]> }

export interface UpgradePreview {
  app: string;
  name: I18nText;
  fromVersion: string;
  toVersion: string;
  hasBaseline: boolean;
  token: string;
  canApply: boolean;
  blockers: { code: string; detail?: string | null }[];
  groups: UpgradeGroup[];
  keyConflicts: { moduleCode: string; key: string }[];
  items: UpgradeItem[];
  counts: Record<string, number>;
  masters: UpgradeMasterPreview[];
  warnings: string[];
  vendor?: string | null;
  /** Shared master access from new contributions that would not be applied (existing contributions show it on the item's reason). */
  masterNotApplied?: MasterNotApplied[];
}
export interface AppModuleInfo { code: string; key: string; id: number; name: I18nText; status: string }
export interface AppInfo {
  key: string;
  name: I18nText;
  icon?: string;
  kind: 'app' | 'master' | 'template';
  packageVersion: string;
  status: 'Open' | 'Closed';
  rowVersion: string;
  modules: AppModuleInfo[];
  /** Open apps that depend on it. */
  dependents: string[];
  /** Self-built modules whose fields reference it (warning only). */
  unaffiliatedReferrers: string[];
  warnings: string[];
  /** Open response only: approval sources replaced because their group was skipped (not repeated in warnings). */
  approvalSubstitutions?: ApprovalSubstitution[];
  /** Open and upgrade responses only: shared master access that was not applied. */
  masterNotApplied?: MasterNotApplied[];
  /** Upgrade response only: fields moved to another integration and what now reads them (same codes as the preview impacts). */
  fieldMoves?: UpgradeImpact[];
}
export interface AppIntegrationInfo {
  code: string;
  name: I18nText;
  enabled: boolean;
  installed: boolean;
  status: 'Disabled' | 'Waiting' | 'Active' | 'Suspended' | 'Held' | 'Blocked';
  /** Human-readable reason, prefixed with a machine code ("waiting: …"). */
  reason?: string | null;
  onPartnerClosed: 'skip' | 'block';
  partners: AppRequirement[];
  /** Events whose missed records can be caught up (GET apps/{key} only). */
  catchUp: { event: string; name: I18nText }[];
  /** Fields that still seem to read the old source, one sentence each (GET apps/{key} only, #598). */
  notices?: string[];
  /** Events whose amendment notice can be adjusted and who gets it now: declared by the package, or set by the customer even if the current version no longer declares it. No groups means nobody (GET apps/{key} only, #576). */
  notifyEvents: AppIntegrationNotifyEvent[];
}
/** token：目前設定的版本，調整時帶回去；之後有人改過就回 409（integrationNotifyStale）。 */
export interface AppIntegrationNotifyEvent { event: string; name: I18nText; groups: { id: number; name: I18nText }[]; token: string }
/** GET apps/{key}（積木包詳細頁，階段 5 設計 §9）。 */
export interface AppDetail extends AppInfo {
  formatVersion: number;
  source: 'builtIn' | 'imported';
  requires: { apps: AppRequirement[]; entities: string[]; masters: AppRequirement[] };
  integrations: AppIntegrationInfo[];
  upgrade?: AppUpgradeHint | null;
}
export interface CatchUpCandidates { items: { id: number; title?: string | null }[]; hasMore: boolean; next?: number | null }

/** GET app-group-maps/{key}（不在 apps 底下：代號可以是 packages，會撞到 apps/packages/{id}）；available 為 false 代表沒有套件內容可以算（範本、更新功能上線前開啟的）。 */
export interface AppGroupMap { available: boolean; groups: AppGroupMapRow[] }
export interface AppGroupMapRow {
  code: string;
  name: I18nText;
  status: 'mapped' | 'unmapped' | 'missing';
  groupId?: number | null;
  groupName?: I18nText | null;
  /** Approval sources covered by fallback approvers because the group was skipped on open. */
  substitutions: ApprovalSubstitution[];
}
export interface GroupMapTarget { mode: 'map' | 'create'; groupId?: number; name?: string }
type FieldGrant = 'visible' | 'hidden' | 'readOnly';
/** afterReopen：積木包關閉中，這些動作要等重新開啟才生效。 */
export interface GroupMapChange { added: boolean; actions: (keyof Privileges)[]; before: DataScope[]; after: DataScope[]; afterReopen?: boolean }
/** 調整對應的預覽與套用結果：只列會新增或放寬的項目，由伺服器計算。 */
export interface GroupMapPreview {
  token: string;
  group: string;
  groupName: I18nText;
  currentGroupId?: number | null;
  currentGroupName?: I18nText | null;
  targetGroupId?: number | null;
  targetGroupName: I18nText;
  modules: { moduleKey: string; moduleName: I18nText; changes: GroupMapChange[] }[];
  fields: { moduleKey: string; moduleName: I18nText; fieldId: number; fieldName: I18nText; before?: FieldGrant | null; after: FieldGrant }[];
  options: { moduleKey: string; moduleName: I18nText; optionId: number; fieldName: I18nText; optionName: I18nText }[];
  notApplied: GroupMapNotApplied[];
  skipped: { kind: 'module' | 'field' | 'option'; code: string; name?: I18nText | null }[];
  substitutions: ApprovalSubstitution[];
}
export interface GroupMapNotApplied {
  /** access：這個模組的動作與範圍整組不給，actions 是積木包給的動作、wanted 是範圍。 */
  kind: 'access' | 'field' | 'option'; moduleKey: string; moduleName: I18nText; name?: I18nText | null; wanted?: string | null;
  actions?: (keyof Privileges)[] | null;
  /** access：積木包給了幾種彼此無法比較的範圍時逐一列出，這時 wanted 是 null。 */
  scopes?: DataScope[] | null;
  reason: 'wouldTighten' | 'wouldExceed' | 'notComparable' | 'fieldExposed' | 'protected' | 'managed';
}
/** 開啟或更新時，套件對共用主檔的權限裡沒有套用的一項；groupId 是 null 代表這次才要建立的群組。 */
export interface MasterNotApplied { groupId: number | null; groupName: I18nText; item: GroupMapNotApplied }
/** A skipped group in an approval flow, now covered by the flow's fallback approvers or the policy default. */
export interface ApprovalSubstitution {
  flow: string;
  flowName: I18nText;
  /** Key of the module the flow belongs to (final key after any rename), for the flow designer link. */
  moduleKey: string;
  /** Null when the skipped group was in the flow's fallback approvers. */
  stage?: string | null;
  stageName?: I18nText | null;
  group: string;
  groupName: I18nText;
  /** notify: a notify node's recipient group; that group is dropped (replacedBy 'skipped') and the node is removed when no recipients remain. */
  kind: 'approvers' | 'candidates' | 'fallback' | 'notify';
  replacedBy: 'flowFallback' | 'policyDefault' | 'skipped';
}
export interface ClearedField { moduleKey: string; field: string; count: number }
/** GET apps/{key}/delete-check：刪除會動到什麼；擋下與否由後端判斷，前端只呈現。 */
export interface AppDeleteCheck extends DeleteCheck {
  clearedValues: number;
  /** DELETE 要帶回的 purged：軟刪除記錄筆數加共用主檔上清除的欄位值筆數。 */
  purgedTotal: number;
  cleared: ClearedField[];
  orphaned: ClearedField[];
  reports: { id: number; name: string }[];
}
export interface CloseAppResult { app: AppInfo; closed: string[]; warnings: string[] }
export interface MissingDependency { kind: string; appId?: string; moduleCode?: string; entity?: string; reason: string }
export interface OpenPreview {
  errors: string[];
  keyConflicts: { moduleCode: string; key: string }[];
  hostEntityConflicts: string[];
  missingDependencies: MissingDependency[];
  groups: GroupSuggestion[];
  warnings: string[];
  canOpen: boolean;
  /** Shared masters handled along with it, in dependency order; only `open` ones bring groups to map. */
  masters?: { id: string; name: I18nText; action: 'open' | 'reopen' | 'bind'; groups: GroupSuggestion[] }[];
  /** Master symbols the package uses that the master no longer has (blocks opening). */
  unbound?: string[];
  /** Approval sources whose group would be skipped and replaced by fallback approvers. */
  approvalSubstitutions?: ApprovalSubstitution[];
  /** Fields this open would create marked "hide from AI" (name i18n design §8.1, §24); `field` is the qualified field name. */
  aiExcludedFields?: { field: string; module: I18nText; label: I18nText }[];
  /** Shared master access that would not be applied, with the reason. */
  masterNotApplied?: MasterNotApplied[];
}
export interface GroupSuggestion { code: string; name: I18nText; suggestion: 'map' | 'create' | 'skip'; suggestedGroupId?: number }
export type GroupMap = Record<string, { mode: 'map' | 'create' | 'skip'; groupId?: number }>;
export interface OpenAppBody {
  moduleKeys?: Record<string, string>;
  excludeFields?: string[];
  groupMap?: GroupMap;
  /** Group mapping for each master opened along with it (master id → its group mapping). */
  masters?: Record<string, GroupMap>;
  locale?: string;
}

export interface InstantiateBody {
  modules: { code: string; key?: string; name?: I18nText }[];
  excludeFields: string[];
}
export interface InstantiateResult {
  modules: { code: string; key: string; id: number }[];
  warnings: string[];
}

export interface DemoDataStatus {
  state: 'notGenerated' | 'running' | 'generated' | 'conflict' | 'failed';
  conflicts: string[];
  message?: string;
  startedAt?: string;
  finishedAt?: string;
  done: number;
  total: number;
}

export interface PagedRecordsQuery {
  currentPage: number;
  pagesSize: number;
  /** Serialized ConditionNode (see serializeFilter). */
  filter?: string;
  sort?: ViewSort[];
  q?: string;
  /** System filter of the list (approval design §13.4.1): has an open approval instance / has none. Absent = no filter. */
  approval?: ApprovalListFilter;
  /** 檢視選項「只看我負責的」：只看記錄主體（資料範圍依據）是自己的。 */
  mineOnly?: boolean;
}

export interface ViewBody {
  name: I18nText;
  columns: number[];
  filter?: ConditionNode | null;
  sort: ViewSort[];
  isDefault: boolean;
  /** 省略＝清單；看板時 columns 傳空陣列、config 必填（階段 5 設計 §6.5）。 */
  display?: ViewDisplay;
  config?: RecordBoardConfig | null;
  /** 「只看我負責的」；PUT 不送＝維持原值。 */
  mineOnly?: boolean;
}

export type ExportQuery = Omit<PagedRecordsQuery, 'currentPage' | 'pagesSize'>;

/** Content-Disposition file name; filename* (RFC 5987) wins over the plain one. */
function dispositionFileName(header: string | undefined): string | undefined {
  const star = /filename\*\s*=\s*(?:UTF-8|utf-8)''([^;]+)/.exec(header ?? '')?.[1];
  if (star) {
    try { return decodeURIComponent(star.trim()); } catch { /* fall through to the plain name */ }
  }
  return /filename\s*=\s*"?([^";]+)"?/.exec(header ?? '')?.[1]?.trim();
}

const importForm = (file: File) => {
  const body = new FormData();
  body.append('file', file);
  return body;
};

export type RecordValues = Record<string, unknown>;
export type DetailsPayload = Record<string, DetailRowPayload[]>;
const data = <T>(r: { data: T }) => r.data;

/** 部門篩選只在有選部門時送；includeSubDepartments 跟著部門一起送。 */
const departmentBody = (f?: ReportRunFilter) =>
  f && f.departmentIds.length ? { departmentIds: f.departmentIds, includeSubDepartments: f.includeSubDepartments } : {};
/** 匯出是 GET：期間用 rangeKind、rangeN，部門用重複的 departmentIds（paramsSerializer indexes: null）。 */
const exportParams = (f?: ReportRunFilter) => ({
  ...(f?.range ? { rangeKind: f.range.kind, ...(f.range.n != null ? { rangeN: f.range.n } : {}) } : {}),
  ...(f && f.departmentIds.length ? { departmentIds: f.departmentIds, includeSubDepartments: f.includeSubDepartments } : {}),
});

const boardSourceBody = (s: BoardSource) => ({ viewId: s.viewId ?? null, config: s.config ?? null });
/** The server omits null properties; roots and vacant managers come back without parentId / managerUserId. */
const withNulls = (d: Department): Department => ({ ...d, parentId: d.parentId ?? null, managerUserId: d.managerUserId ?? null });

/** 匯出時缺繁中而補值的名稱，依種類分組；kind 對應 ui.json 的 apps.exportFill.kind。 */
export interface ExportNameFillGroup { kind: string; names: string[] }
export interface AppExportWarnings { warnings: string[]; nameFills: ExportNameFillGroup[]; otherWarnings: string[] }

/** PATCH modules/{key} 的主體：沒帶的鍵不改，null 代表清除。 */
export interface ModulePatch {
  name?: I18nText;
  icon?: string | null;
  section?: I18nText | null;
  titleFieldId?: number | null;
  titleTemplate?: string | null;
  tasksEnabled?: boolean;
}
/** 模組設定存檔等回應的上限（網路參數，判斷請求掛住）。 */
export const MODULE_SAVE_TIMEOUT_MS = 30_000;

/** 設計匯出的共用下載；標頭只帶警告筆數。 */
async function getBlobFile(url: string, fallbackName: string) {
  const r = await http.get<Blob>(url, { responseType: 'blob', validateStatus: () => true });
  await throwIfBlobError(r);
  return {
    blob: r.data,
    fileName: dispositionFileName(r.headers['content-disposition']) ?? fallbackName,
    warningCount: Number(r.headers['x-export-warning-count'] ?? 0),
  };
}

/** One function per backend endpoint; names are the Task 10 Request names without the `Request` suffix. */
/** line-options rows (id, label, pickerFields) become picker items (empty values skipped); records/light pages pass through. */
function toLightPage(page: LightPage | LineOptionPage): LightPage {
  return {
    ...(page.reason && { reason: page.reason }),
    total: page.total,
    items: page.items.map((i) => ('label' in i ? { key: i.id, title: [i.label, ...Object.values(i.fields ?? {})].filter(Boolean).join(' · ') } : i)),
  };
}

export const dynamicApi = {
  getModules: () => http.get<ModuleSummary[]>('/modules').then(data),
  getModule: (key: string) => http.get<ModuleDetail>(`/modules/${key}`).then(data),
  createModule: (body: { key: string; name: I18nText; icon?: string; section?: I18nText; kind?: 'standalone' | 'extension'; hostEntityKey?: string }) =>
    http.post<ModuleSummary>('/modules', body).then(data),
  /** 模組設定部分更新（#162）。逾時只設在這支：請求掛住時放行後面排隊的存檔。 */
  patchModule: (key: string, patch: ModulePatch) =>
    http.patch<ModuleSummary>(`/modules/${key}`, patch, { timeout: MODULE_SAVE_TIMEOUT_MS }).then(data),
  /** 設定資料範圍依據；只有「權限設定」持有者或系統管理員（否則 403）。 */
  setModuleSubject: (key: string, body: { personFieldId: number | null; departmentFieldId: number | null }) =>
    http.put<ModuleDetail>(`/modules/${key}/subject`, body).then(data),
  activateModule: (key: string) => http.post<void>(`/modules/${key}/activate`).then(data),
  deactivateModule: (key: string) => http.post<void>(`/modules/${key}/deactivate`).then(data),

  deleteCheck: (t: DeleteTargetRef) => http.get<DeleteCheck>(`${deletePath(t)}/delete-check`).then(data),
  /** purged：預檢回報、使用者已確認的軟刪除記錄筆數；與交易內重算的不符時後端回 409。 */
  deleteTarget: (t: DeleteTargetRef, purged: number) => http.delete(deletePath(t), { params: { purged } }).then(data),
  addBlock: (key: string, label: I18nText) => http.post(`/modules/${key}/blocks`, { label }).then(data),
  updateBlock: (id: number, body: { label: I18nText; collapsed: boolean; columns: number }) => http.put(`/blocks/${id}`, body).then(data),
  addField: (key: string, body: { blockId: number; type: FieldType; label: I18nText; config: FieldConfig; excludeFromAi?: boolean }) =>
    http.post<DesignerField>(`/modules/${key}/fields`, body).then(data),
  updateField: (id: number, body: { type: FieldType; label: I18nText; config: FieldConfig; blockId: number; excludeFromAi?: boolean }) =>
    http.put<DesignerField>(`/fields/${id}`, body).then(data),
  setFieldStatus: (id: number, status: 'active' | 'inactive') => http.put(`/fields/${id}/status`, { status }).then(data),
  reorderFields: (blockId: number, fieldIds: number[]) => http.put(`/blocks/${blockId}/field-order`, { fieldIds }).then(data),
  addOption: (fieldId: number, body: { label: I18nText; color?: string }) =>
    http.post(`/fields/${fieldId}/options`, body).then(data),
  updateOption: (id: number, body: { label: I18nText; color?: string; active: boolean }) =>
    http.put(`/options/${id}`, body).then(data),

  rollupSources: (key: string) => http.get<RollupSource[]>(`/modules/${key}/rollup-sources`).then(data),
  /** 欄位能不能設為「入帳後仍可補」與不能的原因（fl1 D-11）；新欄位不帶 fieldId，只依型別與模組判斷。 */
  annotationEligibility: (key: string, type: FieldType, fieldId?: number) =>
    http.get<AnnotationEligibility>(`/modules/${key}/annotation-eligibility`, { params: { type, ...(fieldId ? { fieldId } : {}) } }).then(data),
  /** `recordId` asks for the temporary read path of an open approval task; the server only uses it when plain Read is missing. */
  getModuleSchema: (key: string, recordId?: number) =>
    http.get<ModuleSchema>(`/modules/${key}/schema`, recordId === undefined ? undefined : { params: { recordId } }).then(data),
  getPreviewSchema: (key: string) => http.get<ModuleSchema>(`/modules/${key}/schema/preview`).then(data),
  getUsers: () => http.get<User[]>('/users').then(data),
  getGroups: () => http.get<Group[]>('/groups').then(data),
  getAdminUsers: () => http.get<AdminUser[]>('/admin/users').then(data),
  createUser: (body: AdminUserCreate) => http.post('/admin/users', body).then(data),
  updateUser: (id: string, body: AdminUserUpdate) => http.put(`/admin/users/${encodeURIComponent(id)}`, body).then(data),
  setUserSystemPrivileges: (id: string, body: SystemPrivileges) =>
    http.put<SystemPrivileges>(`/admin/users/${encodeURIComponent(id)}/system-privileges`, body).then(data),
  resetUserPassword: (id: string, password: string) =>
    http.post(`/admin/users/${encodeURIComponent(id)}/reset-password`, { password }).then(data),
  setUserEmail: (id: string, email: string | null) => http.put<AccountEmail>(`/admin/users/${encodeURIComponent(id)}/email`, { email }).then(data),
  resendUserEmail: (id: string) => http.post(`/admin/users/${encodeURIComponent(id)}/email/resend`).then(() => undefined),
  resetUserTwoFactor: (id: string) => http.post(`/admin/users/${encodeURIComponent(id)}/reset-two-factor`).then(() => undefined),
  sendResetLink: (id: string) => http.post(`/admin/users/${encodeURIComponent(id)}/send-reset-link`).then(() => undefined),
  setUserActive: (id: string, active: boolean) =>
    http.post(`/admin/users/${encodeURIComponent(id)}/${active ? 'activate' : 'deactivate'}`).then(data),
  getAdminGroups: () => http.get<AdminGroup[]>('/admin/groups').then(data),
  createGroup: (body: { name: string; locale: string }) => http.post<AdminGroup>('/admin/groups', body).then(data),
  renameGroup: (id: number, body: { name: string; locale: string }) => http.put<AdminGroup>(`/admin/groups/${id}`, body).then(data),
  setGroupMembers: (id: number, body: { userIds: string[] }) => http.put(`/admin/groups/${id}/members`, body).then(data),
  setGroupSystemPrivileges: (id: number, body: SystemPrivileges) =>
    http.put<SystemPrivileges>(`/admin/groups/${id}/system-privileges`, body).then(data),
  getGroupImpact: (id: number) => http.get<GroupImpact>(`/admin/groups/${id}/impact`).then(data),
  deleteGroup: (id: number) => http.delete(`/admin/groups/${id}`).then(data),
  getDepartments: () => http.get<Department[]>('/departments').then(data).then((list) => list.map(withNulls)),
  getOrganizationPeople: () => http.get<OrganizationPerson[]>('/departments/people').then(data),
  createDepartment: (body: DepartmentInput) => http.post<Department>('/departments', body).then(data).then(withNulls),
  updateDepartment: (id: number, body: DepartmentInput) => http.put<Department>(`/departments/${id}`, body).then(data).then(withNulls),
  deleteDepartment: (id: number) => http.delete(`/departments/${id}`).then(data),
  setUserDepartment: (userId: string, departmentId: number | null) =>
    http.put(`/admin/users/${encodeURIComponent(userId)}/department`, { departmentId }).then(data),
  getModulePermissions: (key: string) => http.get<ModulePermissions>(`/modules/${key}/permissions`).then(data),
  saveModulePermissions: (key: string, body: ModulePermissions) =>
    http.put<ModulePermissions>(`/modules/${key}/permissions`, body).then(data),
  getRules: (key: string) => http.get<Rule[]>(`/modules/${key}/rules`).then(data),
  putRules: (key: string, rules: Rule[]) => http.put<Rule[]>(`/modules/${key}/rules`, { rules }).then(data),
  getWorkflow: (key: string) => http.get<WorkflowResponse>(`/modules/${key}/workflow`).then(data),
  putWorkflow: (key: string, body: Workflow) => http.put<WorkflowResponse>(`/modules/${key}/workflow`, body).then(data),
  deleteWorkflow: (key: string) => http.delete(`/modules/${key}/workflow`).then(data),
  getApprovalFlows: (module: string) => http.get<ApprovalFlow[]>('/approval-flows', { params: { module } }).then(data),
  getApprovalFlow: (key: string) => http.get<ApprovalFlow>(`/approval-flows/${encodeURIComponent(key)}`).then(data),
  createApprovalFlow: (module: string, body: ApprovalFlowInput) => http.post<ApprovalFlow>('/approval-flows', body, { params: { module } }).then(data),
  updateApprovalFlow: (key: string, body: ApprovalFlowInput) => http.put<ApprovalFlow>(`/approval-flows/${encodeURIComponent(key)}`, body).then(data),
  deleteApprovalFlow: (key: string) => http.delete(`/approval-flows/${encodeURIComponent(key)}`).then(data),
  /** Draft-only flow (no version yet): the row is created disabled and the body is kept as the draft. */
  createApprovalFlowDraft: (module: string, body: ApprovalFlowDraftInput) =>
    http.post<ApprovalFlow>('/approval-flows/draft', body, { params: { module } }).then(data),
  /** Optimistic lock: the body carries `baseRev` and `baseVersionId` as loaded; 409 `DraftConflict` when they are stale, `force` overwrites. */
  saveApprovalFlowDraft: (key: string, body: ApprovalFlowDraftInput) =>
    http.put<ApprovalFlow>(`/approval-flows/${encodeURIComponent(key)}/draft`, body).then(data),
  discardApprovalFlowDraft: (key: string, baseRev: string | null, force = false) =>
    http.delete<ApprovalFlow>(`/approval-flows/${encodeURIComponent(key)}/draft`, { params: { baseRev: baseRev ?? undefined, force: force || undefined } }).then(data),
  publishApprovalFlow: (key: string, body: ApprovalFlowDraftInput) =>
    http.post<ApprovalFlowPublishResult>(`/approval-flows/${encodeURIComponent(key)}/publish`, body).then(data),
  /** Dry run (nothing is written): `key` is only passed for an existing flow, which makes its current version the "tightened limits only apply later" baseline. */
  validateApprovalFlow: (module: string, key: string | null, body: ApprovalFlowDraftInput) =>
    http.post<ApprovalFlowValidation>('/approval-flows/validate', body, { params: { module, key: key ?? undefined } }).then(data),
  previewApprovalDraft: (module: string, body: ApprovalDraftPreviewBody) =>
    http.post<ApprovalPreview>('/approval-flows/preview', body, { params: { module } }).then(data),
  reorderApprovalFlows: (module: string, toOptionId: number, keys: string[]) =>
    http.put<ApprovalFlow[]>('/approval-flows/order', { module, toOptionId, keys }).then(data),
  getConversions: () => http.get<Conversion[]>('/conversions').then(data),
  createConversion: (body: Conversion) => http.post<Conversion>('/conversions', body).then(data),
  updateConversion: (key: string, body: Conversion) => http.put<Conversion>(`/conversions/${encodeURIComponent(key)}`, body).then(data),
  deleteConversion: (key: string) => http.delete(`/conversions/${encodeURIComponent(key)}`).then(data),
  /** Dropdown fields a conversion's line condition can use, for one source line module (designer). */
  getConversionWhereOptions: (sourceLineModuleKey: string) =>
    http.get<ConversionWhereSource[]>(`/modules/${encodeURIComponent(sourceLineModuleKey)}/conversion-where-options`).then(data),
  /** 設計器「依欄位分組」的候選：來源明細（含經參照一層）與目標表頭欄位。 */
  getConversionGroupOptions: (sourceLineModuleKey: string, targetModuleKey: string) =>
    http.get<ConversionGroupOptions>(`/modules/${encodeURIComponent(sourceLineModuleKey)}/conversion-group-options`, { params: { targetModuleKey } }).then(data),
  getRecordConversions: (id: number) => http.get<RecordConversion[]>(`/records/${id}/conversions`).then(data),
  /** Keys of the target's required header fields that the conversion's copy cannot fill; the user fills them in the dialog. */
  getConversionInputs: (id: number, key: string) =>
    http.get<string[]>(`/records/${id}/conversions/${encodeURIComponent(key)}/inputs`).then(data),
  convertRecord: (id: number, key: string, body: ConvertBody, idempotencyKey?: string) =>
    http.post<ConvertedRecord>(`/records/${id}/conversions/${encodeURIComponent(key)}/convert`, body, idem(idempotencyKey)).then(data),

  getEvents: (sourceModuleKey: string) => http.get<ModuleEvent[]>('/events', { params: { sourceModuleKey } }).then(data),
  createEvent: (body: ModuleEvent) => http.post<ModuleEvent>('/events', body).then(data),
  updateEvent: (key: string, body: ModuleEvent) => http.put<ModuleEvent>(`/events/${encodeURIComponent(key)}`, body).then(data),
  deleteEvent: (key: string) => http.delete(`/events/${encodeURIComponent(key)}`).then(data),
  getChecks: (moduleKey: string) => http.get<ModuleCheck[]>('/checks', { params: { moduleKey } }).then(data),
  createCheck: (body: ModuleCheck) => http.post<ModuleCheck>('/checks', body).then(data),
  updateCheck: (key: string, body: ModuleCheck) => http.put<ModuleCheck>(`/checks/${encodeURIComponent(key)}`, body).then(data),
  deleteModuleCheck: (key: string) => http.delete(`/checks/${encodeURIComponent(key)}`).then(data),
  getLedger: (moduleKey: string) => http.get<LedgerConfig>(`/modules/${moduleKey}/ledger`).then(data),
  putLedger: (moduleKey: string, body: LedgerBody) => http.put<LedgerConfig>(`/modules/${moduleKey}/ledger`, body).then(data),
  deleteLedger: (moduleKey: string) => http.delete(`/modules/${moduleKey}/ledger`).then(data),
  putLedgerPolicies: (moduleKey: string, body: LedgerPoliciesBody) => http.put<LedgerConfig>(`/modules/${moduleKey}/ledger/policies`, body).then(data),
  getAvailability: (allocationKey: string, query: AvailabilityQuery = {}) => {
    const params: Record<string, string> = {};
    if (query.first) params.first = query.first;
    for (const [k, v] of Object.entries(query.where ?? {})) params[`where[${k}]`] = v;
    return http.get<AvailabilityReport>(`/allocations/${allocationKey}/availability`, { params }).then(data);
  },
  getAvailable: (allocationKey: string, dims: (number | null)[]) =>
    http.get<AvailableAmount>(`/allocations/${allocationKey}/available`, { params: { dims: dims.map((d) => d ?? '').join(',') } }).then(data),
  /** 依序建議（s2g5 C-06）：dims 是餘額維度扣掉最後一個，qty 是要分配的量。 */
  getSuggestion: (balanceModuleKey: string, dims: number[], qty: number) =>
    http.get<SuggestionResponse>(`/balances/${balanceModuleKey}/suggest`, { params: { dims: dims.join(','), qty } }).then(data),
  getAvailabilityHints: (lineModuleKey: string) => http.get<AvailabilityHint[]>(`/modules/${lineModuleKey}/availability-hints`).then(data),
  getRecordLedger: (id: number) => http.get<RecordLedger>(`/records/${id}/ledger`).then(data),
  /** Creates the reversing entry; `values` may only override descriptive fields (the server rejects the rest). */
  reverseRecord: (id: number, values: RecordValues, idempotencyKey?: string) =>
    http.post<DynamicRecord>(`/records/${id}/reverse`, { values }, idem(idempotencyKey)).then(data),
  /** 補連動（s2e §4.14）：對這筆記錄補跑一次整合事件；事件鍵取自記錄回應的 catchUp。 */
  catchUpRecord: (id: number, event: string, idempotencyKey?: string) =>
    http.post<unknown>(`/records/${id}/catch-up`, { event }, idem(idempotencyKey)).then(data),
  /** 手動動作（s2g4 C-09）：對這筆記錄執行一次 trigger.on 為 action 的自動動作；事件鍵取自記錄回應的 actions。 */
  runRecordAction: (id: number, event: string) =>
    http.post<unknown>(`/records/${id}/actions/${encodeURIComponent(event)}`).then(data),
  getRecordEffects: (id: number) => http.get<RecordEffects>(`/records/${id}/effects`).then(data),
  getAuthOptions: () => http.get<AuthOptions>('/auth/options').then(data),
  /** 補齊後的扁平介面文字；hash 取回應標頭 X-UI-Hash（實際內容的雜湊，可能和要求的 v 不同：打到還沒換新的另一台）。 */
  getUiMessages: (code: string, v?: string) =>
    http.get<Record<string, string>>(`/i18n/ui/${encodeURIComponent(code)}`, v ? { params: { v } } : undefined)
      .then((r) => ({ hash: String(r.headers['x-ui-hash'] ?? ''), messages: r.data })),
  login: (body: { userId: string; password: string }) => http.post<LoginResult>('/auth/login', body).then(data),
  demoLogin: (userId: string) => http.post<LoginResult>('/auth/demo-login', { userId }).then(data),
  /** 登入第二步（帳號安全設計 §8.3）：驗證碼與復原碼擇一。 */
  twoFactorLogin: (body: { code?: string; recoveryCode?: string; rememberDevice?: boolean; deviceLabel?: string }) =>
    http.post<AuthUser>('/auth/two-factor', body).then(data),
  logout: () => http.post('/auth/logout').then(data),
  changePassword: (body: { oldPassword: string; newPassword: string }) =>
    http.post<AuthUser>('/auth/change-password', body).then(data),
  getMe: () => http.get<Me>('/me').then(data),
  getAccountSecurity: () => http.get<AccountSecurity>('/account/security').then(data),
  setMyEmail: (body: { email: string | null; password: string }) => http.put<AccountEmail>('/account/email', body).then(data),
  resendMyEmail: () => http.post('/account/email/resend').then(() => undefined),
  startTwoFactorSetup: (body: TwoFactorProof) => http.post<TwoFactorSetup>('/account/two-factor/setup', body).then(data),
  enableTwoFactor: (code: string) => http.post<{ recoveryCodes: string[] }>('/account/two-factor/enable', { code }).then(data),
  disableTwoFactor: (body: TwoFactorProof) => http.post('/account/two-factor/disable', body).then(() => undefined),
  /** 取消記住所有裝置（§8.5）：下次在任何裝置登入都要第二步；不登出目前的 session。 */
  clearTrustedDevices: () => http.delete('/account/trusted-devices').then(() => undefined),
  regenerateRecoveryCodes: (body: { password: string; code: string }) =>
    http.post<{ recoveryCodes: string[] }>('/account/two-factor/recovery-codes', body).then(data),
  verifyEmail: (token: string) => http.post('/auth/verify-email', { token }).then(() => undefined),
  /** 忘記密碼：一律 202 與同一個內容（帳號安全設計 §7.2） */
  forgotPassword: (userId: string) => http.post<{ linkMinutes: number }>('/auth/forgot-password', { userId }).then(data),
  checkResetLink: (token: string) => http.post('/auth/reset-password/check', { token }).then(() => undefined),
  resetPasswordByLink: (token: string, newPassword: string) => http.post('/auth/reset-password', { token, newPassword }).then(() => undefined),
  getMenu: () => http.get<MenuItem[]>('/menu').then(data),
  getThemeDefaults: () => http.get<ThemeDefaults>('/theme').then(data),
  saveMyTheme: (c: ThemeChoice) => http.put<MeTheme>('/me/theme', c).then(data),
  saveSiteTheme: (d: SiteThemeInput) => http.put<ThemeDefaults>('/system/theme', d).then(data),
  /** 客戶 Logo（階段 5 設計 §11）：回傳更新後的全站外觀。 */
  uploadBrandLogo: (variant: LogoVariant, file: File) =>
    http.post<ThemeDefaults>('/system/brand/logo', importForm(file), { params: { variant } }).then(data),
  removeBrandLogo: (variant: LogoVariant) => http.delete<ThemeDefaults>('/system/brand/logo', { params: { variant } }).then(data),

  getPagedRecords: (key: string, { currentPage, pagesSize, filter, sort, q, approval, mineOnly }: PagedRecordsQuery) =>
    http.get<PagedResponse<DynamicRecord>>(`/modules/${key}/records/paged`, {
      params: {
        currentPage, pagesSize, filter, q, approval, mineOnly: mineOnly || undefined,
        sortBy: sort?.length ? sort.map((s) => `f_${s.field}`) : undefined,
        sortOrder: sort?.length ? sort.map((s) => s.order) : undefined,
      },
      paramsSerializer: { indexes: null },
    }).then(data),
  createRecord: (key: string, values: RecordValues, hostKey?: string, details?: DetailsPayload, idempotencyKey?: string) =>
    http.post<DynamicRecord>(`/modules/${key}/records`, { values, hostKey, details }, idem(idempotencyKey)).then(data),
  getRecord: (id: number) => http.get<DynamicRecord>(`/records/${id}`).then(data),
  previewRow: (moduleKey: string, body: RowPreviewBody) => http.post<RowPreview>(`/modules/${moduleKey}/rows/preview`, body).then(data),
  getRecordApproval: (id: number) => http.get<RecordApproval>(`/records/${id}/approval`).then(data),
  previewApproval: (id: number, to: number) => http.post<ApprovalPreview>(`/records/${id}/approval/preview`, { to }).then(data),
  submitApproval: (id: number, body: SubmitApprovalBody, key?: string) =>
    http.post<SubmitApprovalResult>(`/records/${id}/approval/submit`, body, idem(key)).then(data),
  approveTask: (taskId: number, body: ApproveBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-tasks/${taskId}/approve`, body, idem(key)).then(data),
  rejectTask: (taskId: number, body: RejectBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-tasks/${taskId}/reject`, body, idem(key)).then(data),
  addSignTask: (taskId: number, body: AddSignBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-tasks/${taskId}/add-sign`, body, idem(key)).then(data),
  transferTask: (taskId: number, body: TransferBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-tasks/${taskId}/transfer`, body, idem(key)).then(data),
  reassignTask: (taskId: number, body: ReassignBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-tasks/${taskId}/reassign`, body, idem(key)).then(data),
  cancelApproval: (instanceId: number, body: CancelBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-instances/${instanceId}/cancel`, body, idem(key)).then(data),
  /** The setting (no delegate when none) with the server's business day. */
  getMyApprovalDelegate: () => http.get<MyApprovalDelegate>('/me/approval-delegate').then(data),
  saveMyApprovalDelegate: (body: ApprovalDelegateBody) => http.put<ApprovalDelegate>('/me/approval-delegate', body).then(data),
  clearMyApprovalDelegate: () => http.delete('/me/approval-delegate').then(() => undefined),
  withdrawApproval: (instanceId: number, body: WithdrawBody, key?: string) =>
    http.post<ApprovalActionResult>(`/approval-instances/${instanceId}/withdraw`, body, idem(key)).then(data),
  getApprovalInbox: (box: ApprovalBox, filter: ApprovalInboxFilter, page: number, size = 20) =>
    http.get<PagedResponse<ApprovalInboxItem>>('/approval-tasks', {
      params: { box, module: filter.module, status: filter.status, from: filter.from, to: filter.to, currentPage: page, pagesSize: size },
    }).then(data),
  /** amendReason：進入變更狀態時的變更原因（s2f §4.2）；其他存檔不帶。 */
  updateRecord: (id: number, values: RecordValues, rowVersion: string, details?: DetailsPayload, idempotencyKey?: string, amendReason?: string) =>
    http.put<DynamicRecord>(`/records/${id}`, { values, rowVersion, details, ...(amendReason !== undefined && { amendReason }) }, idem(idempotencyKey)).then(data),
  getViews: (key: string) => http.get<ListView[]>(`/modules/${key}/views`).then(data),
  createView: (key: string, body: ViewBody & { shared: boolean }) =>
    http.post<ListView>(`/modules/${key}/views`, body).then(data),
  updateView: (id: number, body: ViewBody) => http.put<ListView>(`/views/${id}`, body).then(data),
  deleteView: (id: number) => http.delete<void>(`/views/${id}`).then(data),
  /** 記錄看板（階段 5 設計 §6.5）：各欄總數、第一頁卡片、能不能放下。 */
  getRecordBoard: (key: string, body: RecordBoardQuery) => http.post<RecordBoard>(`/modules/${key}/board`, body).then(data),
  /** 看板某一欄的下一頁（body.after 是上一頁回的 next）。 */
  getRecordBoardPage: (key: string, column: string, body: RecordBoardQuery) =>
    http.post<RecordBoardPage>(`/modules/${key}/board/columns/${encodeURIComponent(column)}/page`, body).then(data),
  /** `lightUrl` comes from SchemaReference and is relative to the API base. */
  light: (lightUrl: string, { keyword, page, size }: { keyword?: string; page: number; size: number }) =>
    http.get<LightPage | LineOptionPage>(lightUrl, { params: { keyword, page, size } }).then(data).then(toLightPage),
  /** 多選挑選器（s3c K-07）要原始的 line-options 列（含預設值與欄名）。 */
  lineOptions: (url: string, { keyword, page, size }: { keyword?: string; page: number; size: number }) =>
    http.get<LineOptionPage>(url, { params: { keyword, page, size } }).then(data),
  entities: () => http.get<EntitySummary[]>('/entities').then(data),
  related: (recordId: number) => http.get<RelatedTab[]>(`/records/${recordId}/related`).then(data),
  relatedPaged: (recordId: number, fieldId: number, page: number, size: number) =>
    http.get<PagedResponse<DynamicRecord>>(`/records/${recordId}/related/${fieldId}/paged`, {
      params: { page, size },
    }).then(data),
  recordHistory: (id: number, page: number, size: number, locale: string) =>
    http.get<PagedResponse<RecordHistoryEntry>>(`/records/${id}/history`, {
      params: { currentPage: page, pagesSize: size, locale },
    }).then(data),
  recordAmendments: (id: number, locale: string) =>
    http.get<RecordAmendment[]>(`/records/${id}/amendments`, { params: { locale } }).then(data),
  /** 複製記錄（s4p2 K-04）：建成新草稿，回傳新記錄。權限是模組新增＋來源讀取（伺服器判斷）。 */
  copyRecord: (id: number, idempotencyKey?: string) =>
    http.post<DynamicRecord>(`/records/${id}/copy`, undefined, idem(idempotencyKey)).then(data),
  /** 結構多層展開（s4p2 K-02）；qty 空白用表頭底數、date 空白用今天。 */
  explodeStructure: (code: string, record: number, qty?: number | null, date?: string | null) =>
    http.get<ExplodeResult>(`/structures/${encodeURIComponent(code)}/explode`, { params: { record, qty: qty ?? undefined, date: date || undefined } }).then(data),
  deleteRecord: (id: number, rowVersion: string, idempotencyKey?: string) =>
    http.delete<void>(`/records/${id}`, { params: { rowVersion }, ...idem(idempotencyKey) }).then(data),
  /** 已刪除的記錄（階段 5 設計 §8）。 */
  deletedBatches: (key: string, page: number, size: number) =>
    http.get<PagedResponse<DeletedBatch>>(`/modules/${key}/deleted-batches`, { params: { currentPage: page, pagesSize: size } }).then(data),
  deletedBatch: (id: number) => http.get<DeletedBatchPreview>(`/deleted-batches/${id}`).then(data),
  restoreBatch: (id: number, rowVersion: string) => http.post<RestoreResult>(`/deleted-batches/${id}/restore`, { rowVersion }).then(data),
  /** Blob download through axios (session cookie, base URL); validateStatus bypasses the interceptor, so errors go through throwIfBlobError. */
  exportRecords: async (key: string, format: 'csv' | 'xlsx', { filter, sort, q, approval, mineOnly }: ExportQuery, locale: string) => {
    const r = await http.get<Blob>(`/modules/${key}/export`, {
      params: {
        format, filter, q, locale, approval, mineOnly: mineOnly || undefined,
        sortBy: sort?.length ? sort.map((s) => `f_${s.field}`) : undefined,
        sortOrder: sort?.length ? sort.map((s) => s.order) : undefined,
      },
      paramsSerializer: { indexes: null },
      responseType: 'blob',
      validateStatus: () => true,
    });
    await throwIfBlobError(r);
    return { blob: r.data, fileName: dispositionFileName(r.headers['content-disposition']) ?? `${key}.${format}` };
  },
  getDashboards: () => http.get<DashboardList>('/dashboards').then(data),
  getDashboard: (id: number) => http.get<DashboardDetail>(`/dashboards/${id}`).then(data),
  createDashboard: (name: I18nText, layout: DashboardLayout) => http.post<DashboardDetail>('/dashboards', { name, layout }).then(data),
  deleteDashboard: (id: number) => http.delete(`/dashboards/${id}`).then(data),
  /** version 是畫面載入時的指派版版本：第一次另存個人版時當基準，這樣之後的管理員更新才不會被漏掉。 */
  saveDashboardLayout: (id: number, layout: DashboardLayout, name?: I18nText, version?: number) =>
    http.put<DashboardDetail>(`/dashboards/${id}/layout`, { name, layout, version }).then(data),
  restoreDashboard: (id: number) => http.post<DashboardDetail>(`/dashboards/${id}/restore`).then(data),
  runCard: (id: number, cardId: string, filterRange: ReportDateRange | null, locale: string) =>
    http.post<CardResult>(`/dashboards/${id}/cards/${encodeURIComponent(cardId)}/run`, { filterRange }, { params: { locale } }).then(data),
  drillCard: (id: number, cardId: string, groupKeys: string[], filterRange: ReportDateRange | null, locale: string) =>
    http.post<DrillResult>(`/dashboards/${id}/cards/${encodeURIComponent(cardId)}/drill`, { groupKeys, filterRange }, { params: { locale } }).then(data),
  adminGetDashboards: () => http.get<AdminDashboardItem[]>('/admin/dashboards').then(data),
  adminGetDashboard: (id: number) => http.get<AdminDashboardDetail>(`/admin/dashboards/${id}`).then(data),
  adminCreateDashboard: (name: I18nText, layout: DashboardLayout) => http.post<AdminDashboardDetail>('/admin/dashboards', { name, layout }).then(data),
  adminUpdateDashboard: (id: number, name: I18nText, layout: DashboardLayout, version: number) =>
    http.put<AdminDashboardDetail>(`/admin/dashboards/${id}`, { name, layout, version }).then(data),
  /** 編輯中的卡片（可能還沒存檔）以管理員自己的權限預覽；結果形狀與一般卡片查詢相同。 */
  adminPreviewCard: (card: DashboardCard, locale: string) =>
    http.post<CardResult>('/admin/dashboards/preview-card', { card }, { params: { locale } }).then(data),
  adminDeleteDashboard: (id: number) => http.delete(`/admin/dashboards/${id}`).then(data),
  adminSetDashboardAssignments: (id: number, groupIds: number[]) =>
    http.put<AdminDashboardDetail>(`/admin/dashboards/${id}/assignments`, { groupIds }).then(data),
  adminReorderDashboards: (ids: number[]) => http.put('/admin/dashboards/order', { ids }).then(data),
  getReportShareTargets: () => http.get<ReportShareTarget[]>('/reports/share-targets').then(data),
  getReports: () => http.get<ReportItem[]>('/reports').then(data),
  getReport: (id: number) => http.get<ReportDetail>(`/reports/${id}`).then(data),
  /** filter 是報表頁的暫時篩選；沒有部門時不送部門欄位（模組報表一律不送）。 */
  runReport: (id: number, range: ReportDateRange | null, locale: string, filter?: ReportRunFilter) =>
    http.post<ReportResult>(`/reports/${id}/run`, { range, ...departmentBody(filter) }, { params: { locale } }).then(data),
  drillReport: (id: number, groupKeys: string[], range: ReportDateRange | null, locale: string, filter?: ReportRunFilter, statement?: StatementDrill | null) =>
    http.post<DrillResult>(`/reports/${id}/drill`, { groupKeys, range, ...departmentBody(filter), ...(statement ? { statement, measureId: statement.measureId } : {}) }, { params: { locale } }).then(data),
  getReportDatasets: (locale: string) => http.get<ReportDatasetItem[]>('/reports/datasets', { params: { locale } }).then(data),
  getReportDatasetCatalog: (dataset: string, locale: string) =>
    http.get<ModuleCatalog>(`/reports/datasets/${encodeURIComponent(dataset)}/catalog`, { params: { locale } }).then(data),
  getReportCatalogModules: (locale: string) => http.get<CatalogModule[]>('/reports/catalog', { params: { locale } }).then(data),
  getReportCatalog: (moduleKey: string, locale: string) =>
    http.get<ModuleCatalog>(`/reports/catalog/${encodeURIComponent(moduleKey)}`, { params: { locale } }).then(data),
  previewReport: (definition: ReportDefinition, locale: string) =>
    http.post<ReportResult>('/reports/preview', definition, { params: { locale } }).then(data),
  createReport: (name: I18nText, definition: ReportDefinition) => http.post<ReportDetail>('/reports', { name, definition }).then(data),
  updateReport: (id: number, name: I18nText, definition: ReportDefinition) =>
    http.put<ReportDetail>(`/reports/${id}`, { name, definition }).then(data),
  copyReport: (id: number) => http.post<ReportDetail>(`/reports/${id}/copy`).then(data),
  deleteReport: (id: number) => http.delete(`/reports/${id}`).then(data),
  setReportShares: (id: number, groupIds: number[]) => http.put(`/reports/${id}/shares`, { groupIds }).then(data),
  exportReport: async (id: number, locale: string, filter?: ReportRunFilter) => {
    const r = await http.get<Blob>(`/reports/${id}/export`, {
      params: { locale, ...exportParams(filter) }, paramsSerializer: { indexes: null }, responseType: 'blob', validateStatus: () => true,
    });
    await throwIfBlobError(r);
    return { blob: r.data, fileName: dispositionFileName(r.headers['content-disposition']) ?? `report-${id}.xlsx` };
  },
  getDemoDataStatus: () => http.get<DemoDataStatus>('/demo-data').then(data),
  generateDemoData: () => http.post<DemoDataStatus>('/demo-data/generate').then(data),
  getAppPackages: () => http.get<AppPackageSummary[]>('/apps/packages').then(data),
  importAppPackage: (json: string) =>
    http.post<AppPackageSummary>('/apps/packages/import', json, { headers: { 'Content-Type': 'application/json' } }).then(data),
  previewOpenApp: (id: string, body: OpenAppBody) =>
    http.post<OpenPreview>(`/apps/packages/${encodeURIComponent(id)}/preview`, body).then(data),
  openApp: (id: string, body: OpenAppBody) =>
    http.post<AppInfo>(`/apps/packages/${encodeURIComponent(id)}/open`, body).then(data),
  getApps: () => http.get<AppInfo[]>('/apps').then(data),
  getApp: (key: string) => http.get<AppDetail>(`/apps/${encodeURIComponent(key)}`).then(data),
  setAppIntegration: (key: string, code: string, enabled: boolean) =>
    http.put<AppInfo>(`/apps/${encodeURIComponent(key)}/integrations/${encodeURIComponent(code)}`, { enabled }).then(data),
  /** 換掉整合事件的變更通知群組；空清單是不通知任何人。 */
  setAppIntegrationNotify: (key: string, code: string, event: string, groupIds: number[], token: string) =>
    http.put<AppInfo>(`/apps/${encodeURIComponent(key)}/integrations/${encodeURIComponent(code)}/events/${encodeURIComponent(event)}/notify`, { groupIds, token }).then(data),
  retryAppIntegration: (key: string, code: string) =>
    http.post<AppInfo>(`/apps/${encodeURIComponent(key)}/integrations/${encodeURIComponent(code)}/retry`).then(data),
  /** 整合可以補連動的記錄（只含呼叫者有權限的）；after 是上一頁的 next。 */
  getCatchUpCandidates: (key: string, code: string, event: string, after?: number) =>
    http.get<CatchUpCandidates>(`/apps/${encodeURIComponent(key)}/integrations/${encodeURIComponent(code)}/catch-up-candidates`, { params: { event, after } }).then(data),
  getAppGroupMap: (key: string) => http.get<AppGroupMap>(`/app-group-maps/${encodeURIComponent(key)}`).then(data),
  previewAppGroupMap: (key: string, body: GroupMapTarget & { group: string }) =>
    http.post<GroupMapPreview>(`/app-group-maps/${encodeURIComponent(key)}/preview`, body).then(data),
  setAppGroupMap: (key: string, group: string, body: GroupMapTarget & { token: string }) =>
    http.put<GroupMapPreview>(`/app-group-maps/${encodeURIComponent(key)}/${encodeURIComponent(group)}`, body).then(data),
  previewAppUpgrade: (key: string, body: UpgradeBody = {}) =>
    http.post<UpgradePreview>(`/apps/${encodeURIComponent(key)}/upgrade/preview`, body).then(data),
  applyAppUpgrade: (key: string, body: UpgradeApplyBody) =>
    http.post<AppInfo & { warnings: string[] }>(`/apps/${encodeURIComponent(key)}/upgrade`, body).then(data),
  /** 下載目前設計（套件更新設計 §10.2 第 1 點）：同 GET apps/{key}/export，存成 .app.json。標頭只帶警告筆數。 */
  exportApp: (key: string) => getBlobFile(`/apps/${encodeURIComponent(key)}/export`, `${key}.app.json`),
  /** 匯出的完整警告與補值清單（#128）；清單可能很長，所以不放下載回應的標頭。 */
  getAppExportWarnings: (key: string) => http.get<AppExportWarnings>(`/apps/${encodeURIComponent(key)}/export/warnings`).then(data),
  closeApp: (key: string, cascade: boolean) =>
    http.post<CloseAppResult>(`/apps/${encodeURIComponent(key)}/close`, { cascade }).then(data),
  getAppDeleteCheck: (key: string) => http.get<AppDeleteCheck>(`/apps/${encodeURIComponent(key)}/delete-check`).then(data),
  deleteApp: (key: string, purged: number) =>
    http.delete<{ warnings: string[] }>(`/apps/${encodeURIComponent(key)}`, { params: { purged } }).then(data),
  reopenApp: (key: string) => http.post<AppInfo>(`/apps/${encodeURIComponent(key)}/reopen`).then(data),
  getTemplates: () => http.get<TemplateSummary[]>('/templates').then(data),
  instantiateTemplate: (key: string, body: InstantiateBody) =>
    http.post<InstantiateResult>(`/templates/${encodeURIComponent(key)}/instantiate`, body).then(data),
  /** Raw JSON text as the body (the server validates it); Content-Type must stay application/json. */
  importTemplate: (json: string) =>
    http.post<TemplateSummary>('/templates/import', json, { headers: { 'Content-Type': 'application/json' } }).then(data),
  exportTemplate: (key: string) => getBlobFile(`/modules/${key}/export-template`, `${key}.template.json`),
  getTemplateExportWarnings: (key: string) => http.get<AppExportWarnings>(`/modules/${key}/export-template/warnings`).then(data),
  previewImport: (key: string, file: File) =>
    http.post<ImportPreview>(`/modules/${key}/import`, importForm(file), { params: { commit: false } }).then(data),
  commitImport: (key: string, file: File, idempotencyKey?: string, warningContext?: WarningContext) =>
    http.post<ImportResult>(`/modules/${key}/import`, importForm(file), { params: { commit: true }, ...idem(idempotencyKey), warningContext }).then(data),
  getPrintTemplates: (moduleKey: string, recordId?: number) =>
    http.get<PrintTemplateOption[]>(`/modules/${moduleKey}/print-templates`, { params: recordId === undefined ? undefined : { recordId } }).then(data),
  getPrintTemplateDefinitions: (moduleKey: string) =>
    http.get<PrintTemplateDefinition[]>(`/modules/${moduleKey}/print-templates/definitions`).then(data),
  createPrintTemplate: (moduleKey: string, body: PrintTemplateDefinition) =>
    http.post<PrintTemplateDefinition>(`/modules/${moduleKey}/print-templates`, body).then(data),
  updatePrintTemplate: (moduleKey: string, body: PrintTemplateDefinition) =>
    http.put<PrintTemplateDefinition>(`/modules/${moduleKey}/print-templates/${body.key}`, body).then(data),
  deletePrintTemplate: (moduleKey: string, key: string) => http.delete(`/modules/${moduleKey}/print-templates/${key}`).then(data),
  /** The finished HTML document for one record; shown in a script-less sandbox and printed by the browser. */
  printRecord: (recordId: number, templateKey: string, locale: string) =>
    http.get<string>(`/records/${recordId}/print/${templateKey}`, { params: { locale }, responseType: 'text', transformResponse: (d) => d as string }).then(data),
  /** Task endpoints: the server omits null properties, so every response goes through task-normalize. */
  getMyTasks: (tab: TaskListTab, filter: TaskListFilter, page: number, size = 20) =>
    http.get<TaskPage>('/tasks', { params: { tab, filter, currentPage: page, pagesSize: size } }).then(data).then(normalizeTaskPage),
  /** Designer endpoints for task rules; the server omits null properties, so lists default to empty. */
  getTaskRules: (moduleKey: string) => http.get<TaskRule[]>(`/modules/${encodeURIComponent(moduleKey)}/task-rules`).then(data)
    .then((list) => list.map(normalizeTaskRule)),
  createTaskRule: (moduleKey: string, body: TaskRuleInput) =>
    http.post<TaskRule>(`/modules/${encodeURIComponent(moduleKey)}/task-rules`, body).then(data).then(normalizeTaskRule),
  updateTaskRule: (moduleKey: string, ruleKey: string, body: TaskRuleInput) =>
    http.put<TaskRule>(`/modules/${encodeURIComponent(moduleKey)}/task-rules/${encodeURIComponent(ruleKey)}`, body).then(data).then(normalizeTaskRule),
  deleteTaskRule: (moduleKey: string, ruleKey: string) => http.delete(`/modules/${encodeURIComponent(moduleKey)}/task-rules/${encodeURIComponent(ruleKey)}`).then(data),
  applyTaskRule: (recordId: number, ruleKey: string) =>
    http.post<RecordTasks>(`/records/${recordId}/task-rules/${encodeURIComponent(ruleKey)}/apply`).then(data).then(normalizeRecordTasks),
  resumeTaskRule: (moduleKey: string, ruleKey: string) =>
    http.post<TaskRule>(`/modules/${encodeURIComponent(moduleKey)}/task-rules/${encodeURIComponent(ruleKey)}/resume`).then(data).then(normalizeTaskRule),
  /** 維運監控、稽核、寄信設定（維運設計 §17.5）；全部只給系統管理員，伺服器省略 null 屬性。 */
  getOpsOverview: () => http.get<OpsOverview>('/system/ops/overview').then(data),
  getHealthChecks: () => http.get<HealthCheckConfig[]>('/system/ops/health-checks').then(data),
  updateHealthCheck: (code: string, body: HealthCheckUpdate) =>
    http.put<HealthCheckConfig>(`/system/ops/health-checks/${encodeURIComponent(code)}`, body).then(data),
  runHealthCheck: (code: string) => http.post<HealthCheckState>(`/system/ops/health-checks/${encodeURIComponent(code)}/run`).then(data),
  getHealthResults: (code: string, fromUtc: string, toUtc: string) =>
    http.get<HealthResults>(`/system/ops/health-checks/${encodeURIComponent(code)}/results`, { params: { fromUtc, toUtc } }).then(data),
  getIncidents: (f: IncidentFilter, cursor?: string) =>
    http.get<IncidentList>('/system/ops/incidents', {
      params: { status: f.status.length ? f.status.join(',') : undefined, category: f.category ?? undefined, severity: f.severity ?? undefined, cursor },
    }).then(data),
  getIncident: (id: number) => http.get<IncidentDetail>(`/system/ops/incidents/${id}`).then(data),
  acknowledgeIncident: (id: number, expectedStatus: string) =>
    http.post<IncidentSummary>(`/system/ops/incidents/${id}/acknowledge`, { expectedStatus }).then(data),
  resolveIncident: (id: number, expectedStatus: string, note?: string) =>
    http.post<IncidentSummary>(`/system/ops/incidents/${id}/resolve`, { expectedStatus, note: note || undefined }).then(data),
  getBackups: (cursor?: number) => http.get<BackupOverview>('/system/ops/backups', { params: { cursor } }).then(data),
  getBackup: (id: number) => http.get<BackupRun>(`/system/ops/backups/${id}`).then(data),
  requestBackup: () => http.post<BackupRun>('/system/ops/backups').then(data),
  getSmtpChannel: () => http.get<SmtpChannel>('/system/ops/channels/smtp').then(data),
  saveSmtpChannel: (body: SmtpChannelInput) => http.put('/system/ops/channels/smtp', body).then(data),
  testSmtpChannel: () => http.post<MailTestResult>('/system/ops/channels/smtp/test').then(data),
  getMailSettings: () => http.get<MailSettings>('/system/mail-settings').then(data),
  /** 外部資料來源（tx1a §11.2）：清單看目標模組讀取權，立即執行要編輯權。 */
  getDataFeeds: () => http.get<DataFeed[]>('/ops/data-feeds').then(data),
  runDataFeed: (key: string) => http.post<DataFeed>(`/ops/data-feeds/${encodeURIComponent(key)}/run`).then(data),
  /** 計畫與排程設定（s4p4 §8.5）：限系統管理員。 */
  getPlanSettings: () => http.get<PlanSettings>('/plans/settings').then(data),
  savePlanSchedule: (key: string, body: PlanScheduleInput) => http.put<PlanSetting>(`/plans/settings/${encodeURIComponent(key)}`, body).then(data),
  /** 期間鎖定（s3b §11）：清單只列有授權的鎖定組（系統管理員看全部）；定義只有系統管理員能改。 */
  getPeriodLocks: () => http.get<PeriodLockList>('/period-locks').then(data),
  previewPeriodLock: (code: string, through: string | null) =>
    http.get<PeriodLockPreview>(`/period-locks/${encodeURIComponent(code)}/preview`, { params: { through: through ?? undefined } }).then(data),
  setPeriodLockThrough: (code: string, body: { through: string | null; reason?: string | null; rowVersion: string }) =>
    http.put(`/period-locks/${encodeURIComponent(code)}/through`, body).then(data),
  getPeriodLockHistory: (code: string, page: number, pageSize: number) =>
    http.get<PeriodLockHistoryPage>(`/period-locks/${encodeURIComponent(code)}/history`, { params: { page, pageSize } }).then(data),
  previewPeriodLockDefinition: (body: PeriodLockDefinition, code?: string) =>
    http.post<PeriodLockPreview>('/period-locks/definition-preview', body, { params: { code } }).then(data),
  createPeriodLock: (body: PeriodLockDefinition) => http.post('/period-locks', body).then(data),
  updatePeriodLock: (code: string, body: PeriodLockDefinition) => http.put(`/period-locks/${encodeURIComponent(code)}`, body).then(data),
  deletePeriodLock: (code: string) => http.delete(`/period-locks/${encodeURIComponent(code)}`).then(data),
  // 核心工作日曆（HRM 設計 §6.2）：登入者都可讀；寫入限系統管理員（後端把關）
  getWorkCalendar: (range?: { from: string; to: string }) => http.get<WorkCalendar>('/work-calendar', { params: range }).then(data),
  createWorkSchedule: (body: WorkScheduleInput) => http.post('/work-calendar/schedules', body).then(data),
  updateWorkSchedule: (id: number, body: WorkScheduleInput) => http.put(`/work-calendar/schedules/${id}`, body).then(data),
  deleteWorkSchedule: (id: number) => http.delete(`/work-calendar/schedules/${id}`).then(data),
  /** kind 為 null 表示移除例外日（照班別）。 */
  setCalendarDay: (date: string, body: { kind: CalendarDayKind | null; name: I18nText }) =>
    http.put(`/work-calendar/days/${date}`, body).then(data),
  /** commit=false 只預覽；true 寫入正確的列。 */
  importWorkCalendar: (file: File, fingerprint?: string) => {
    const body = new FormData();
    body.append('file', file);
    const params = fingerprint === undefined ? { commit: false } : { commit: true, fingerprint };
    return http.post<CalendarImportResult>('/work-calendar/import', body, { params }).then(data);
  },
  saveMailSettings: (body: MailSettingsInput) => http.put('/system/mail-settings', body).then(data),
  testMailSettings: () => http.post<MailTestResult>('/system/mail-settings/test').then(data),
  getMailOutbox: (page: number) => http.get<MailOutboxPage>('/system/mail-outbox', { params: { page } }).then(data),
  getAudit: (f: AuditFilter, cursor?: string) =>
    http.get<AuditList>('/system/ops/audit', { params: { ...Object.fromEntries(Object.entries(f).filter(([, v]) => v)), cursor } }).then(data),
  /** AI 連線（MCP）權杖（設計 §13.4）：本人 me/mcp/*，管理員 system/mcp/*。 */
  getMyMcp: () => http.get<McpInfo>('/me/mcp').then(data),
  getMyMcpTokens: () => http.get<McpToken[]>('/me/mcp/tokens').then(data),
  createMcpToken: (body: McpCreateBody) => http.post<McpTokenCreated>('/me/mcp/tokens', body).then(data),
  revokeMyMcpToken: (id: number) => http.post(`/me/mcp/tokens/${id}/revoke`).then(data),
  getMcpTokenCalls: (id: number) => http.get<McpTokenCall[]>(`/me/mcp/tokens/${id}/calls`).then(data),
  /** AI 服務連接器同意頁（mcp4 設計 §7）。 */
  inspectMcpOAuth: (ticket: string) => http.post<McpOAuthInspect>('/me/mcp/oauth/inspect', { ticket }).then(data),
  approveMcpOAuth: (body: McpOAuthApproveBody) => http.post<McpOAuthRedirect>('/me/mcp/oauth/approve', body).then(data),
  denyMcpOAuth: (ticket: string) => http.post<McpOAuthRedirect>('/me/mcp/oauth/deny', { ticket }).then(data),
  getAdminMcpTokens: (f: { userId?: string; status?: string; kind?: McpTokenKind }) =>
    http.get<McpToken[]>('/system/mcp/tokens', { params: { userId: f.userId || undefined, status: f.status || undefined, kind: f.kind || undefined } }).then(data),
  adminRevokeMcpToken: (id: number) => http.post(`/system/mcp/tokens/${id}/revoke`).then(data),
  adminRevokeAllMcpTokens: (userId: string) => http.post<{ revoked: number }>(`/system/mcp/users/${encodeURIComponent(userId)}/revoke-all`).then(data),
  getOpsCenter: () => http.get<OpsCenterStatus>('/system/ops/center').then(data),
  getOpsCenterSent: (beforeId?: number) => http.get<SentLogList>('/system/ops/center/sent', { params: { beforeId } }).then(data),
  getOpsCenterSentItem: (id: number) => http.get<SentLogDetail>(`/system/ops/center/sent/${id}`).then(data),
  checkOpsCenterUpdate: () => http.post<OpsCenterStatus>('/system/ops/center/check-update').then(data),
  getAuditEntry: (id: number) => http.get<AuditDetail>(`/system/ops/audit/${id}`).then(data),
  getAuditActions: () => http.get<AuditAction[]>('/system/ops/audit/actions').then(data),
  /** Policy endpoints; an absent `value`/`override` in a response means "not set" (the server omits nulls). Sending `null` goes back to the layer above. */
  getSystemPolicies: () => http.get<SystemPolicy[]>('/system/policies').then(data),
  saveSystemPolicy: (code: string, value: PolicyValue | null) =>
    http.put<SystemPolicy>(`/system/policies/${encodeURIComponent(code)}`, { value }).then(data),
  getModulePolicies: (moduleKey: string) => http.get<ModulePolicy[]>(`/modules/${encodeURIComponent(moduleKey)}/policies`).then(data),
  saveModulePolicy: (moduleKey: string, code: string, value: PolicyValue | null) =>
    http.put<ModulePolicy>(`/modules/${encodeURIComponent(moduleKey)}/policies/${encodeURIComponent(code)}`, { value }).then(data),
  getEffectivePolicies: (moduleKey: string | null) =>
    http.get<EffectivePolicies>('/policies/effective', moduleKey ? { params: { module: moduleKey } } : undefined).then(data),
  /** 語系包匯入與語系管理（系統管理員）；預覽的本文是檔案原始位元組。 */
  getLocaleAdmin: () => http.get<LocaleAdminList>('/i18n/locales').then(data),
  previewLocalePack: (bytes: ArrayBuffer, fileName: string) =>
    http.post<LocalePackReportData>('/i18n/packs/preview', bytes, { params: { fileName }, headers: { 'Content-Type': 'application/octet-stream' } }).then(data),
  /** applySourceChanged：預覽頁勾了「仍套用這些列」（原文已改的設計資料）。 */
  applyLocalePack: (previewId: string, fileHash: string, applySourceChanged = false) =>
    http.post<ApplyLocalePackResult>('/i18n/packs/apply', { previewId, fileHash, applySourceChanged }).then(data),
  getDesignScopes: () => http.get<DesignScopes>('/i18n/design-scopes').then(data),
  exportLocaleTemplate: async (code: string, options: LocaleTemplateOptions) => {
    const r = await http.get<Blob>(`/i18n/locales/${encodeURIComponent(code)}/template`, {
      params: options, paramsSerializer: { indexes: null }, responseType: 'blob', validateStatus: () => true,
    });
    await throwIfBlobError(r);
    return { blob: r.data, fileName: dispositionFileName(r.headers['content-disposition']) ?? `${code}.langpack.${options.format === 'xlsx' ? 'xlsx' : 'json'}` };
  },
  rollbackLocalePack: (code: string) => http.post<{ code: string; packId: number }>(`/i18n/locales/${encodeURIComponent(code)}/rollback`).then(data),
  clearLocaleOverrides: (code: string) => http.post<{ code: string; packId: number }>(`/i18n/locales/${encodeURIComponent(code)}/clear`).then(data),
  removeLocale: (code: string) => http.delete(`/i18n/locales/${encodeURIComponent(code)}`).then(data),
  getTaskSummary: () => http.get<TaskCounts>('/tasks/summary').then(data)
    .then((c) => ({ dueToday: c.dueToday ?? 0, overdue: c.overdue ?? 0 })),
  getNotifications: (take = 20) =>
    http.get<NotificationList>('/notifications', { params: { take } }).then(data).then(normalizeNotificationList),
  markNotificationRead: (id: number) => http.post(`/notifications/${id}/read`).then(data),
  markAllNotificationsRead: () => http.post('/notifications/read-all').then(data),
  getTask: (id: number) => http.get<TaskDetail>(`/tasks/${id}`).then(data).then(normalizeTaskDetail),
  createTask: (body: TaskInput) => http.post<TaskDetail>('/tasks', body).then(data).then(normalizeTaskDetail),
  /** Adds a subtask under `parentId` (record and module come from the parent); the reply is the new subtask. */
  createSubtask: (parentId: number, body: TaskInput) =>
    http.post<TaskDetail>(`/tasks/${parentId}/subtasks`, body).then(data).then(normalizeTaskDetail),
  /** A property left out stays as it is; an explicit null clears it, so the patch is sent as given. The reply is `visible: false` when the writer lost sight of the task. */
  updateTask: (id: number, patch: TaskPatch) => http.patch<TaskDetail>(`/tasks/${id}`, patch).then(data).then(normalizeTaskUpdate),
  getTaskCapabilities: () => http.get<TaskCapabilities>('/tasks/capabilities').then(data).then(normalizeTaskCapabilities),
  /** Undo a manager's reassignment with the token from the PATCH reply (single use, 2 minutes, same user). */
  undoReassign: (id: number, undoToken: string) =>
    http.post<TaskDetail>(`/tasks/${id}/undo-reassign`, { undoToken }).then(data).then(normalizeTaskUpdate),
  deleteTask: (id: number) => http.delete(`/tasks/${id}`).then(data),
  /** Board endpoints: `source` is a saved board (viewId) or an unsaved config; neither means the default board the server decides. */
  getBoardColumns: (source: BoardSource) =>
    http.post<TaskBoardData>('/task-board/columns', boardSourceBody(source)).then(data).then(normalizeBoard),
  getBoardColumnPage: (column: string, source: BoardSource, offset: number) =>
    http.post<BoardColumnPage>(`/task-board/columns/${encodeURIComponent(column)}/page`, { ...boardSourceBody(source), offset }).then(data).then(normalizeBoardPage),
  moveTask: (id: number, body: TaskMoveBody) =>
    http.post<TaskMoveResult>(`/tasks/${id}/move`, body).then(data).then(normalizeMoveResult),
  /** 甘特查詢（看板設計 §11.5.2.5）：甘特 id 是看板、已刪除或不再分享時 404。上一段／下一段把回應的 window 平移後送出。 */
  getGantt: (source: GanttSource = {}) =>
    http.post<TaskGanttData>('/tasks/gantt', { viewId: source.viewId ?? null, config: source.config ?? null, window: source.window ?? null })
      .then(data).then(normalizeGantt),
  /** 甘特圖改日期（看板設計 §11.5.2.6）：兩個日期一律都送，版本不符 409 stale。 */
  scheduleTask: (id: number, body: TaskScheduleBody) =>
    http.post<TaskScheduleResult>(`/tasks/${id}/schedule`, body).then(data).then(normalizeScheduleResult),
  getTaskViews: (kind: TaskViewKind = 'board') => http.get<TaskViewList>('/task-views', { params: { kind } }).then(data).then(normalizeViewList),
  /** 種類照存檔的資料列；甘特檢視請帶型別參數 TaskGanttConfig。 */
  getTaskView: <C extends TaskViewConfig = TaskBoardConfig>(id: number) =>
    http.get<TaskViewDetail<C>>(`/task-views/${id}`).then(data).then((v) => normalizeViewDetail<C>(v)),
  /** 沒給 config 時伺服器存該種的預設（看板：預設看板；甘特：預設甘特圖）。 */
  createTaskView: <C extends TaskViewConfig = TaskBoardConfig>(body: { kind?: TaskViewKind; name: I18nText; config?: C }) =>
    http.post<TaskViewDetail<C>>('/task-views', body).then(data).then((v) => normalizeViewDetail<C>(v)),
  /** `rowVersion` is the version read with the board; a stale one comes back as 409 (code stale). The kind cannot change. */
  updateTaskView: <C extends TaskViewConfig = TaskBoardConfig>(id: number, body: { name?: I18nText; config?: C; rowVersion: string }) =>
    http.put<TaskViewDetail<C>>(`/task-views/${id}`, body).then(data).then((v) => normalizeViewDetail<C>(v)),
  deleteTaskView: (id: number) => http.delete(`/task-views/${id}`).then(data),
  copyTaskView: <C extends TaskViewConfig = TaskBoardConfig>(id: number) =>
    http.post<TaskViewDetail<C>>(`/task-views/${id}/copy`).then(data).then((v) => normalizeViewDetail<C>(v)),
  /** Replaces the whole share list. */
  setTaskViewShares: <C extends TaskViewConfig = TaskBoardConfig>(id: number, shares: { kind: TaskViewShareKind; id: string }[]) =>
    http.put<TaskViewDetail<C>>(`/task-views/${id}/shares`, shares).then(data).then((v) => normalizeViewDetail<C>(v)),
  getTaskViewShareTargets: () => http.get<TaskViewShareTargets>('/task-views/share-targets').then(data).then(normalizeShareTargets),
  getRecordTasks: (recordId: number) => http.get<RecordTasks>(`/records/${recordId}/tasks`).then(data).then(normalizeRecordTasks),
  createRecordTask: (recordId: number, body: TaskInput) =>
    http.post<TaskDetail>(`/records/${recordId}/tasks`, body).then(data).then(normalizeTaskDetail),
  getTaskComments: (id: number) => http.get<TaskComment[]>(`/tasks/${id}/comments`).then(data)
    .then((list) => list.map(normalizeTaskComment)),
  addTaskComment: (id: number, body: string) =>
    http.post<TaskComment>(`/tasks/${id}/comments`, { body }).then(data).then(normalizeTaskComment),
  /** One request carries the text and the files; the server rejects more than 5 files or a disabled upload. */
  addTaskCommentWithFiles: (id: number, body: string, files: File[]) => {
    const form = new FormData();
    form.append('body', body);
    for (const f of files) form.append('files', f);
    return http.post<TaskComment>(`/tasks/${id}/comments`, form).then(data).then(normalizeTaskComment);
  },
  withdrawTaskComment: (id: number, commentId: number) =>
    http.post<TaskComment>(`/tasks/${id}/comments/${commentId}/withdraw`).then(data).then(normalizeTaskComment),
  downloadTaskAttachment: async (id: number, commentId: number, attachmentId: number) => {
    const r = await http.get<Blob>(`/tasks/${id}/comments/${commentId}/attachments/${attachmentId}`, { responseType: 'blob', validateStatus: () => true });
    await throwIfBlobError(r);
    return r.data;
  },
  getMentionCandidates: (keyword: string) =>
    http.get<User[]>('/users/mention-candidates', { params: { keyword } }).then(data),
  getAttachmentSettings: () => http.get<AttachmentSettings>('/attachments/settings').then(data),
  uploadAttachment: (recordId: number, fieldId: number, file: File) => {
    const body = new FormData();
    body.append('file', file);
    return http.post<UploadedAttachment>(`/records/${recordId}/attachments/${fieldId}`, body).then(data);
  },
  /** The blob and the suggested file name; errors (404/403/401) go through the usual ApiError path. */
  downloadAttachment: async (recordId: number, fieldId: number, fileId: string) => {
    const r = await http.get<Blob>(`/records/${recordId}/attachments/${fieldId}/${fileId}`, { responseType: 'blob', validateStatus: () => true });
    await throwIfBlobError(r);
    return r.data;
  },
};
