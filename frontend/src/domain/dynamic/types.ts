import type { RecordApprovalLock, RecordApprovalSummary } from './approval-types';
import type { PeriodLockSchemaHint, RecordPeriodLock } from './period-lock-types';
import type { RecordBoardConfig, ViewDisplay } from './record-board';
import type { MeTheme } from 'src/domain/theme/theme-model';

import type { LocaleCode } from 'src/i18n/locale';
import type { LocaleInfo } from 'src/i18n/locale-settings';
import formulaResultTypes from 'shared/formula-result-types.json';

export type Locale = LocaleCode;
export type I18nText = Partial<Record<string, string>>;

export type FieldType =
  | 'text' | 'textarea' | 'integer' | 'decimal' | 'currency' | 'percent'
  | 'date' | 'datetime' | 'time' | 'boolean' | 'email' | 'phone' | 'url'
  | 'enum' | 'multienum' | 'user' | 'formula' | 'autonumber' | 'reference' | 'rollup' | 'attachment';

/** What a user picks from when printing a record; the body stays with the designer. */
export interface PrintTemplateOption {
  key: string;
  name: I18nText;
}

export interface PrintTemplateDefinition extends PrintTemplateOption {
  /** Sanitized HTML with `{{f_12}}` placeholders and `{{#each detail-module-key}}…{{/each}}` loops. */
  body: string;
  active: boolean;
}

/** One file in an attachment field's value; the server owns id, name and size. */
export interface AttachmentFile {
  id: string;
  name: string;
  size: number;
}

export interface AttachmentSettings {
  uploadEnabled: boolean;
  /** Why uploads are off, when the operator gave a reason; the UI falls back to a generic localized text. */
  disabledReason?: string;
  /** System-wide value only. A module may override it: per-module limits come from the effective policies API. */
  maxBytes: number;
  allowedExtensions: string[];
  /** System-wide value only; see `maxBytes`. */
  maxFilesPerField: number;
}

export interface UploadedAttachment extends AttachmentFile {
  /** The record's new rowVersion: an upload is saved on its own and bumps it. */
  rowVersion: string;
}

/** 公式欄位可用的結果型別；來源是 shared/formula-result-types.json，後端內嵌同一個檔。 */
export const FORMULA_RESULT_TYPES: readonly string[] = formulaResultTypes;

/** 查表帶值（有 valueFieldId）或候選（有 candidateFieldId）；只做啟用過濾時 moduleId 是 0。積木包宣告，設計器唯讀顯示。 */
export interface LookupConfig { moduleId: number; valueFieldId?: number; candidateFieldId?: number; [key: string]: unknown }

export interface FromUserConfig { fieldId: number; mode: 'follow' | 'snapshot' }

export interface FieldConfig {
  lookup?: LookupConfig;
  /** 小數位依另一筆記錄決定；自身錨點是 via 第一個，沒有 via 就是 fieldId。 */
  scaleFrom?: { fieldId: number; via?: number[]; [key: string]: unknown };
  /** 只在前端顯示時帶上（#532，見 atRecordScale）：這一筆金額要補到的位數。 */
  padScale?: number;
  /** 單價依這個換算率欄位的新舊比例換算。 */
  perUnitOfFieldId?: number;
  /** 部門參照欄位帶入同模組使用者欄位的部門（hr1a）：follow 跟著異動、唯讀；snapshot 只在新增時帶一次。積木包宣告。 */
  fromUser?: FromUserConfig;
  /** 被其他記錄使用後不能修改：true 或指定的引用欄位清單。 */
  /** true、引用欄位清單，或（s4p2 K-03）{ by, transitions }：被引用後只鎖指定的狀態轉移。 */
  lockWhenReferenced?: boolean | unknown[] | { by: boolean | unknown[]; transitions: { from: number; to: number }[] };
  required: boolean;
  readOnly: boolean;
  maxLength?: number;
  /** text：格式樣式（.NET 規則運算式，整個值都要符合；s3c K-10）。前端只做即時提示，後端必驗。 */
  pattern?: string;
  /** 入帳後仍可補（fl1 F-01）：已記帳的單據仍可修改這個表頭欄位；資格由後端判斷。 */
  editableAfterBooking?: boolean;
  precision?: number;
  scale?: number;
  /** formula: expression with `{<fieldId>}` references. */
  formula?: string;
  resultType?: string;
  /** autonumber: e.g. REP-{yyyyMM}-{0000}. */
  format?: string;
  defaultValue?: unknown;
  /** date: new records start with the (local) today; excludes defaultValue. */
  defaultToday?: boolean;
  /** Detail modules: new rows take the current value of this header-module field; excludes defaultValue and defaultToday. */
  parentDefaultFieldId?: number;
  showInList: boolean;
  isFilterable: boolean;
  isSortable: boolean;
  /** 表單上佔滿整列；未設定時依型別預設（textarea 佔滿）。 */
  fullWidth?: boolean;
  /** reference: the target is fixed at creation. */
  refTarget?: { kind: 'module' | 'entity'; key: string };
  onDelete?: 'restrict' | 'setNull' | 'cascade';
  /**
   * reference: `detail` makes the referencing module a detail (line) module of the target.
   * `lineTrace` points at the source detail row of a conversion; only app packages and integrations declare it.
   */
  relation?: 'lookup' | 'detail' | 'lineTrace' | 'headerTrace';
  /** autonumber: `parent` numbers within the header record (detail modules only). */
  scope?: 'parent';
  /** reference (module target): copies values of the picked record into this record. */
  fill?: FillConfig;
  /** reference (pickable line trace): fields of this module derived from the picked row (`from` on the row's module, `to` here); the server writes them. */
  derive?: FillMap[];
  /** reference (module target): candidates must point at the same record as the parent field of this record (or its header). */
  parentFilter?: ParentFilterConfig;
  /** 數量欄位：同模組的容許比例（percent）欄位 Id（s2f §8）。 */
  toleranceFieldId?: number | null;
  /** 帶值鏈：依序取第一個有值的來源（parent 為 true 時 refFieldId 是表頭的參照欄位）。 */
  defaultChain?: DefaultChainLink[] | null;
  /** rollup: aggregates child records; resultType and scale are derived by the server. */
  rollup?: {
    sourceFieldId: number;
    function: 'sum' | 'count' | 'min' | 'max';
    aggregateFieldId?: number;
    condition?: ConditionNode;
  };
}

/**
 * 帶值鏈的一項：經參照取值（refFieldId／fieldId），或查表（lookup 有值時前兩者不用，由伺服器求值），
 * 或 flaggedFieldId（目標模組布林欄位為是的唯一一筆，由伺服器求值）。onCreateOnly：只在新增時求值。
 */
