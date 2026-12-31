import sharedOperators from '../../../../../shared/filter-operators.json';
import { operatorNeedsValue } from 'src/domain/dynamic/condition';
import { listOnlyOperators } from 'src/domain/dynamic/list-operators';
import type {
  CatalogField, ModuleCatalog, ReportChild, ReportDataset, ReportDateRange, ReportDefinition, ReportFieldRef, ReportFilter, ReportGroup, ReportLayout, ReportMeasure, ReportSort, ReportTopN,
  ReportViz,
} from 'src/domain/dynamic/report-types';
import { compactI18n } from 'src/domain/dynamic/i18n-text';
import type { FilterOperator, I18nText } from 'src/domain/dynamic/types';
import { findChild, listFields, refKey } from '../report-catalog';

export type DesignerStep = 0 | 1 | 2 | 3 | 4;

export interface DesignerState {
  /** 多語報表名稱（名稱多語設計 §10.1）；必填語系由最後一步的多語輸入框檢查。 */
  name: I18nText;
  /** module 是動態模組報表（要選 mainModuleKey），tasks、taskEvents 是系統資料來源（mainModuleKey 為空）。 */
  dataset: ReportDataset;
  mainModuleKey: string | null;
  child: ReportChild | null;
  columns: ReportFieldRef[];
  groups: ReportGroup[];
  measures: ReportMeasure[];
  filters: ReportFilter[];
  primaryDateField: ReportFieldRef | null;
  dateRange: ReportDateRange | null;
  sort: ReportSort[];
  viz: ReportViz;
  /** 顯示各層小計（兩個以上分組才能開）。 */
  subtotals: boolean;
  /** 只顯示前 N 名；null 是不限。 */
  topN: ReportTopN | null;
  /** 列結構（s3b4）；null 是一般分組版面。 */
  layout: ReportLayout | null;
  /** 載入的定義含被遮蔽的條件值（後端依觀看者遮蔽）；存回去會得到 400，所以永遠不能存。 */
  hasHidden: boolean;
}

/** 可以帶條件的量值：ratio、countIf 必填，sum、avg、median 選填；其他種類（min、max、countMain、countChild）後端一律丟掉條件。 */
export const CONDITION_KINDS = ['ratio', 'countIf', 'sum', 'avg', 'median'];

const clone = <T>(v: T): T => JSON.parse(JSON.stringify(v)) as T;

export function emptyState(): DesignerState {
  return {
    name: {}, dataset: 'module', mainModuleKey: null, child: null, columns: [], groups: [], measures: [], filters: [],
    primaryDateField: null, dateRange: null, sort: [], viz: 'table', subtotals: false, topN: null, layout: null, hasHidden: false,
  };
}

export function fromDefinition(def: ReportDefinition, name: I18nText = {}): DesignerState {
  const d = clone(def);
  return {
    name: { ...name }, dataset: d.dataset ?? 'module', mainModuleKey: d.mainModuleKey, child: d.child ?? null, columns: d.columns, groups: d.groups, measures: d.measures,
    filters: d.filters, primaryDateField: d.primaryDateField ?? null, dateRange: d.dateRange ?? null, sort: d.sort ?? [], viz: d.viz,
    subtotals: d.subtotals ?? false, topN: d.topN ?? null, layout: d.layout ?? null,
    hasHidden: d.filters.some((f) => f.hidden) || d.measures.some((m) => m.condition?.hidden),
  };
}

export function toDefinition(s: DesignerState): ReportDefinition {
  const s2 = clone(s);
  const plain = (f: ReportFilter): ReportFilter => ({ field: f.field, op: f.op, ...(f.value === undefined ? {} : { value: f.value }) });
  return {
    version: 1, ...(s2.dataset === 'module' ? {} : { dataset: s2.dataset }), mainModuleKey: s2.mainModuleKey ?? '', child: s2.child, columns: s2.columns, groups: s2.groups,
    // min、max 不支援條件（J19，存檔時後端也會丟掉），不送出去
    measures: s2.measures.map((m) => (m.condition && CONDITION_KINDS.includes(m.kind) ? { ...m, condition: plain(m.condition) } : { ...m, condition: null })),
    filters: s2.filters.map(plain), primaryDateField: s2.primaryDateField, dateRange: s2.dateRange, sort: s2.sort, viz: s2.viz,
    // 沒開就不送，舊格式的定義逐字不變（後端也是預設不輸出）
    ...(s2.subtotals ? { subtotals: true } : {}), ...(s2.topN ? { topN: s2.topN } : {}), ...(s2.layout ? { layout: s2.layout } : {}),
  };
}

