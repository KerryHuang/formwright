import type { DropTarget, RecordBoardColumn } from 'src/domain/dynamic/record-board';

type Translate = (key: string, params?: Record<string, unknown>) => string;

/** 欄頭文字：未指定、其他用介面文字；看不到的被參照記錄顯示「（無權限查看）」；其餘是後端給的標題（選項標籤、使用者姓名、記錄標題）。 */
export function columnLabel(column: RecordBoardColumn, t: Translate): string {
  if (column.kind === 'none') return t('recordBoard.column.none');
  if (column.kind === 'other') return t('recordBoard.column.other');
  if (column.titleState === 'restricted' || !column.title) return t('recordBoard.column.restricted');
  return column.title;
}

/** 不能放下的原因：後端訊息優先，否則照原因碼的通用文字。 */
export function dropReasonText(target: Pick<DropTarget, 'reason' | 'message'>, t: Translate): string | null {
  if (target.message) return target.message;
  return target.reason ? t(`recordBoard.drop.${target.reason}`) : null;
}

/** 選項顏色：Quasar 色名或 #rrggbb（同 StatusChip）。 */
export const optionColor = (color: string | null | undefined) =>
  !color ? undefined : color.startsWith('#') ? color : `var(--q-${color})`;