export interface DefaultChainLink {
  refFieldId: number; parent: boolean; fieldId: number; lookup?: ChainLookup | null;
  flaggedFieldId?: number | null; onCreateOnly?: boolean;
  /** 這一層的條件（s3c K-08）：本列（parent 時表頭）的布林欄位等於 eq，或下拉欄位值在 optionIds；由伺服器求值。 */
  when?: { fieldId: number; parent: boolean; eq?: boolean | null; optionIds?: number[] | null } | null;
}
/** 查表鏈項裡前端用得到的部分：哪些本列欄位變了要重新試算。 */
export interface ChainLookup {
  moduleId: number;
  match: { fieldId: number; eqFieldId?: number | null; eqParent?: boolean }[];
  date?: { fieldId: number; onOrBeforeFieldId: number; parent?: boolean } | null;
  baseline?: { refFieldId?: number | null; fieldId: number; onFieldId?: number | null } | null;
}

/** `sourceFieldId` is the parent field, `targetFieldId` a reference field of the candidate module. */
export interface ParentFilterConfig { sourceFieldId: number; targetFieldId: number; scope?: 'header' | null }

/** `from` is a field Id of the referenced module, `to` a field Id of this module. */
export interface FillMap { from: number; to: number }
export interface FillConfig { mode: 'lock' | 'default'; map: FillMap[] }

export interface SchemaOption {
  /** opt_<id> */
  value: string;
  label: I18nText;
  color?: string;
  active: boolean;
}

export interface SchemaReference {
  kind: 'module' | 'entity';
  key: string;
  name: I18nText;
  /** Relative to the API base (/api/v3/dynamic). Lists every readable target (filter inputs). */
  lightUrl: string;
  /** Set when the field has a target-state guard or a parent filter: the editing picker uses it to list only allowed targets. */
  pickUrl?: string | null;
  /** Parent filter: the editing picker sends this field's value as `parentValue`. Absent in the designer preview. */
  parent?: SchemaParent | null;
  /** 上層空白時仍可挑選（列出全部候選）。 */
  parentOptional?: boolean | null;
  /** 候選取自本筆正在編輯的明細列（欄位名皆為 Field.Key）。 */
  lookupSelf?: { detailKey: string; candidateField: string; baselineField?: string | null; activeField?: string | null; except: boolean } | null;
  /** Pickable line trace: `pickUrl` is `fields/{id}/line-options` (rows are id, label, pickerFields values). */
  linePick?: boolean | null;
  /** 可手選追溯的多選與挑選條件（s3c K-07）：match 的值以 `match.<field>=值` 帶給 pickUrl（scope 為 header 時取表頭的值）。 */
  pick?: { multiple: boolean; match: SchemaParent[] } | null;
}

export interface SchemaParent {
  /** Key of the parent field in the same record, or in the header when `scope` is `header`. */
  field: string;
  scope?: 'header' | null;
  label: I18nText;
}

export interface SchemaField {
  id: number;
  key: string;
  type: FieldType;
  label: I18nText;
  config: FieldConfig;
  options: SchemaOption[];
  reference?: SchemaReference;
  /** 凍結的貢獻欄位：貢獻它的應用程式已關閉，任何人都不能改（共用主檔）。 */
  lockedBy?: FieldLock | null;
  /** 只在被數量欄位 toleranceField 指到的容許比例欄位有值：這一列比例空白時退回的轉換比例（伺服器算好，s2f §8.3）。 */
  toleranceFallbackPercent?: number;
}

/** 欄位屬於哪個已關閉的應用程式。 */
export interface FieldLock { appKey: string; appName: I18nText }

export interface SchemaBlock {
  id: number;
  label: I18nText;
  collapsed: boolean;
  /** 表單每列欄數 1 到 4。 */
  columns: number;
  fields: SchemaField[];
}

export interface SchemaPermissions {
  read: boolean;
  add: boolean;
  edit: boolean;
  delete: boolean;
  printExport: boolean;
  pricing: boolean;
}

export type RuleKind = 'visibility' | 'required' | 'readOnly' | 'validation' | 'optionFilter';

export interface SchemaRule {
  kind: RuleKind;
  condition: ConditionNode;
  targets: string[];
  options: string[];
  message?: I18nText;
}

/** Designer-side rule (PUT /modules/{key}/rules). */
export interface Rule {
  id?: number;
  kind: RuleKind;
  condition: ConditionNode;
  targets: string[];
  optionIds: number[];
  message?: I18nText;
  active: boolean;
}

export interface SchemaDetail {
  moduleKey: string;
  name: I18nText;
  parentFieldId: number;
  parentFieldKey: string;
  titleFieldKey: string | null;
  fields: SchemaField[];
  rules: SchemaRule[];
  /** 子表（s2g5 C-05）：只在第一層明細帶；權限與欄位遮罩由伺服器以根表頭解析（D-113），看不到就沒有。 */
  details?: SchemaDetail[];
  /** 子表的分配描述（只在子表帶）：伺服器由既有定義推得，用到的欄位對我看不到時沒有。 */
  allocation?: SubLineAllocation;
}

/**
 * 子表分配描述（s2g5 C-05、C-06）：sumFieldKey 是明細上彙總本子表的欄位、qtyFieldKey 是被彙總的子表數量欄位、
 * needFieldKey 是明細上應分配的量（檢查宣告兩者要相等時才有）。
 */
export interface SubLineAllocation {
  sumFieldKey: string;
  qtyFieldKey: string;
  needFieldKey?: string | null;
  /** 依序建議（`GET balances/{balanceModuleKey}/suggest`）：dims 依序從明細列或表頭取值；建議的記錄填進子表的 targetFieldKey。 */
  suggest?: { balanceModuleKey: string; dims: { side: 'line' | 'header'; fieldKey: string }[]; targetFieldKey: string } | null;
}

/** 快到期與已過期（查詢時由伺服器算）：沒有就不標示。 */
export type DueState = 'expired' | 'soon';

/** State values are opt_<id>; transitions are already filtered to what the current user may do. */
export interface SchemaWorkflow {
  statusFieldKey: string;
  initialState: string;
  /** amending：變更狀態（s2f §4），進入時要走變更原因對話框；amendReasonRequired：原因必填。 */
  /** cancelled：取消類狀態（fl1 I-07 B'）；唯讀但不是取消類的狀態仍可補入帳後仍可補的欄位。 */
  states: { value: string; readOnly: boolean; amending?: boolean; amendReasonRequired?: boolean; cancelled?: boolean }[];
  /** `approval`: the move needs a submitted approval, so the edit form must not offer it. */
  transitions: { from: string; to: string; approval?: boolean }[];
}