/** 每個量值條件的快照（以量值 Id 為鍵），給 {@link clearStaleLabels} 比對用。 */
export function measureConditionKeys(s: DesignerState): Record<string, string> {
  return Object.fromEntries(s.measures.map((m) => [m.id, JSON.stringify(m.condition ?? null)]));
}

/**
 * 量值名稱（kr3 Q3）只保留、不提供編輯：設計器裡量值的種類與欄位加了就不能改，只有條件能改；條件跟快照不同時名稱不再名符其實，
 * 清掉退回自動欄名。快照裡沒有的量值（剛加的）不動。
 */
export function clearStaleLabels(s: DesignerState, before: Record<string, string>) {
  for (const m of s.measures) {
    const was = before[m.id];
    if (m.label && was !== undefined && was !== JSON.stringify(m.condition ?? null)) delete m.label;
  }
}

/**
 * 運算子取自 shared/filter-operators.json；日期結果的公式與彙總用 `:date` 版本。
 * 參照明細的欄位（明細追溯）沒有挑值的入口，只留不必挑值的；改版前存下的條件照原運算子保留（FilterRow 仍列出現值）。
 */
export function operatorsOf(f: Pick<CatalogField, 'type' | 'isDate' | 'refIsDetail'>): FilterOperator[] {
  const table = sharedOperators as Record<string, FilterOperator[]>;
  const ops = table[(f.type === 'formula' || f.type === 'rollup') && f.isDate ? `${f.type}:date` : f.type] ?? [];
  return f.refIsDetail ? ops.filter((o) => operatorNeedsValue(o) === 'none') : ops;
}

/** 報表專用運算子「是其中之一（含下級）」：只給指向核心部門的參照欄位，值同 in；後端執行時展開下層部門（HRM 設計 §7.1、ReportRules.InTreeOp）。 */
export const IN_TREE = 'inTree';
export type ReportOperator = FilterOperator | typeof IN_TREE;

export function reportOperatorsOf(f: Pick<CatalogField, 'type' | 'isDate' | 'refKind' | 'refKey' | 'refIsDetail'>): ReportOperator[] {
  const ops: ReportOperator[] = [...operatorsOf(f), ...listOnlyOperators(f.type)];
  if (f.type !== 'reference' || f.refKind !== 'entity' || f.refKey !== 'department') return ops;
  const at = ops.indexOf('in') + 1;
  return [...ops.slice(0, at), IN_TREE, ...ops.slice(at)];
}

export const reportNeedsValue = (op: string) => (op === IN_TREE ? 'list' : operatorNeedsValue(op as FilterOperator));

const isChild = (r: ReportFieldRef | null | undefined) => r?.source === 'child';
const measureUsesChild = (m: ReportMeasure) => m.kind === 'countChild' || isChild(m.field) || isChild(m.condition?.field);

/** 換資料來源：模組報表給模組鍵，系統資料來源（tasks、taskEvents）鍵為 null。內容不同才清空設定，名稱與圖形保留。 */
export function setSource(s: DesignerState, dataset: ReportDataset, key: string | null) {
  if (s.dataset === dataset && (s.mainModuleKey || null) === (key || null)) return;
  Object.assign(s, { ...emptyState(), name: s.name, viz: s.viz, dataset, mainModuleKey: key });
}

/** 有設定內容（改主模組會清掉）。 */
export function hasContent(s: DesignerState): boolean {
  return !!s.child || s.columns.length + s.groups.length + s.measures.length + s.filters.length > 0 || !!s.primaryDateField || !!s.dateRange;
}

