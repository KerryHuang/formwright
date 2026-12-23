/** 明細表格的版面：原本的表格、收起唯讀欄的表格、卡片（#278）。 */
export type TableLayout = 'table' | 'compact' | 'cards';

export interface LayoutColumn {
  /** 表格裡看得清楚的最小寬度（px）。 */
  minWidth?: number;
  /** 放不下時可以收到列下方的欄。 */
  secondary?: boolean;
}

/** 收起唯讀欄時，列首展開鈕的寬度（px）。 */
export const TOGGLE_WIDTH = 60;

const total = (columns: LayoutColumn[]) => columns.reduce((sum, c) => sum + (c.minWidth ?? 0), 0);

/** 依容器寬度選版面；寬度還沒量到（0）或欄位沒給最小寬度時維持表格。 */
export function layoutFor(columns: LayoutColumn[], width: number, actionsWidth: number): TableLayout {
  if (!width || total(columns) + actionsWidth <= width) return 'table';
  if (!columns.some((c) => c.minWidth)) return 'table';
  const primary = columns.filter((c) => !c.secondary);
  const canCollapse = primary.length > 0 && primary.length < columns.length;
  return canCollapse && total(primary) + actionsWidth + TOGGLE_WIDTH <= width ? 'compact' : 'cards';
}
