import type { ApprovalListFilter } from './approval-types';
import type { ConditionNode, DynamicRecord, ModuleSchema, ReferenceInfo, SchemaField, ViewSort } from './types';

/**
 * 記錄看板（階段 5 設計 §6）：看板也是一份檢視（display = board），設定存在 config。
 * 哪些欄能放下由後端依使用者算好（D-04），前端只照回應的 droppable、transitions 判斷，不重算權限。
 */

export type ViewDisplay = 'list' | 'board';
export type BoardColumnOrder = 'count' | 'title';

export interface RecordBoardConfig {
  version: 1;
  /** Field.Id */
  groupBy: number;
  cardFields?: number[];
  colorBy?: number | null;
  hideEmptyColumns?: boolean | null;
  columnOrder?: BoardColumnOrder | null;
}

export type BoardColumnKind = 'value' | 'none' | 'other';

/** 不能放下的原因碼（後端 BoardReasons），加上前端自己的 cardLocked（卡片本身不能移）。 */
export type BoardBlockReason =
  | 'auto' | 'needsApproval' | 'notPermitted' | 'noTransition' | 'readOnly' | 'inactive' | 'required' | 'restricted' | 'cardLocked';

export interface RecordBoardCard {
  /** 只帶分欄、卡片、顏色欄位的值（欄位權限與遮罩照清單）。 */
  record: DynamicRecord;
  canMove: boolean;
}

export interface RecordBoardColumn {
  /** opt_<id>、user:<id>、ref:<key>、none、other */
  key: string;
  kind: BoardColumnKind;
  title?: string | null;
  titleState?: ReferenceInfo['state'] | null;
  color?: string | null;
  /** 放進這一欄時寫入分欄欄位的值；none 欄是清空。 */
  value?: unknown;
  inactive: boolean;
  total: number;
  cards: RecordBoardCard[];
  /** 下一頁的游標；沒有下一頁時省略。 */
  next?: string | null;
  droppable: boolean;
  blockedReason?: BoardBlockReason | null;
  blockedMessage?: string | null;
}

export interface RecordBoardTransition {
  from: string;
  to: string;
  droppable: boolean;
  reason?: BoardBlockReason | null;
  message?: string | null;
}

export interface RecordBoard {
  groupBy: number;
  groupByKey: string;
  cardFields: number[];
  colorBy?: number | null;
  columns: RecordBoardColumn[];
  /** 只有依狀態欄分欄時有：每條已定義轉移對目前使用者能不能放下。 */
  transitions?: RecordBoardTransition[] | null;
  truncated: boolean;
  truncatedMessage?: string | null;
  pageSize: number;
  canEdit: boolean;
}

export interface RecordBoardPage {
  key: string;
  total: number;
  cards: RecordBoardCard[];
  next?: string | null;
  /** 該欄在第一頁之後變過（游標帶的資料版本不符），後端改回第一頁：整欄換掉，不接在後面（審查 r1 必修 4）。 */
  reset?: boolean;
}

/** 看板 API 的本文：設定（未存或已存的檢視設定）加清單的篩選、排序、關鍵字；取下一頁時另帶 after。 */
export interface RecordBoardQuery {
  /** 與 viewId 二擇一；用 viewId 時不能帶 config、filter、sort。 */
  config?: RecordBoardConfig;
  viewId?: number;
  /** 兩種來源都可帶，只會再縮小範圍。 */
  mineOnly?: boolean;
  /** 簽核系統篩選，語意同清單；不屬於檢視，兩種來源都可帶，只會再縮小範圍。 */
  approval?: ApprovalListFilter;
  filter?: ConditionNode | null;
  sort?: ViewSort[];
  q?: string;
  after?: string;
}

const isIndexed = (f: SchemaField) => !!(f.config.isFilterable || f.config.isSortable);

/** 能當分欄的欄位（同後端 BoardRules.CanGroupBy）：參照欄，或開啟篩選或排序的單選、使用者欄。 */
export function groupableFields(schema: ModuleSchema): SchemaField[] {
  return schema.blocks.flatMap((b) => b.fields).filter((f) =>
    f.type === 'reference' ? !!f.reference : (f.type === 'enum' || f.type === 'user') && isIndexed(f));
}

