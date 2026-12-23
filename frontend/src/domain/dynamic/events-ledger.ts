import type { ConditionNode, I18nText } from './types';

// ---- designer: events ----

/** action（記錄頁按鈕）、schedule（每天排程）由積木包定義（s2g4 C-09、C-10）：設計器只顯示，排程時間可改。 */
export type EventTriggerOn = 'create' | 'update' | 'transition' | 'action' | 'schedule';
/** claim／release（s2g4 C-06）由積木包定義：設計器只改 onShort，其餘鍵原樣送回。 */
export type EffectKind = 'create' | 'update' | 'reverse' | 'custom' | 'claim' | 'release';
export type OnShort = 'partial' | 'reject';

export interface EventTrigger {
  on: EventTriggerOn;
  /** transition: any of these states (absent = any). */
  fromStates?: number[];
  toState?: number;
  /** update: only when one of these field Ids changed (absent = any). */
  watch?: number[];
  /** schedule：營運時區每天幾點（HH:mm）之後跑一次；屬政策，設計器可改。 */
  at?: string;
  /** schedule：處理順序（來源欄位 Id），積木包定義。 */
  orderBy?: number[];
}

export interface EventSetItem {
  /** Target field Id. */
  to: number;
  /**
   * row（積木包的 `$row`）：值是目前明細列的 Id；viaFieldId：經來源上的參照欄位讀一層（s2e §4.10、§4.11）。
   * 兩者由積木包定義，編輯器不提供設定，只原樣送回。
   */
  from?: { side: 'header' | 'line'; fieldId: number; row?: boolean; viaFieldId?: number; as?: string };
  formula?: { side: 'header' | 'line'; expr: string };
  /** A value, `opt_<id>` for a dropdown, or "today" for a date. */
  const?: unknown;
  /** 查表與取值鏈（s3c K-02）：積木包定義，編輯器不提供設定，只原樣送回。 */
  lookup?: unknown;
  chain?: unknown[];
  allowHiddenSource: boolean;
}

export interface EventEffect {
  code: string;
  kind: EffectKind;
  targetModuleKey?: string;
  /** create: the source detail module whose lines each become one target record. */
  each?: string;
  /** update: reference field Id of the source that points at the target record. */
  via?: number;
  set?: EventSetItem[];
  /** reverse */
  ofEvent?: string;
  ofEffect?: string;
  /** reverse：改沖這個參照欄位所指原記錄的連動（積木包定義，編輯器原樣送回，s2e §4.6）。 */
  ofRecordFieldId?: number;
  /** create＋each：逐列條件（積木包定義，編輯器原樣送回，s2e §4.10）。 */
  eachWhere?: unknown[];
  /** claim／release（s2g4 C-06）：佔用帳上指向來源列或記錄的鍵、釋放時找鍵的來源欄位、數量公式、次數量換算率（積木包定義，編輯器原樣送回）。 */
  keyFieldId?: number;
  keyFrom?: unknown;
  amount?: unknown;
  altRatio?: unknown;
  /** claim：可用量不足時 partial（佔得到多少算多少）或 reject（整筆擋下）。設計器可改。 */
  onShort?: OnShort;
  /** create：依鍵比對（s2g5 C-08，含 reject 的 message）與命名結果（as），積木包定義，編輯器原樣送回。 */
  match?: unknown;
  as?: string;
  /** create：建立含明細的記錄（s3c K-01）的明細樣板，積木包定義，編輯器原樣送回。 */
  lines?: unknown[];
  /** claim／release（s4p3 K-10）：false＝這筆佔用不鎖來源列；claim 的 inUseHint 是來源列被佔用、不能改時給的處理提示。積木包定義，編輯器原樣送回。 */
  locksSource?: boolean;
  inUseHint?: Record<string, string>;
  /** custom (API only) */
  handler?: string;
  args?: unknown;
}

export interface EventDefinition {
  trigger: EventTrigger;
  when?: ConditionNode;
  effects: EventEffect[];
  /** 補連動（s2e §4.14）：積木包定義，設計器原樣送回。states 是選項 Id。 */
  catchUp?: { states?: number[] };
  /** 變更調和（s2f §6.1、s2g4 C-12）：積木包定義，設計器只顯示 mode；不送回時後端保留。 */
  amend?: { mode?: 'resync' | 'ignore' } & Record<string, unknown>;
}

export interface ModuleEvent {
  key: string;
  name: I18nText;
  sourceModuleKey: string;
  active: boolean;
  definition: EventDefinition;
  /** Present on responses of PUT and POST. */
  warnings?: string[];
  /** 由哪個積木包的整合建立（s2e §4.10）；一般事件沒有。 */
  integrationApp?: I18nText | null;
}