export interface ModuleSchema {
  key: string;
  programCode: string;
  name: I18nText;
  icon?: string;
  /** null when the title field is hidden for the current user. */
  titleFieldKey: string | null;
  /** The title is composed from a template: the list's title column is "標題" and sorting the title field orders by the stored title. */
  hasTitleTemplate?: boolean;
  version: number;
  /** Absent means standalone. */
  kind?: 'standalone' | 'extension';
  hostEntityKey?: string;
  permissions: SchemaPermissions;
  /** The module's app is closed; add/edit/delete are already false. */
  readOnly?: boolean;
  /** Ledger module: records cannot be edited or deleted, only reversed; edit/delete are already false. */
  ledger?: boolean;
  /** 佔用帳（s2g4 C-06）：清單頁提供可用量報表的入口。 */
  allocation?: boolean;
  /** 有外部資料來源寫入這個模組（txh）：清單頁固定多一個「修改者」欄。 */
  feedTarget?: boolean;
  /** Absent means on. */
  tasksEnabled?: boolean;
  /** The workflow has a transition that needs approval: the list offers the "in approval" system filter (approval design §13.4.1). */
  approvalEnabled?: boolean;
  blocks: SchemaBlock[];
  rules: SchemaRule[];
  /** Active detail modules of this header; absent when there are none. */
  details?: SchemaDetail[];
  /** Absent when the module has no workflow. */
  workflow?: SchemaWorkflow;
  /** 已鎖定的鎖定組（s3b §11）：表單依依據欄位即時提示；沒有時省略。 */
  periodLocks?: PeriodLockSchemaHint[];
  /** 記錄頁提供「複製」（s4p2 K-04）：模組開了複製、讀者有讀取與新增權；沒有時省略。 */
  canCopy?: boolean;
  /** 以這個模組為表頭的結構代號（s4p2 K-02）：記錄頁提供多層展開；沒有時省略。 */
  structures?: string[];
  /** 這個模組是計畫的執行紀錄表頭（s4p4）：新增就是執行計畫，只能填備註；不是時省略。 */
  plan?: SchemaPlanRun;
}

export interface SchemaPlanRun {
  /** 唯一能填的欄位；讀者看不到時沒有值。 */
  noteFieldKey?: string | null;
  /** 執行鈕的文字（例：立即檢查）；沒有就用通用的「立即執行」。 */
  action?: I18nText | null;
  /** 執行前的說明（例：要在哪些群組）。 */
  hint?: I18nText | null;
  /** 說明文件的網址（伺服器只收 https）。 */
  guide?: string | null;
  /** 畫面窄時結果明細留著的欄位，其餘收進展開區。 */
  primaryKeys: string[];
  /** 排程現在的狀態：開、關、因內容變更被關掉；計畫沒宣告排程時沒有值。 */
  schedule?: 'on' | 'off' | 'changed' | null;
}

export interface ReferenceInfo {
  key: string;
  /** The server omits null properties, so this may be absent. */
  title?: string | null;
  state: 'ok' | 'missing' | 'restricted';
  /** 參照到已停用的項目（核心實體，如停用的部門）；伺服器只在 true 時送。 */
  inactive?: boolean;
}

/** `depth`：樹狀實體（部門）的層級，0 是最上層；非樹狀時不送。 */
export interface LightItem { key: string; title: string; depth?: number }
/** `reason`：看不到挑選條件而不給清單時伺服器給的說明（已是目前語系），直接顯示。 */
export interface LightPage { items: LightItem[]; total: number; reason?: string }
/** A row of `fields/{id}/line-options`: `fields` holds the visible pickerFields' display texts. */
export interface LineOptionItem { id: string; label: string; headerId: string; fields: Record<string, string>; defaults?: Record<string, unknown> | null }
/** 金額與數字結果的計算欄位的格式設定（scaleFrom：位數依每筆來源決定，scale 只是上限）；挑選清單用它照記錄清單同一套顯示。 */
export interface LineOptionFormat { type: FieldType; scale?: number | null; resultType?: string | null; scaleFrom: boolean }
export interface LineOptionColumn { key: string; label: I18nText; format?: LineOptionFormat | null }
export interface LineOptionPage { items: LineOptionItem[]; total: number; columns?: LineOptionColumn[] | null; reason?: string | null }

export interface RelatedTab {
  fieldId: number;
  fieldKey: string;
  fieldLabel: I18nText;
  moduleKey: string;
  moduleName: I18nText;
  canAdd: boolean;
}

export interface BlockingRef {
  moduleKey: string;
  moduleName: I18nText;
  fieldLabel: I18nText;
  recordId: number;
  title?: string | null;
}

/** 409 body of DELETE /records/{id} when other records still reference it. */
export interface DeleteBlocked {
  message: string;
  references: BlockingRef[];
  total: number;
}

export interface EntitySummary { key: string; name: I18nText }

export interface RecordOriginInfo {
  readable: boolean;
  moduleKey?: string | null;
  moduleName?: string | null;
  recordId?: number | null;
  title?: string | null;
  lineModuleKey?: string | null;
  lineId?: number | null;
  lineSeq?: number | null;
}

/** 計畫執行產生、讀者看得到的單據。 */
export interface PlanOutputLink { moduleKey: string; moduleName: string; recordId: number; title: string }

/** 明細列試算：patch 是系統會寫入的值，scales 是各欄實際小數位。 */
export interface RowPreviewBody {
  values: Record<string, unknown>;
  previous: Record<string, unknown> | null;
  headerValues: Record<string, unknown>;
  recordId: number | null;
  manualKeys?: string[];
}
export interface RowPreview {
  patch: Record<string, unknown>;
  scales: Record<string, number>;
  references?: Record<string, ReferenceInfo>;
}