/** 預設的看板設定：有狀態流程用狀態欄，否則第一個可分欄的欄位；沒有可分欄的欄位回 undefined。 */
export function defaultBoardConfig(schema: ModuleSchema): RecordBoardConfig | undefined {
  const fields = groupableFields(schema);
  const status = schema.workflow ? fields.find((f) => f.key === schema.workflow!.statusFieldKey) : undefined;
  const groupBy = status ?? fields[0];
  return groupBy ? { version: 1, groupBy: groupBy.id, cardFields: [] } : undefined;
}

export interface DropTarget {
  key: string;
  /** 卡片現在就在這一欄。 */
  current: boolean;
  droppable: boolean;
  reason: BoardBlockReason | null;
  /** 後端給的訊息（已翻譯）；沒有時畫面用 reason 的通用文字。 */
  message: string | null;
}

/** 卡片放進某一欄行不行：卡片本身、欄本身、狀態轉移三層，全以後端算好的結果為準。 */
export function dropTarget(
  card: RecordBoardCard, fromKey: string, column: RecordBoardColumn, transitions: readonly RecordBoardTransition[] | null | undefined,
): DropTarget {
  const base = { key: column.key, current: column.key === fromKey };
  if (base.current) return { ...base, droppable: false, reason: null, message: null };
  if (!card.canMove) return { ...base, droppable: false, reason: 'cardLocked', message: null };
  if (!column.droppable) return { ...base, droppable: false, reason: column.blockedReason ?? 'readOnly', message: column.blockedMessage ?? null };
  if (transitions && column.kind === 'value') {
    const t = transitions.find((x) => x.from === fromKey && x.to === column.key);
    if (!t) return { ...base, droppable: false, reason: 'noTransition', message: null };
    if (!t.droppable) return { ...base, droppable: false, reason: t.reason ?? 'notPermitted', message: t.message ?? null };
  }
  return { ...base, droppable: true, reason: null, message: null };
}

/** 卡片所在的欄鍵。 */
export const columnOf = (board: Pick<RecordBoard, 'columns'>, cardId: number) =>
  board.columns.find((c) => c.cards.some((x) => x.record.id === cardId))?.key ?? null;

/** 放進欄時寫入分欄欄位的值：未指定欄是清空。 */
export const moveValue = (column: RecordBoardColumn): unknown => (column.kind === 'none' ? null : column.value ?? null);

/**
 * 存檔回來的記錄真的落在目標欄了嗎：一般寫入會略過不可寫的輸入、照樣回 200（審查 r1 必修 2），看板把沒改到的當失敗。
 * 參照欄的值是數字 id、其他是字串，一律比字串；空值都當清空。
 */
export function landedIn(saved: Pick<DynamicRecord, 'values'> | undefined, groupByKey: string, value: unknown): boolean {
  const text = (v: unknown) => (v === undefined || v === null || v === '' ? '' : String(v));
  return !!saved && text(saved.values[groupByKey]) === text(value);
}

/** 下一頁接在後面，已經在的卡片不重複；後端標 reset（該欄資料變過、改回第一頁）時整欄換掉。 */
export function appendPage(column: RecordBoardColumn, page: RecordBoardPage): RecordBoardColumn {
  if (page.reset) return { ...column, total: page.total, next: page.next ?? null, cards: page.cards };
  const seen = new Set(column.cards.map((c) => c.record.id));
  return { ...column, total: page.total, next: page.next ?? null, cards: [...column.cards, ...page.cards.filter((c) => !seen.has(c.record.id))] };
}

/**
 * 拖拉送出後後端回 400 時怎麼處理：錯誤全落在分欄欄位上（轉移不允許、選項不能選）就退回並顯示訊息；
 * 落在其他欄位（要補必填或規則要求的欄位）就開表單對話框補資料（§6.4）。
 */
export function needsForm(errors: Record<string, string[]> | undefined, groupByKey: string): boolean {
  const keys = Object.keys(errors ?? {}).filter((k) => (errors![k] ?? []).length > 0);
  return keys.some((k) => k !== groupByKey);
}

/** 檢視比對用：同一份看板設定的正規化字串（省略的與預設值相同）。 */
export const configSignature = (c: RecordBoardConfig | null | undefined) => (c ? JSON.stringify([
  c.groupBy, c.cardFields ?? [], c.colorBy ?? null, !!c.hideEmptyColumns, c.columnOrder ?? 'count',
]) : '');
