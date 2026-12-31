import type { DynamicRecord } from './types';

/** 已刪除的記錄（階段 5 設計 §8.2）：一次刪除一列，明細與連帶刪除的記錄算在 alsoDeleted。 */
export interface DeletedBatch {
  id: number;
  recordId: number;
  /** 看不到標題欄位時沒有值，畫面改顯示記錄編號。 */
  title?: string | null;
  alsoDeleted: number;
  deletedBy: string;
  deletedUtc: string;
  daysLeft: number;
  rowVersion: string;
}

export interface DeletedBatchPreview {
  batch: DeletedBatch;
  record: DynamicRecord;
}

/** 還原後沒接回的參照；看不到的只算在 hiddenSkipped。 */
export interface SkippedRelink {
  recordId: number;
  moduleKey: string;
  title?: string | null;
  fieldLabel: string;
  reason: string;
}

export interface RestoreResult {
  recordId: number;
  moduleKey: string;
  skippedRelinks: SkippedRelink[];
  hiddenSkipped: number;
}

/** 還原被擋：缺少的參照目標；看不到的只算在 hiddenMissing，清單有上限，全部筆數看 missingTotal。沒有 targetModuleKey（API 省略 null）表示認不出目標屬於哪個模組。 */
export interface RestoreMissing {
  missing: { moduleKey: string; recordId: number; fieldLabel: string; targetModuleKey?: string | null; targetId: number; targetTitle?: string | null }[];
  missingTotal: number;
  hiddenMissing: number;
}