export interface DynamicRecord {
  /** 金額欄位這一筆的位數（欄位鍵 → 位數，#532）：依該筆的位數來源（例如幣別）解析；沒有可解析的欄位時省略。 */
  amountScales?: Record<string, number> | null;
  id: number;
  moduleKey: string;
  title: string;
  values: Record<string, unknown>;
  references: Record<string, ReferenceInfo>;
  hostKey: string | null;
  ownerUserId: string;
  createdUserId: string;
  createdTime: string;
  modifiedUserId: string;
  modifiedTime: string;
  rowVersion: string;
  /** 事件建立的記錄的來源單據；readable 為 false 時其他欄位沒有值。只有單筆讀取會帶。 */
  origin?: RecordOriginInfo | null;
  /** 計畫執行紀錄產生的單據；只有單筆讀取會帶。 */
  planOutputs?: PlanOutputLink[] | null;
  /** 被其他記錄使用、目前不能改的欄位 key；只有單筆讀取會帶。 */
  lockedByReference?: string[] | null;
  /** Already posted by an event: only the status field may change, and it cannot be deleted. */
  frozenByEffects?: boolean;
  /** 狀態設了可修改的群組、呼叫者的群組不在裡面（gr1 K-01）：只能檢視、改狀態，不能改內容、附件，也不能刪；沒有時省略。只有單筆讀取會帶。 */
  stateEditLocked?: boolean;
  /**
   * 讀者對這筆能做的編輯（fl1 設計 I-17）：full 沒有整筆限制、照一般欄位權限；limited 一般內容鎖住但還有能補的註記、已記帳單可手記的履約格子或能做的轉移；
   * none 有模組的修改權，但這筆沒有可執行的編輯（含不在修改範圍）。後端依修改資格算好、只給等級不帶原因，是畫面提示、不是守門；
   * 沒有修改權或經簽核臨時讀取時省略。只有單筆讀取與修改會帶。
   */
  editAccess?: 'full' | 'limited' | 'none';
  /** 目前未結束的變更（s2f §4.7）；不在變更狀態時沒有。 */
  amendment?: AmendmentSummary | null;
  /** 已結束的變更次數（s2f §4.7）。 */
  amendmentCount?: number;
  /** 這筆記錄目前可補、而且呼叫者有權補的整合事件（s2e §4.14）。 */
  catchUp?: { event: string; name: I18nText }[] | null;
  /** 記錄頁的手動動作（s2g4 C-09，trigger.on action）：狀態符合、呼叫者有修改權才列出。 */
  actions?: { event: string; name: I18nText }[] | null;
  /** 凍結的貢獻欄位，依欄位 key。 */
  lockedBy?: Record<string, FieldLock>;
  /** Detail rows by child module key; present on GET record of a header (and on its detail rows, for their sub-lines). */
  details?: Record<string, DynamicRecord[]>;
  /** 快到期或已過期（s2g5 §10.5，伺服器查詢時計算）；沒有就不標示。 */
  dueState?: DueState | null;
  /** Null/absent when the module has no approval flow for this record. */
  approval?: RecordApprovalSummary | null;
  /** Only while the record sits in an approval-locked state. */
  approvalLock?: RecordApprovalLock | null;
  /** 所屬期間已鎖定（s3b §11）：只能檢視；沒有時省略。 */
  periodLock?: RecordPeriodLock | null;
  /** This read relies on the temporary read right of an open approval task. */
  approvalGrant?: boolean;
  /** An open approval task shows rollups the plain schema leaves out: ask for the record-scoped schema. */
  approvalRollups?: boolean;
  /** Detail rows only: fulfillment fields (traceTotal) the reader may type a baseline into right now (s2e §4.4). */
  manualTraceFields?: string[] | null;
  /** 查表預設的提示（tx1a §11.2）：查到的日期、過期、偏離；單筆讀取、新增、修改才帶，沒有時省略。 */
  hints?: RecordHint[];
}

/** 一則欄位提示；params 只有數字與日期，畫面依語系組字。 */
export interface RecordHint {
  field: string;
  kind: 'asOf' | 'stale' | 'deviation';
  params: Record<string, string | number>;
}

/** One detail row in a save body; omitted rows are left untouched by the server. */
export interface DetailRowPayload {
  id?: number;
  values?: Record<string, unknown>;
  rowVersion?: string;
  _delete?: true;
  /** 使用者手改過、值卻和保存值相同的欄位：伺服器照手改處理，不重算。 */
  manualKeys?: string[];
  /** 這一列的子表列（s2g5 C-05，子表模組代號 → 列）；子表只經表頭存檔寫入。 */
  details?: Record<string, DetailRowPayload[]>;
}

/** GET modules/{key}/annotation-eligibility：reason 是後端依語系解析好的原因，可勾選時為 null。 */
export interface AnnotationEligibility { eligible: boolean; reason: string | null }

export interface RollupSource {
  fieldId: number;
  fieldLabel: I18nText;
  moduleKey: string;
  moduleName: I18nText;
  relation: 'lookup' | 'detail';
}

export interface PagedResponse<T> {
  items: T[];
  totalCount: number;
  currentPage: number;
  pagesSize: number;
}

/** 自動轉移的條件（s2e §4.9）：明細模組每一列（all）或任一列（any）的 field 與 compareFieldId 或 compareValue 比較；linesModuleId 為 null 是表頭條件（s3c K-05）。 */
export interface AutoTransitionRule {
  linesModuleId: number | null;
  match: 'all' | 'any';
  fieldId: number;
  op: 'gte' | 'gt';
  compareFieldId?: number | null;
  compareValue?: number | null;
}

export interface RecordHistoryEntry {
  id: number;
  operation: 'create' | 'update' | 'delete' | 'note' | 'restore';
  fieldKey?: string;
  fieldLabel?: I18nText;
  oldText?: string;
  newText?: string;
  changedUserId: string;
  changedUserName: string;
  changedTime: string;
  detail?: { moduleKey: string; moduleName: I18nText; recordId: number; title: string };
  /** 寫入的來源管道（#81，同稽核的來源管道）；功能上線前的舊列沒有值。 */
  channel?: 'ui' | 'mcp' | 'job' | 'opsCenter' | null;
  /** 系統寫入的來由（s2e §4.9）：自動轉移、重開重算、其他重算；一般寫入沒有。 */
  cause?: 'autoTransition' | 'appReopen' | 'recompute' | 'catchUp' | 'amend' | 'orgSync' | 'restoreRelink' | 'refCleared' | null;
  operationId?: string | null;
  /** 這列寫在第幾次變更期間（s2f §4.7）；不在變更期間沒有。 */
  amendmentSeq?: number | null;
  /** 觸發的單據；讀者無權檢視時只有 readable: false。 */
  trigger?: { readable: boolean; moduleKey?: string; moduleName?: I18nText; recordId?: number; title?: string } | null;
}

/** 記錄回應裡目前未結束的變更（s2f §4.7）。 */
export interface AmendmentSummary {
  seq: number;
  reason: string | null;
  openedUserId: string;
  openedUserName: string;
  openedTime: string;
}

/** 差異的一個欄位；masked＝價格保護而讀者沒有價格權限，兩個文字都是 null。 */
export interface AmendmentFieldText { fieldKey: string; fieldLabel: string; oldText: string | null; newText: string | null; masked: boolean }

