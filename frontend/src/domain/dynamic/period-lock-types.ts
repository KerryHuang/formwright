import type { I18nText } from './types';

/** 期間鎖定（s3b 設計 §4、§11）：GET /period-locks 的成員。openStates 是狀態欄位的選項 id。 */
export interface PeriodLockMember {
  module: string;
  moduleName: I18nText;
  dateField: string;
  dateFieldLabel: I18nText;
  dateFieldRequired: boolean;
  openStates: number[];
}

/** 鎖定、解鎖、定義的歷程；action 是 lock、unlock、define。 */
export interface PeriodLockHistoryItem {
  action: 'lock' | 'unlock' | 'define' | string;
  from: string | null;
  to: string | null;
  reason: string | null;
  userId: string;
  time: string;
}

export interface PeriodLockGroup {
  code: string;
  name: I18nText;
  /** yyyy-MM-dd；尚未鎖定是 null。 */
  lockedThrough: string | null;
  allowOpenRecords: boolean;
  /** 應用程式宣告的鎖定組不能刪除。 */
  fromApp: boolean;
  rowVersion: string;
  members: PeriodLockMember[];
  lockGroups: number[];
  unlockGroups: number[];
  canLock: boolean;
  canUnlock: boolean;
  /** 鎖定對話框的預設日期（下一個月底，不晚於今天）。 */
  defaultLockDate: string;
  recentHistory: PeriodLockHistoryItem[];
}

/** canDefine：系統管理員（可新增、改定義）；today：營運時區的今天，鎖定日上限。 */
export interface PeriodLockList {
  groups: PeriodLockGroup[];
  canDefine: boolean;
  today: string;
  maxGroups: number;
}

/**
 * 一個成員的筆數，只含呼叫者看得到的：沒有讀取權或依據欄位隱藏時 records、open 不給，只有 hasRecords、hasOpen；
 * scoped：資料範圍受限，筆數只數範圍內的。hasRecords、hasOpen 以全部記錄判斷。
 */
export interface PeriodLockCountRow {
  module: string;
  moduleName: I18nText;
  records?: number | null;
  open?: number | null;
  scoped: boolean;
  hasRecords: boolean;
  hasOpen: boolean;
}

/**
 * 鎖前檢查與改定義的影響：from（不含）到 to（含）。blocked：有未完成記錄又不允許（以全部記錄判斷）。
 * openTotal：每個成員都是完整筆數時才有值，否則不給（不透露看不到的筆數）。
 */
export interface PeriodLockPreview {
  from: string | null;
  to: string | null;
  members: PeriodLockCountRow[];
  openTotal?: number | null;
  hasOpen: boolean;
  blocked: boolean;
}

/** 這一列的筆數是全部記錄（不是只數看得到的）。 */
export function isExactCount(row: PeriodLockCountRow): boolean {
  return row.records != null && row.open != null && !row.scoped;
}

export interface PeriodLockHistoryPage { items: PeriodLockHistoryItem[]; total: number }

/** 定義的成員：module 是模組 key、dateField 是欄位 key、openStates 是選項 id。 */
export interface PeriodLockMemberInput { module: string; dateField: string; openStates: number[] }

export interface PeriodLockDefinition {
  code?: string;
  name: I18nText;
  members: PeriodLockMemberInput[];
  lockGroups: number[];
  unlockGroups: number[];
  allowOpenRecords: boolean;
  rowVersion?: string;
}

/** 模組 schema 的鎖定提示（表單用）：鍵是依據欄位。 */
export interface PeriodLockSchemaHint { code: string; name: I18nText; dateField: string; lockedThrough: string }

/** 記錄讀取回應的鎖定狀態；header：鎖定的是表頭。 */
export interface RecordPeriodLock { code: string; name: I18nText; lockedThrough: string; header: boolean }

/** 日期（yyyy-MM-dd 或 ISO 日期時間）是否在鎖定日（含）以前；空值不鎖定（§4.3）。 */
export function isInLockedPeriod(value: unknown, lockedThrough: string | null | undefined): boolean {
  if (!lockedThrough || typeof value !== 'string' || value.length < 10) return false;
  return value.slice(0, 10) <= lockedThrough;
}
