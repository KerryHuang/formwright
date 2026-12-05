import type { I18nText } from './types';

/** 可用量報表（s2g4 C-06，設計 §15.3 D-48）：佔用帳依全部維度列出現量、不計入、已佔用、可用。 */
/** title 缺：呼叫者看不到那筆記錄（審查 R1），只給 id。 */
export interface AvailabilityDim { id: number; title?: string | null }
export interface AvailabilityRow {
  dims: (AvailabilityDim | null)[];
  onHand: number; excluded: number; allocated: number; available: number;
  unit?: string | null;
}
/** 篩選項目（審查 S2）：key 是 first（第一維度）或第一維度主檔上的欄位 Id；title 缺＝看不到。 */
export interface AvailabilityFilter { key: string; label: I18nText; options: { value: string; title?: string | null }[] }
/** 合計：列出的列加總，可用＝現量－已佔用；伺服器算好。列的單位不同、或有單位卻看不到而無法確認相同時，mixedUnits 為 true、數字不給（複審 N4、二次複審 F3）。 */
export interface AvailabilityTotals {
  onHand?: number | null; excluded?: number | null; allocated?: number | null; available?: number | null;
  unit?: string | null; mixedUnits?: boolean;
}
export interface AvailabilityReport {
  allocationModuleKey: string; name: I18nText; dimLabels: I18nText[]; rows: AvailabilityRow[];
  filters?: AvailabilityFilter[]; totals?: AvailabilityTotals | null;
}
/** 報表查詢條件：first＝第一維度記錄 Id；where＝第一維度主檔上的欄位 Id → 值。 */
export interface AvailabilityQuery { first?: string | null; where?: Record<string, string> }

/** 篩選選擇 → 查詢條件：first 另放，其餘進 where；沒選的不帶。 */
export function availabilityQuery(picked: Record<string, string | null | undefined>): AvailabilityQuery {
  const where: Record<string, string> = {};
  for (const [k, v] of Object.entries(picked)) if (k !== 'first' && v) where[k] = v;
  return { first: picked.first || null, where };
}

/** 單點可用量：available 是各層的最小值；沒有任何記錄時全是 null。 */
export interface AvailableAmount { available: number | null; onHand: number | null; allocated: number | null; unit?: string | null }

/** 明細模組的可用量提示描述（D-47）：各維度從列（line）或表頭（header）的哪個欄位取值。 */
export interface AvailabilityHint { allocationModuleKey: string; dims: { side: 'line' | 'header'; fieldKey: string }[] }

/** 一列要查的維度值（依佔用帳的維度順序）；第一個維度沒值就不查。 */
export function hintDims(hint: AvailabilityHint, row: Record<string, unknown>, header: Record<string, unknown> | undefined): (number | null)[] | null {
  const values = hint.dims.map((d) => {
    const v = (d.side === 'line' ? row : header ?? {})[d.fieldKey];
    const n = v === null || v === undefined || v === '' ? NaN : Number(v);
    return Number.isFinite(n) ? n : null;
  });
  return values[0] === null || values[0] === undefined ? null : values;
}