export interface AmendmentDiff {
  header: AmendmentFieldText[];
  lines: { moduleKey: string; rowId: number; seq: number; title: string | null; kind: 'added' | 'removed' | 'modified'; fields: AmendmentFieldText[] }[];
  notifyGroupsEmpty: boolean;
}

/** 變更紀錄清單的一筆（GET records/{id}/amendments）；closedTo 是結束時轉到的狀態名稱。 */
export interface RecordAmendment extends AmendmentSummary {
  closedUserId: string | null;
  closedUserName: string | null;
  closedTime: string | null;
  closedTo: string | null;
  closedByCancel: boolean;
  diff: AmendmentDiff | null;
}

export interface MenuItem {
  key: string;
  name: I18nText;
  icon?: string;
  /** Menu section; modules group by its zh-TW text. */
  section?: I18nText;
  /** The owning app is closed: data stays readable, nothing can be written. */
  closed?: boolean;
  /** Name of the app (積木包) the module belongs to; absent for modules designed by hand. */
  appName?: I18nText;
}

export interface User {
  userId: string;
  displayName: string;
}

export interface AuthUser {
  userId: string;
  displayName: string;
  mustChangePassword: boolean;
  /** 用復原碼過第二步時剩下的組數（帳號安全設計 §8.4）；其他登入方式沒有。 */
  recoveryCodesLeft?: number | null;
}

/** 密碼正確、要第二步（帳號安全設計 §8.3）：憑證在 HttpOnly cookie；Demo 站的 mfa01 另附目前的驗證碼與一組復原碼。 */
export interface TwoFactorChallenge { twoFactorRequired: true; demoHint?: { code: string; recoveryCode?: string | null } | null }

export type LoginResult = AuthUser | TwoFactorChallenge;

export const isTwoFactorChallenge = (r: LoginResult): r is TwoFactorChallenge => (r as TwoFactorChallenge).twoFactorRequired === true;

export interface DemoAccount extends User {
  /** 所屬群組的顯示名稱（後端依請求語系解析、已排序） */
  groups: string[];
}

export interface AuthOptions {
  demoLoginEnabled: boolean;
  demoGenerating: boolean;
  demoAccounts: DemoAccount[];
  /** 語系政策 locale.default 的生效值（登入前就能取） */
  defaultLocale: string;
  /** 語系政策 locale.enabled 的生效值 */
  enabledLocales: string[];
  /** 啟用語系的自稱、Quasar 語言包與上層語系（順序同已安裝語系） */
  locales: LocaleInfo[];
  /** 登入頁「忘記密碼」可不可用（帳號安全設計 §7.4）：只透露系統有沒有設寄信，不透露帳號狀態 */
  passwordReset: 'available' | 'contactAdmin';
  /** 政策 auth.passwordMinLength 的生效值；前端提示與「送出一定會被擋」的檢查都讀它，不另存常數（§7.6） */
  passwordMinLength: number;
  /** 政策 auth.twoFactorRememberDays 的生效值（§8.5）；0＝不顯示「記住這台裝置」。 */
  rememberDeviceDays?: number;
}

export interface AdminUser {
  userId: string;
  displayName: string;
  isActive: boolean;
  isSystemAdmin: boolean;
  isDemoAccount: boolean;
  isLocked: boolean;
  groupIds: number[];
  /** Absent when the user has no department (the server omits nulls). */
  departmentId?: number | null;
  /** 個人直接設定：編輯對話框只載入與存回它（權限軸設計 §8）。 */
  systemPrivileges: SystemPrivileges;
  /** 有效結果（和 GET me 同一套算法），唯讀，清單標籤用它。 */
  effectiveSystemPrivileges: SystemPrivileges;
  /** 提供系統權限的群組；系統管理員另有一筆 `systemAdmin`。個人那份不重複列。 */
  systemPrivilegeSources: SystemPrivilegeSource[];
  /** 帳號安全設計 §12：沒設時伺服器省略。 */
  email?: string | null;
  emailVerified?: boolean;
  /** 雙因素狀態（§8.8）：on、off、unreadable（金鑰解不開，要本人用復原碼重綁或管理員重設）。 */
  twoFactor?: 'on' | 'off' | 'unreadable';
}

/** 設定 Email 的回應：mailAvailable 為 false 時驗證信寄不出去（寄信設定或站台網址沒設）。 */
export interface AccountEmail { email?: string | null; emailVerified: boolean; mailAvailable: boolean }

/** GET account/security（帳號安全設計 §12）。canChangeEmail：帳號有密碼（改 Email 要重新輸入密碼）。 */
export interface AccountSecurity extends AccountEmail {
  userId: string; canChangeEmail: boolean; twoFactor?: TwoFactorStatus | null;
  /** 記住的裝置（§8.5，只列仍有效的）；trustedDevicesBlocked：不能取消記住的原因（Demo 站）。 */
  trustedDevices?: TrustedDevice[]; trustedDevicesBlocked?: 'demoSite' | null;
}

/** 記住這台裝置的一筆（§8.5）：標籤是登入時的瀏覽器與作業系統。 */
export interface TrustedDevice { label: string; createdUtc: string; lastUsedUtc?: string | null }

/**
 * 帳號安全頁的雙因素狀態（§8.2、§12）。unreadable：金鑰解不開（換過金鑰），要用復原碼重新綁定；
 * blocked：不能綁定的原因（`keysNotPersisted` 金鑰沒保存、`demoSite` Demo 站）；remindAtOrBelow：復原碼剩這麼少就提醒重產。
 */
export interface TwoFactorStatus {
  enabled: boolean; enabledUtc?: string | null; recoveryCodesLeft: number; unreadable: boolean; blocked?: 'keysNotPersisted' | 'demoSite' | null;
  remindAtOrBelow: number; hasPassword: boolean;
  /** 在強制範圍內（§8.7）：不能關閉。 */
  required?: boolean;
}

/** 開始綁定：金鑰明文只回這一次；pendingMinutes 內要輸入驗證碼完成。 */
export interface TwoFactorSetup { secret: string; otpAuthUri: string; pendingMinutes: number }

/** 重新驗證身分：密碼＋驗證碼或復原碼擇一（§8.9）。 */
export interface TwoFactorProof { password: string; code?: string; recoveryCode?: string }

export type MailOutboxStatus = 'pending' | 'sending' | 'sent' | 'failed' | 'skipped' | 'expired';

/** 帳號信寄送紀錄的一列；previewBody 只在 Demo 站（收件匣）有。 */
export interface MailOutboxItem {
  id: number; createdUtc: string; kind: string; userId?: string | null; toAddress: string; status: MailOutboxStatus;
  attempts: number; lastError?: string | null; sentUtc?: string | null; previewBody?: string | null;
}

