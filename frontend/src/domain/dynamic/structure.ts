/** 結構多層展開（s4p2 K-02）：`GET structures/{code}/explode` 的回應與畫面用的純函式。 */

/** ok：當天有生效版本（或沒有下層）；none：元件沒有任何結構；noActive：有結構但當天沒有生效版本。 */
export type ExplodeStatus = 'ok' | 'none' | 'noActive';

export interface ExplodeRow {
  level: number;
  componentId: number;
  componentTitle: string;
  qty: number;
  unit?: string | null;
  /** 這一層展開用的版本（表頭記錄）；沒有就省略。 */
  headerId?: number | null;
  label?: string | null;
  status: ExplodeStatus;
}

export interface ExplodeResult {
  structure: string;
  recordId: number;
  title: string;
  label?: string | null;
  outputId?: number | null;
  outputTitle?: string | null;
  qty: number;
  date: string;
  rows: ExplodeRow[];
}

/** 縮排最多 3 階：更深的層一樣靠層次標記分辨，390 寬不會被縮排擠到橫捲。 */
export const MAX_INDENT = 3;

export function indentOf(level: number): number {
  return Math.min(Math.max(level - 1, 0), MAX_INDENT);
}

export function levelMark(level: number): string {
  return `L${level}`;
}

/** 狀態提示的 i18n 鍵；ok 不提示。 */
export function statusKey(status: ExplodeStatus): string | null {
  return status === 'ok' ? null : `structures.status.${status}`;
}

/** 數量欄的輸入：空白用表頭底數（null），負數與非數字不送。 */
export function parseQty(text: string | number | null | undefined): number | null | undefined {
  if (text === null || text === undefined || String(text).trim() === '') return null;
  const n = Number(text);
  return Number.isFinite(n) && n > 0 ? n : undefined;
}