export function setChild(s: DesignerState, child: ReportChild | null) {
  if (s.child?.moduleKey === child?.moduleKey && s.child?.linkFieldId === child?.linkFieldId) return;
  s.child = child;
  for (let i = s.columns.length - 1; i >= 0; i--) if (isChild(s.columns[i])) removeColumn(s, i);
  for (let i = s.groups.length - 1; i >= 0; i--) if (isChild(s.groups[i]!.field)) removeGroup(s, i);
  for (let i = s.measures.length - 1; i >= 0; i--) if (measureUsesChild(s.measures[i]!)) removeMeasure(s, i);
  s.filters = s.filters.filter((f) => !isChild(f.field));
  if (isChild(s.primaryDateField)) setPrimaryDate(s, null);
}

/** 日期區間必須有主要日期欄位，所以清掉欄位時一併清掉區間。 */
export function setPrimaryDate(s: DesignerState, ref: ReportFieldRef | null) {
  s.primaryDateField = ref;
  if (!ref) s.dateRange = null;
}

/** 量值 Id 取比現有量值與 sort 提到的都大的號碼，避免新量值繼承舊量值留下的排序。 */
export function addMeasure(s: DesignerState, kind: string, field: ReportFieldRef | null, condition: ReportFilter | null = null) {
  const ids = [...s.measures.map((m) => m.id), ...s.sort.map((x) => x.key)];
  const next = Math.max(0, ...ids.map((id) => Number(/^m(\d+)$/.exec(id)?.[1] ?? 0))) + 1;
  s.measures.push({ id: `m${next}`, kind, field, condition });
}

const dropSort = (s: DesignerState, key: string) => { s.sort = s.sort.filter((x) => x.key !== key); };
const stillUsed = (s: DesignerState, key: string) => [...s.columns, ...s.groups.map((g) => g.field)].some((r) => refKey(r) === key);
export function removeColumn(s: DesignerState, index: number) {
  const [r] = s.columns.splice(index, 1);
  if (r && !stillUsed(s, refKey(r))) dropSort(s, refKey(r));
}
export function removeGroup(s: DesignerState, index: number) {
  const [g] = s.groups.splice(index, 1);
  if (g && !stillUsed(s, refKey(g.field))) dropSort(s, refKey(g.field));
  normalizeStructure(s);
}
export function removeMeasure(s: DesignerState, index: number) {
  const [m] = s.measures.splice(index, 1);
  if (m) dropSort(s, m.id);
  normalizeStructure(s);
}

/** 預設的前 N 名：依第一個量值由大到小、全部分組一起排。 */
export function defaultTopN(s: DesignerState): ReportTopN {
  return { n: 10, by: s.measures[0]?.id ?? '', desc: true, scope: 'all', others: false };
}

/**
 * 小計與前 N 名依賴分組與量值：分組少於兩個時小計與「每個上層分組內」不成立，排名量值被刪就改選第一個量值（沒有量值就關掉前 N 名），
 * 「其他」不能開了就關掉。分組、量值、資料來源改動後呼叫。
 */
export function normalizeStructure(s: DesignerState, catalog?: ModuleCatalog) {
  if (s.groups.length < 2) s.subtotals = false;
  const top = s.topN;
  if (!top) return;
  if (s.groups.length === 0 || s.measures.length === 0) { s.topN = null; return; }
  if (!s.measures.some((m) => m.id === top.by)) top.by = s.measures[0]!.id;
  if (top.scope === 'perParent' && s.groups.length < 2) top.scope = 'all';
  if (top.others && catalog && othersBlocker(s, catalog) !== null) top.others = false;
}

/** 可相加的量值：「其他」是全部減已列出各組相加，只有這幾種有值（後端 ReportRanking.AdditiveKinds）。 */
export const ADDITIVE_KINDS = ['sum', 'countMain', 'countChild', 'countIf'];

/**
 * 結果需要去重說明（合併子模組或依多選欄位分組）：各組相加不等於總計，相減會錯，不能把其餘併成「其他」。與後端
 * ReportCalculator.NeedsDedupedNote 同一個判斷（後端存檔時仍會檢查，這裡只是提早說明原因）。
 */