export interface MailOutboxPage { items: MailOutboxItem[]; total: number; page: number; pageSize: number; publicUrlMissing: boolean; demoInbox: boolean }
export interface DesignerFlags { read: boolean; add: boolean; edit: boolean; delete: boolean }
/** 設計器四個動作與權限設定；直接設定或有效結果都用這個形狀，欄位名稱區分。 */
export interface SystemPrivileges { designer: DesignerFlags; permissionAdmin: boolean; organizationAdmin: boolean }
export type SystemPrivilegeSource =
  | { kind: 'group'; groupId: number; groupName: string; designer: DesignerFlags; permissionAdmin: boolean; organizationAdmin?: boolean }
  | { kind: 'systemAdmin' };
export interface AdminUserUpdate { displayName: string; groupIds: number[]; isSystemAdmin: boolean }
export interface AdminUserCreate extends AdminUserUpdate { userId: string; password: string }

export interface AdminGroup { id: number; key: string; nameI18n: I18nText; memberUserIds: string[]; systemPrivileges: SystemPrivileges }
export interface BlockingOption { module: string; field: string; option: string }
export interface GroupImpact {
  memberCount: number;
  modules: string[];
  fieldPermissionCount: number;
  dataScopeCount: number;
  blockingOptions: BlockingOption[];
  /** 分享給這個群組的報表名稱（刪除群組會一併移除分享）。 */
  reports: string[];
  /** 指派給這個群組的儀表板名稱（刪除群組會一併移除指派）。 */
  dashboards: string[];
  /** 刪除後就沒有任何通知對象的事件通知（「模組：事件」），刪除時一併從通知對象移除。 */
  silencedNotifications: string[];
  /** 這個群組的系統權限直接設定（刪除時一併移除）。 */
  systemPrivileges: SystemPrivileges;
}

export interface Me {
  userId: string;
  displayName: string;
  mustChangePassword: boolean;
  isSystemAdmin: boolean;
  /** Demo accounts have no password, so changing it always fails. */
  isDemoAccount?: boolean;
  groups: { id: number; key: string; name: I18nText }[];
  /** 有效結果：系統管理員自動擁有、群組與個人合併、權限設定隱含讀取、停用為 false。 */
  designer: DesignerFlags;
  /** 有效的「權限設定」：能改模組權限（權限軸設計 §8）。 */
  permissionAdmin: boolean;
  theme: MeTheme;
  /** 雙因素狀態（帳號安全設計 §8.6）；舊伺服器沒有這個欄位。 */
  twoFactor?: { enabled: boolean; required: boolean; graceUntil?: string | null; recoveryCodesLeft: number; rememberedDevices?: number } | null;
  /** 強制雙因素的寬限已過、還沒啟用（§8.7）：只能開強制綁定頁。 */
  twoFactorEnrollmentRequired?: boolean;
  /** 前端要用到的技術限制（後端是唯一來源）。 */
  limits?: NameLimits;
  /** 看得到期間鎖定頁（s3b §12.2）：系統管理員，或有任一鎖定組的鎖定、解鎖授權。 */
  periodLocks?: boolean;
  /** 有效的「組織管理」（HRM 設計 §7.3）：系統管理員或 SYS00002 持有者，能維護組織與工作日曆；舊伺服器沒有這個欄位。 */
  organizationAdmin?: boolean;
}

export interface NameLimits {
  reportName: number;
  dashboardCardTitle: number;
  taskViewName: number;
  moduleSection: number;
  reportRangeN: number;
  taskAssignees: number;
  taskKeyword: number;
  taskOffsetDays: number;
  conditionListItems: number;
  sortFields: number;
  taskTitle: number;
  taskDescription: number;
  taskRuleName: number;
  commentBody: number;
  recordSearch: number;
  printTemplateKey: number;
  siteName: number;
  /** 看板卡片上除標題外最多顯示幾個欄位（階段 5 設計 §6.2）。 */
  boardCardFields: number;
  /** 儀表板指標卡的期間比較最多幾期。 */
  comparePeriods: number;
  /** 欄位小數位數的技術上限。 */
  decimalScale: number;
  /** 轉換允許超轉比例的上限（%）。 */
  tolerancePercent: number;
  /** 部門代號的字數上限。 */
  departmentCode: number;
  /** 任務規則裡任務代碼的字數上限。 */
  taskCode: number;
  /** 客戶 Logo 的檔案大小（位元組）與長邊像素（階段 5 設計 §11.1）。 */
  brandLogoBytes: number;
  appPackageBytes: number;
  templateBytes: number;
  periodLockCode: number;
  brandLogoEdge: number;
}

/** GetModule response: every status of field and option, for the designer. */
export interface DesignerOption {
  id: number;
  /** opt_<id> */
  value: string;
  label: I18nText;
  color?: string;
  sequence: number;
  active: boolean;
}

export interface DesignerField {
  id: number;
  key: string;
  type: FieldType;
  label: I18nText;
  config: FieldConfig;
  blockId: number;
  sequence: number;
  status: 'Active' | 'Inactive';
  options: DesignerOption[];
  /** Set by the server only when a formula/rollup save recalculated a whole module: how many frozen records kept their value. */
  preservedRecordCount?: number | null;
  /** 「不提供給 AI 工具」：AI 工具看不到這個欄位，也不能用它篩選或排序（MCP 設計 §13.5）；伺服器省略 false。 */
  excludeFromAi?: boolean;
}

export interface DesignerBlock {
  id: number;
  label: I18nText;
  sequence: number;
  collapsed: boolean;
  columns: number;
  fields: DesignerField[];
}

export interface ModuleDetail {
  id: number;
  key: string;
  programCode: string;
  name: I18nText;
  icon?: string;
  /** Menu section; modules group by its zh-TW text. */
  section?: I18nText;
  titleFieldId?: number;
  /** Title template with field ids in braces, e.g. `{12} {13}`; absent means the title is the title field. */
  titleTemplate?: string;
  status: 'Draft' | 'Active' | 'Inactive';
  version: number;
  /** Absent means standalone. */
  kind?: 'standalone' | 'extension';
  hostEntityKey?: string;
  /** Header module key when this is a detail module. */
  detailOf?: string;
  /** Absent means on. */
  tasksEnabled?: boolean;
  /** 資料範圍依據（記錄主體）：本部門、本部門含下級、「是我」靠它判斷記錄屬於誰。 */
  subjectPersonFieldId?: number | null;
  subjectDepartmentFieldId?: number | null;
  blocks: DesignerBlock[];
  /** 複製記錄（s4p2 K-04）：積木包宣告，設計器只唯讀顯示；resetFieldIds 是複製時清空的欄位。沒開時省略。 */
  copy?: { enabled: boolean; resetFieldIds: number[] } | null;
}