// ---- designer: checks ----

export type CheckOp = 'gte' | 'gt' | 'lte' | 'lt' | 'eq';
export type CheckLimit = { const?: number } | { field: number } | { via: number; field: number };

export interface CheckDefinition {
  groupBy: number[];
  function: 'sum' | 'count';
  fieldId?: number;
  where?: ConditionNode;
  assert: { op: CheckOp; limit: CheckLimit };
  message: I18nText;
  /** 檢查等級（s2g4 C-07）：block（擋下，省略時）或 warn（提示，使用者確認後照寫）。 */
  severity?: GuardSeverity;
  /** 進入狀態時才驗（s2g5 D-105）：積木包定義，設計器只檢視、存檔時原樣送回（不送回後端會當成一般寫入時檢查）。 */
  onEnter?: Record<string, unknown>;
}

export interface ModuleCheck {
  key: string;
  name: I18nText;
  moduleKey: string;
  active: boolean;
  definition: CheckDefinition;
  /** Present on responses of PUT and POST, e.g. that filtering was switched on for a field. */
  notices?: string[];
}

// ---- designer: ledger ----

export interface LedgerConfig {
  moduleKey: string;
  reversalFieldId: number | null;
  negate: number[];
  swap: number[][];
  recordCount: number;
  /** 餘額（s2g4 C-06）：結構由積木包宣告，設計器只改排除條件的開關。 */
  balance?: LedgerBalance | null;
  /** 佔用（s2g4 C-06）：結構由積木包宣告，設計器只改守衛等級。 */
  allocation?: LedgerAllocation | null;
}

export type GuardSeverity = 'warn' | 'block';

export interface LedgerExclude {
  code: string;
  name: I18nText;
  active: boolean;
}

export interface LedgerBalance {
  qtyFieldId: number;
  dims: number[];
  exclude: LedgerExclude[];
  /** 依序建議與自動分配（s2g5）：由積木包宣告，設計器不編輯，存分錄時不送 balance，伺服器沿用現值。 */
  suggest?: LedgerSuggest | null;
}

export interface LedgerSuggest {
  /** onlyIf：成立前提不成立的候選這個鍵當成空值（審查 R8，對應後端 LedgerSuggestKey.OnlyIf；最終審查建議 B-C5）。 */
  order: { viaFieldId: number; fieldId: number; desc?: boolean; onlyIf?: LedgerOnlyIf | null }[];
  /** 子表沒有任何列時，存檔依建議自動填（§10.4，D-128）。 */
  fill?: LedgerFill[] | null;
}

/** 成立前提：refFieldId 指向的記錄，欄位 fieldId 的值等於 equalsValue（布林，或選項 opt_<Id>）才成立。 */
export interface LedgerOnlyIf { refFieldId: number; fieldId: number; equalsValue: boolean | string }

export interface LedgerFill {
  dimFieldId: number; qtyFieldId: number; needFieldId: number; dims: number[];
  when: { fieldId: number; equalsValue: boolean | string }[]; negate?: boolean;
}

export interface LedgerAllocation {
  balanceModuleKey: string;
  qtyFieldId: number;
  dims: number[];
  guard: { severity: GuardSeverity };
}

/** PUT modules/{key}/ledger/policies：只送要改的政策值。 */
export interface LedgerPoliciesBody {
  excludeActive?: Record<string, boolean>;
  guardSeverity?: GuardSeverity;
}

export interface LedgerBody {
  reversalFieldId: number;
  negate: number[];
  swap: number[][];
  /** Resend with true after the server (409) reported how many records get frozen. */
  confirmFreeze: boolean;
}

// ---- runtime ----

export interface RecordLedger {
  reversible: boolean;
  reversedBy: { id: number; title: string } | null;
  reverses: { id: number; title: string } | null;
  /** The original is in a locked period: the dates the reversal will get instead (server's business time zone). */
  reverseDates?: { field: string; label: I18nText; value: string }[] | null;
}

export interface EffectItem {
  eventKey: string;
  effectCode: string;
  kind: 'create' | 'reverse';
  targetModuleKey: string;
  targetModuleName: I18nText;
  targetRecordId: number;
  /** null when the user may not see the title (or the record). */
  title: string | null;
  createdTime: string;
}

export interface RecordEffects {
  items: EffectItem[];
  /** Target records the user cannot see; only counted. */
  hiddenCount: number;
}