export function needsDedupedNote(s: DesignerState, catalog: ModuleCatalog): boolean {
  const merged = !!s.child;
  const entries = listFields(catalog, s.child, '');
  const multiGroup = s.groups.some((g) => entries.find((e) => refKey(e.ref) === refKey(g.field))?.field.type === 'multienum');
  const mainField = (m: ReportMeasure) => m.field?.source === 'main';
  return (merged && s.measures.some((m) => m.kind === 'countMain' || (m.kind === 'countIf' && m.condition?.field.source === 'main')
      || (['sum', 'avg', 'median'].includes(m.kind) && mainField(m))))
    || (multiGroup && s.measures.some((m) => ['sum', 'avg', 'median', 'countMain', 'countChild', 'countIf'].includes(m.kind)));
}

/** 「其餘併成其他」不能開的原因：沒有可相加的量值，或結果會重複計算；可以開回 null。 */
export function othersBlocker(s: DesignerState, catalog: ModuleCatalog): 'noAdditive' | 'deduped' | null {
  if (!s.measures.some((m) => ADDITIVE_KINDS.includes(m.kind))) return 'noAdditive';
  return needsDedupedNote(s, catalog) ? 'deduped' : null;
}

const filled = (v: unknown) => v !== undefined && v !== null && v !== '';
function filterComplete(f: ReportFilter): boolean {
  const v = f.value;
  switch (reportNeedsValue(f.op)) {
    case 'none': return true;
    case 'pair': return Array.isArray(v) && v.length === 2 && v.every(filled);
    case 'list': return Array.isArray(v) && v.length > 0;
    case 'days': return typeof v === 'number' && Number.isInteger(v) && v >= 0;
    default: return filled(v);
  }
}
/** 需要 N 的區間種類，與後端 ReportRules.LastKinds 相同；其他 last* 開頭的（lastWeek 等）不需要。 */
export const LAST_RANGE_KINDS = ['lastDays', 'lastWeeks', 'lastMonths'];
export const needsN = (r: Pick<ReportDateRange, 'kind'>) => LAST_RANGE_KINDS.includes(r.kind);
/** 日期區間的全部種類（設計器的區間選單與報表頁的期間篩選共用），與後端 ReportRules 的 RangeKinds 相同。 */
export const REPORT_RANGE_KINDS = ['today', 'thisWeek', 'lastWeek', 'thisMonth', 'lastMonth', 'thisYear', 'lastYear', ...LAST_RANGE_KINDS];

/** 欄位：sum、avg、median、min、max 必填；條件：ratio、countIf 必填，sum、avg、median 有帶就要完整。 */
function measureComplete(m: ReportMeasure): boolean {
  if (['sum', 'avg', 'median', 'min', 'max'].includes(m.kind) && !m.field) return false;
  if (m.kind === 'ratio' || m.kind === 'countIf') return !!m.condition && filterComplete(m.condition);
  return !m.condition || !CONDITION_KINDS.includes(m.kind) || filterComplete(m.condition);
}

/** 「下一步」停用的原因；`lastStep` 是預覽步驟（沒有下一步，畫面不顯示）。 */
export type AdvanceBlocker = 'noModule' | 'filterIncomplete' | 'dateNoField' | 'noContent' | 'groupNoMeasure' | 'measureIncomplete' | 'topNInvalid' | 'lastStep';

/** 這一步第一個未滿足的條件；可以往下一步回 null。 */
export function advanceBlocker(s: DesignerState, step: DesignerStep): AdvanceBlocker | null {
  switch (step) {
    case 0: return s.dataset !== 'module' || !!s.mainModuleKey ? null : 'noModule';
    case 1: return null;
    case 2:
      if (!s.filters.every(filterComplete)) return 'filterIncomplete';
      if (!s.dateRange) return null;
      if (!s.primaryDateField) return 'dateNoField';
      return needsN(s.dateRange) && (s.dateRange.n ?? 0) < 1 ? 'filterIncomplete' : null;
    case 3:
      if (s.columns.length + s.measures.length === 0) return 'noContent';
      if (s.groups.length > 0 && s.measures.length === 0) return 'groupNoMeasure';
      if (!s.measures.every(measureComplete)) return 'measureIncomplete';
      return s.topN && (!Number.isInteger(s.topN.n) || s.topN.n < 1) ? 'topNInvalid' : null;
    default: return 'lastStep';
  }
}