export type FilterOperator =
  | 'eq' | 'ne' | 'in' | 'notIn' | 'gt' | 'gte' | 'lt' | 'lte' | 'between'
  | 'contains' | 'startsWith' | 'withinNextDays' | 'withinLastDays' | 'beforeToday' | 'isEmpty' | 'isNotEmpty'
  /** 只在清單、檢視、報表篩選的使用者欄位可用（shared/list-filter-operators.json）；規則、檢查、事件條件不可用。 */
  | 'isMe' | 'userActive';

/** `field` is Field.Id (0 or undefined while no field is picked in the editor). */
export interface FieldCondition {
  field: number;
  op: FilterOperator;
  /** `{ fieldRef }` compares against another field's value. */
  value?: unknown | { fieldRef: number };
}
export type ConditionGroup = { all: ConditionNode[] } | { any: ConditionNode[] };
export type ConditionNode = ConditionGroup | FieldCondition;

export interface ViewSort {
  /** Field.Id */
  field: number;
  order: 'asc' | 'desc';
}

export interface ListView {
  id: number;
  name: I18nText;
  shared: boolean;
  isOwner: boolean;
  /** Field.Id[] */
  columns: number[];
  /** Omitted by the backend when null. */
  filter?: ConditionNode;
  sort: ViewSort[];
  isDefault: boolean;
  staleFieldIds: number[];
  /** 顯示方式（階段 5 設計 §6.2）；舊回應沒有時當清單。 */
  display?: ViewDisplay;
  /** 「只看我負責的」；舊回應沒有時當 false。 */
  mineOnly?: boolean;
  /** 看板設定；清單檢視省略。看不到或已停用的卡片、顏色欄位已由後端剔除。 */
  config?: RecordBoardConfig | null;
}

export type DataScope = 'all' | 'group' | 'own' | 'department' | 'departmentTree';

export interface Privileges {
  read: boolean;
  add: boolean;
  edit: boolean;
  delete: boolean;
  printExport: boolean;
  pricing: boolean;
  approve: boolean;
}

export interface GroupPermission {
  groupId: number;
  privileges: Privileges;
  scope?: DataScope | null;
  /** 共用主檔模組：每個動作各自的資料範圍。 */
  actionScopes?: ActionScope[] | null;
}
export interface ActionScope { action: keyof Privileges; scope: DataScope }
/** 共用主檔上限定可見的貢獻欄位：`groupIds` 是管理員手動加的群組，`groups` 是全部可見群組與來源。 */
export interface FieldVisibility {
  fieldId: number;
  groupIds: number[];
  groups?: { groupId: number; source: 'app' | 'master' | 'manual'; appKey: string | null }[];
}
export interface UserPermission { userId: string; privileges: Privileges }
export interface FieldPermission { fieldId: number; groupId: number; access: 'hidden' | 'readOnly' }
export interface OptionScope { optionId: number; groupIds: number[] }

export interface ModulePermissions {
  groups: GroupPermission[];
  users: UserPermission[];
  fields: FieldPermission[];
  options: OptionScope[];
  /** 共用主檔模組：群組逐動作設定範圍，並可另外授予貢獻欄位的可見群組。 */
  sharedMaster?: boolean;
  fieldGrants?: FieldVisibility[] | null;
}

export interface Group { id: number; key: string; name: I18nText; members: string[] }

export interface ImportColumn { header: string; fieldKey?: string; ignoredReason?: string }
/** `errors` keys are field keys or '_record'. */
export interface ImportRowError { line: number; errors: Record<string, string[]> }
export interface ImportPreview { columns: ImportColumn[]; total: number; valid: number; errors: ImportRowError[] }
export interface ImportResult { created: number }

/** 安全刪除的目標：模組用 key，欄位與區塊用 id。 */
export type DeleteTargetRef = { kind: 'module'; key: string } | { kind: 'field' | 'block'; id: number };

export type DeleteBlockerKind =
  | 'moduleActive' | 'liveRecords' | 'fieldActive' | 'fieldData' | 'titleField' | 'lastBlock' | 'referenceField'
  | 'rollup' | 'formula' | 'parentDefault' | 'fill' | 'parentFilter' | 'workflow' | 'conversion' | 'rule' | 'view' | 'report' | 'dashboard' | 'personalDashboard'
  | 'event' | 'check' | 'ledger' | 'approvalFlow' | 'taskRule' | 'appNotClosed' | 'appDependent' | 'masterInUse'
  | 'traceTotalSource' | 'lineTraceDerive' | 'autoTransition' | 'toleranceField' | 'defaultChain' | 'integrationHistory' | 'subject' | 'plan';

/** 擋下刪除的原因或引用來源；count 只用於 liveRecords 與 fieldData。 */
export interface DeleteBlocker {
  kind: DeleteBlockerKind;
  moduleKey?: string | null;
  id?: number | null;
  name: string;
  count?: number | null;
  /** moduleKey 對應模組的顯示名稱（依請求語系）；舊後端沒帶時用 moduleKey。 */
  moduleName?: string | null;
  /** 應用程式的報表還在儀表板上時的報表名稱；沒帶時退回不含報表名的文案。 */
  reportName?: string | null;
  /** 呼叫者看不到的引用來源合併成的一條（#279）：沒有 id 與 moduleKey，name 是後端的完整說明句（已含筆數），count 是筆數。 */
  hidden?: boolean | null;
}

/** 刪除預檢；purge 是刪除會永久清除的軟刪除記錄與其索引、歷程筆數。 */
export interface DeleteCheck {
  canDelete: boolean;
  blockers: DeleteBlocker[];
  purge: { records: number; indexRows: number; historyRows: number };
}

export type AmendingFlag = true | { reasonRequired: boolean };

/** Designer-side workflow (PUT /modules/{key}/workflow); ids are Field.Id / Option.Id, empty `groupIds` means anyone with Edit. */
export interface Workflow {
  statusFieldId: number;
  initialOptionId: number;
  /** amending：變更狀態（s2f §4.1）；true 等同 { reasonRequired: false }。editGroupIds：可修改的群組（gr1 K-01），沒有＝有修改權限的人都能改。 */
  states: { optionId: number; readOnly: boolean; editable?: boolean; cancelled?: boolean; locksDownstream?: boolean; amending?: AmendingFlag; editGroupIds?: number[] }[];
  /** auto：積木包宣告的自動轉移（s2e §4.9），設計器唯讀，存檔原樣帶回。 */
  transitions: { from: number; to: number; groupIds: number[]; approval?: { required: boolean; noMatch: 'block' | 'direct' } | null; auto?: AutoTransitionRule | null }[];
}

/** GET/PUT /modules/{key}/workflow: the workflow plus what the approval topology derives from it (computed by the backend on save). */
export type WorkflowResponse = Workflow & {
  lockedStates?: number[];
  editableStates?: number[];
  lockedFieldIds?: number[];
  /** Candidate fields for a stage's editable fields (a4a1); absent on an older backend. */
  editableFieldIds?: number[];
};

export interface ConversionLines {
  sourceModuleKey: string;
  targetModuleKey: string;
  sourceLineFieldId: number;
  quantity: { from: number; to: number };
  copy: FillMap[];
  /** Only matching source lines are converted. The server omits it when unset; saving without it (or with null) clears it. */
  where?: ConversionLineWhere | null;
  /** How far over the source quantity lines may be converted, in percent; unset or 0 means not at all. */
  tolerancePercent?: number | null;
  /** 數量上限的檢查時機（s4p3 K-09）：沒有或 always＝每次存檔都驗；onConvert＝只在轉換當下限制，轉出後改量不擋。 */
  limit?: 'always' | 'onConvert' | null;
  /** Fulfillment field on the source line whose recorded amount is deducted from the remaining quantity. Declared by block packs only; the designer shows it read-only and saving without it keeps it. */
  fulfillsFieldId?: number | null;
  /**
   * 明細底下的子表跟著複製（s2g5 C-05）。由積木包宣告，設計器唯讀、不經設計器存檔寫入；存檔不帶、後端保留原值
   * （帶了不同的值會回 400）。`quantity` 是依來源量扣已轉量預填的數量對應（D-134）。
   */
  subLines?: {
    sourceModuleKey: string; targetModuleKey: string; sourceField?: number;
    copy?: FillMap[]; quantity?: { from: number; to: number; sourceField?: number };
  } | null;
  /** 任一成立的明細條件（s3c K-11）：由積木包宣告，設計器只顯示提示；存檔不帶、後端保留原值。 */
  anyOf?: ConversionLineWhere[] | null;
  /**
   * 依欄位分組拆單（s4p K-01）：同一組的列建成一張目標，分組值寫進目標表頭的 `to`。`{ row: true }` 是每列一張（只能單獨一項）。
   * 存檔不帶或帶 null 會清掉。
   */
  groupBy?: ConversionGroupKey[] | null;
  /** 表頭取同組明細的最小／最大值（要有 groupBy）。由積木包宣告，設計器存檔不帶、後端保留原值；清掉分組時一起清掉。 */
  headerFromLines?: { fn: 'min' | 'max'; from: number; to: number }[] | null;
}

export interface ConversionGroupKey { viaFieldId?: number | null; fieldId?: number | null; to?: number | null; row?: boolean | null }

/** 設計器的分組候選（GET modules/{key}/conversion-group-options）：`kind` 相同的來源與目標才能配對（參照要指向同一個模組）。 */
export interface ConversionGroupOptions {
  sources: { viaFieldId?: number; label: string; fields: { fieldId: number; label: string; kind: string }[] }[];
  targets: { fieldId: number; label: string; kind: string }[];
  /** 分組最多幾項（伺服器的技術限制，前端不另寫）。 */
  maxKeys: number;
}

/**
 * Without `viaFieldId` the dropdown `fieldId` is on the source line itself; with it, on the module that reference points at.
 * `onEmpty`（s3c K-11）：判斷不到時 match 當符合；由積木包宣告，編輯器照原值帶回。
 */
export interface ConversionLineWhere { viaFieldId?: number; fieldId: number; optionIds: number[]; onEmpty?: 'match' | 'skip' | null }

/** One choice of GET /modules/{sourceLineModule}/conversion-where-options; the first (no `viaFieldId`) is the line itself. */
export interface ConversionWhereSource {
  viaFieldId?: number;
  label: string;
  fields: { fieldId: number; label: string; options: { optionId: number; label: string }[] }[];
}

export interface ConversionDefinition {
  /** Option ids of the source status field; empty means any state. */
  sourceStates: number[];
  /** same：目標表頭必須等於原單的欄位（s2g2 C-18）。由積木包宣告，設計器唯讀顯示；存檔不帶、後端保留原值。 */
  header: { sourceFieldId: number; copy: FillMap[]; same?: number[] | null };
  lines?: ConversionLines;
}

export interface Conversion {
  key: string;
  name: I18nText;
  sourceModuleKey: string;
  targetModuleKey: string;
  active: boolean;
  definition: ConversionDefinition;
}

export interface ConversionLineStatus {
  lineId: number;
  title: string;
  quantity: number;
  converted: number;
  remaining: number;
  /** The most this line can still take, tolerance included (computed by the server); absent when the reader may not see the tolerance. */
  maxQuantity?: number;
  /** The line's effective tolerance percent (line value, else the conversion's; 0 when unset). */
  tolerancePercent?: number;
  /** 分組拆單時這一列的分組值（伺服器依讀者權限算好）；沒有 `key` 表示空白（這列轉不了）。 */
  group?: { key?: string; label: string; hidden?: boolean };
}

export interface ConvertedTarget { id: number; title: string; moduleKey: string }

/** One conversion as it applies to one source record (GET /records/{id}/conversions); `lines` absent means a header conversion. */
export interface RecordConversion {
  key: string;
  name: I18nText;
  targetModuleKey: string;
  targetName: I18nText;
  allowed: boolean;
  reason?: string;
  lines?: ConversionLineStatus[];
  targets: ConvertedTarget[];
  /** The conversion's over-conversion tolerance; 0 when unset, absent with `toleranceHidden`. */
  tolerancePercent?: number;
  /** 讀者看不到容許比例：可以轉，畫面不擋上限、不提比例，超過時由伺服器回錯。 */
  toleranceHidden?: boolean;
  /** 分組拆單時的分組欄位名稱（多個以「／」接）；沒分組時沒有。 */
  groupFields?: string;
}

/** 一次轉換建出的一張目標（分組拆單時有多張）。 */
export interface ConvertedTargetResult { id: number; moduleKey: string; title: string; groups: string[]; lineCount: number; notices?: string[] }

/** The record a conversion created, plus one sentence per copied value that was not carried over. */
export interface ConvertedRecord extends DynamicRecord {
  notices?: string[];
  /** 這次建出的全部目標，依建立順序；第一張就是這筆記錄本身（舊欄位）。 */
  created?: ConvertedTargetResult[];
}

export interface ConvertBody {
  rowVersion?: string;
  values?: Record<string, unknown>;
  lines?: { sourceLineId: number; quantity: number }[];
}