export const canAdvance = (s: DesignerState, step: DesignerStep): boolean => advanceBlocker(s, step) === null;

export interface Unavailable {
  columns: number[]; groups: number[]; measures: number[]; filters: number[]; sort: number[]; primaryDate: boolean; child: boolean; any: boolean;
}

/** 已存的設定用到目錄沒有的欄位（被刪、停用，或目標模組不可讀）：標為不可用，使用者移除前不能存。 */
export function unavailableRefs(s: DesignerState, catalog: ModuleCatalog): Unavailable {
  const known = new Set(listFields(catalog, s.child, '').map((e) => refKey(e.ref)));
  const missing = (r: ReportFieldRef | null | undefined) => !!r && !known.has(refKey(r));
  const idx = <T>(items: T[], bad: (x: T) => boolean) => items.flatMap((x, i) => (bad(x) ? [i] : []));
  const u: Unavailable = {
    child: !!s.child && !findChild(catalog, s.child),
    columns: idx(s.columns, missing),
    groups: idx(s.groups, (g) => missing(g.field)),
    measures: idx(s.measures, (m) => missing(m.field) || missing(m.condition?.field) || (m.kind === 'countChild' && !findChild(catalog, s.child))),
    filters: idx(s.filters, (f) => missing(f.field)),
    // sort 的鍵不是量值 Id 時是欄位鍵（source:fieldId:via）；其他字串後端忽略
    sort: idx(s.sort, (x) => !s.measures.some((m) => m.id === x.key) && /^\w+:-?\d+:\d*$/.test(x.key) && !known.has(x.key)),
    primaryDate: missing(s.primaryDateField),
    any: false,
  };
  u.any = u.child || u.primaryDate || [u.columns, u.groups, u.measures, u.filters, u.sort].some((l) => l.length > 0);
  return u;
}

export function canSave(s: DesignerState, catalog: ModuleCatalog): boolean {
  return compactI18n(s.name) !== undefined && !s.hasHidden && !unavailableRefs(s, catalog).any && ([0, 1, 2, 3] as const).every((i) => canAdvance(s, i));
}

/** 列結構（s3b4）：開啟時一般分組版面的設定一律清掉（後端也不收並存），關閉就回到一般版面。 */
export function setLayoutOn(s: DesignerState, on: boolean) {
  if (!on) { s.layout = null; return; }
  s.groups = []; s.subtotals = false; s.topN = null; s.viz = 'table'; s.sort = [];
  s.layout = { kind: 'statement', columnGroup: null, lines: [] };
}

/** 新增一列，代號取 l1、l2…第一個沒被用過的（公式用 {代號} 引用）。 */
export function addLine(s: DesignerState, type: 'heading' | 'data' | 'formula', label: I18nText): void {
  if (!s.layout) return;
  const used = new Set(s.layout.lines.map((l) => l.id));
  let n = s.layout.lines.length + 1;
  while (used.has(`l${n}`)) n++;
  s.layout.lines.push({
    id: `l${n}`, type, label, filters: type === 'data' ? [] : null, valueField: null, expand: null, expression: type === 'formula' ? '' : null,
    negate: false, indent: 0, bold: type !== 'data', format: 'number', decimals: null,
  });
}

export function moveLine(s: DesignerState, index: number, delta: -1 | 1) {
  const lines = s.layout?.lines;
  const to = index + delta;
  if (!lines || to < 0 || to >= lines.length) return;
  [lines[index], lines[to]] = [lines[to]!, lines[index]!];
}

/** 欄分組設了就只能有一個量值、期間只能是本期（後端規則）；回傳是否違反，畫面上提示。 */
export function layoutColumnConflict(s: DesignerState): 'measures' | 'window' | null {
  if (!s.layout?.columnGroup) return null;
  if (s.measures.length !== 1) return 'measures';
  return s.measures.some((m) => m.window) ? 'window' : null;
}
