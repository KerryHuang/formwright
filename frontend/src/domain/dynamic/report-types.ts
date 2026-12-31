import type { I18nText } from './types';
/** 對應後端 ReportService/Data/ReportResponses.cs 與 Domain/Reports/ReportDefinition.cs。 */

/** unshared（卡片的報表已不再分享給他）與 reportGone（報表已不存在）只會出現在儀表板卡片。 */
export type ReportState = 'ok' | 'empty' | 'restricted' | 'fieldMissing' | 'moduleDisabled' | 'tooMany' | 'unshared' | 'reportGone';
export type ReportViz = 'table' | 'indicator' | 'line' | 'bar' | 'donut';
/** 報表資料來源：module 是動態模組（缺省），tasks、taskEvents 是系統資料來源（看板設計 §7.1）。 */
export type ReportDataset = 'module' | 'tasks' | 'taskEvents';
/** GET /reports/datasets 的一筆。 */
export interface ReportDatasetItem { dataset: Exclude<ReportDataset, 'module'>; name: string }
/** 報表頁上方的暫時篩選（不存檔）：期間取代報表設定的區間，部門只有任務資料來源看（看板設計 §8.2）。 */
export interface ReportRunFilter { range: ReportDateRange | null; departmentIds: number[]; includeSubDepartments: boolean }
export const NO_RUN_FILTER: ReportRunFilter = { range: null, departmentIds: [], includeSubDepartments: true };

/** Role: group|measure|field；ValueType: text|number|percent|date|dateTime|ratio|dayNumber（DayNumber 為 DateOnly.DayNumber）。 */
/** amountDecimals（#532）：金額加總欄補零的位數，位數來源全部相同才有；只補不捨，和固定位數的 decimals 不同。 */
export interface ReportColumn { key: string; label: string; role: 'group' | 'measure' | 'field'; valueType: string; decimals?: number | null; amountDecimals?: number | null }
/** rank：只有定義了前 N 名才有，競賽排名（並列同名次，s3b3 設計 §6.2）。 */
export interface ReportGroupResult { groupKeys: string[]; groupLabels: string[]; values: Record<string, number | null>; rank?: number | null }
/** 小計（s3b3 §5）：用前 level 個分組重算的量值，不是下層相加；keys、labels 是前 level 個分組。 */
export interface ReportSubtotal { level: number; keys: string[]; labels: string[]; values: Record<string, number | null> }
/** 「其他」（s3b3 §6.3）：前 N 名以外併成的一列；parentKeys 是所屬的上層分組（全部分組一起排時為空）；不可相加的量值為 null。 */
export interface ReportOthers { parentKeys: string[]; parentLabels: string[]; values: Record<string, number | null> }
export interface ReportAppliedRange { from: string; to: string; kind: string; n?: number | null }
export interface ReportDateRange { kind: string; n?: number | null }
/** 「近 N 天／週／月」的 N：上限由 GET /me limits.reportRangeN 提供，預設值是各處選到 last* 時的起始 N。 */
export const REPORT_RANGE_DEFAULT_N = 30;

export interface ReportResult {
  state: ReportState;
  message?: string | null;
  rowMeaning: string;
  columns: ReportColumn[];
  groups?: ReportGroupResult[] | null;
  total?: Record<string, number | null> | null;
  /** 每列順序對齊 columns 中 role 為 field 的欄。 */
  detailRows?: (string | number | null)[][] | null;
  /** 與 detailRows 逐列逐欄對齊的金額補零位數（#532）；null 的格子照原樣。 */
  detailDecimals?: (number | null)[][] | null;
  /** 明細的總列數，含沒有回傳的列。 */
  detailTotal?: number | null;
  /** 明細超過畫面上限，detailRows 只有前面幾列；總計仍依全部列計算。下鑽另看 truncated。 */
  detailTruncated?: boolean;
  dedupedNote: boolean;
  basisDate: string;
  /** basisDate 與後端的今天不同（Demo 資料日期停在產生那天）。 */
  basisIsFrozen?: boolean;
  appliedRange?: ReportAppliedRange | null;
  /** 只有任務資料來源且有明細時有值，與 detailRows 逐列對齊（taskEvents 同一任務的兩列對回同一個 Id）。 */
  taskIds?: number[] | null;
  /** 各層小計（定義開了小計才有）；Groups 不變，圖表忽略它。 */
  subtotals?: ReportSubtotal[] | null;
  /** 前 N 名的「其他」（定義開了才有）。 */
  others?: ReportOthers[] | null;
  /** 列結構報表的結果（s3b4）；有值時畫面用損益表式的表格，groups 為空。 */
  statement?: ReportStatement | null;
}
/** 列結構結果（s3b4 §8.4）：values 對齊 columns；標題列沒有數字；children 是展開的子列。百分比是小數（0.4＝40%）。 */
export interface StatementColumn { key: string; label: string; measureId: string; valueType: string; decimals?: number | null; amountDecimals?: number | null }
export interface StatementLine {
  id: string; type: 'heading' | 'data' | 'formula'; label: string; indent: number; bold: boolean; format: 'number' | 'percent'; decimals?: number | null;
  values: (number | null)[]; expandKey?: string | null; children?: StatementLine[] | null;
}
/** 列結構下鑽（s3b4 §8.5）：點哪一列、哪一欄（columnKey 空是合計欄）、哪個展開子列。 */
export interface StatementDrill { lineId: string; columnKey: string | null; expandKey: string | null; measureId: string | null }
export interface ReportStatement { columns: StatementColumn[]; lines: StatementLine[] }
export interface DrillResult extends ReportResult { truncated: boolean }

export interface ReportItem {
  id: number;
  /** 多語名稱，畫面用 resolveI18n 依目前語系解析（名稱多語設計 §6.2）。 */
  name: I18nText;
  ownerName: string;
  isOwner: boolean;
  sharedGroupIds: number[];
  mainModuleKey: string;
  /** 內建報表（看板設計 §8.3、kr3）：人人看得到，不能改、刪、分享，可另存；ownerName 是空字串，畫面顯示「系統」。 */
  builtIn?: boolean;
  builtInCode?: string | null;
  /** 內建報表的四語說明（後端目錄提供）；一般報表為 null。 */
  description?: I18nText | null;
}

export interface ReportFieldRef { source: string; fieldId: number; viaFieldId?: number | null }
/** hidden 為 true 時觀看者看不到條件值（後端遮蔽），沒有 value。 */
export interface ReportFilter { field: ReportFieldRef; op: string; value?: unknown; hidden?: boolean }
/** label 是量值的自訂名稱（kr3）：內建報表帶、另存照抄；設計器只保留不提供編輯，條件改了就清掉（Q3）。 */
/**
 * 報表分組。blankLabel：空值的顯示字；dueSoonDays：日期分組的到期提醒天數欄位（s2g5 D-126，格式 22）。
 * 兩者由積木包宣告，設計器不編輯、只保留，另存與存回時不能丟。
 */
export interface ReportGroup { field: ReportFieldRef; bucket?: string | null; blankLabel?: I18nText | null; dueSoonDays?: ReportFieldRef | null; ageBreaks?: number[] | null }

/** decimals 只給 avg、median：顯示的小數位數（#153），沒設照預設顯示。 */
export interface ReportMeasure { id: string; kind: string; field?: ReportFieldRef | null; condition?: ReportFilter | null; label?: I18nText; decimals?: number; window?: ReportWindow | null }
/** 量值的期間基準（s3b4 §7）：沒設是本期；from 是 rangeStart|fiscalYearStart|beginning，to 是 rangeEnd|beforeRangeStart。 */
export interface ReportWindow { from: string; to: string }
/** 量值期間的五種選法（s3b4 §7.2）；null 是本期。 */
export const REPORT_WINDOWS: { key: string; window: ReportWindow | null }[] = [
  { key: 'thisPeriod', window: null },
  { key: 'opening', window: { from: 'beginning', to: 'beforeRangeStart' } },
  { key: 'closing', window: { from: 'beginning', to: 'rangeEnd' } },
  { key: 'yearToDate', window: { from: 'fiscalYearStart', to: 'rangeEnd' } },
  { key: 'yearStartToOpening', window: { from: 'fiscalYearStart', to: 'beforeRangeStart' } },
];
export const windowKey = (w: ReportWindow | null | undefined) =>
  REPORT_WINDOWS.find((x) => (x.window?.from ?? '') === (w?.from ?? '') && (x.window?.to ?? '') === (w?.to ?? ''))?.key ?? 'thisPeriod';
/** 列結構（s3b4 §8.1）：filters、valueField、expand 用的欄位引用與一般報表同一種。 */
export interface ReportLine {
  id: string; type: 'heading' | 'data' | 'formula'; label: I18nText; filters?: ReportFilter[] | null; valueField?: ReportFieldRef | null;
  expand?: { field: ReportFieldRef; hideZero: boolean } | null; expression?: string | null; negate: boolean; indent: number; bold: boolean;
  format: 'number' | 'percent'; decimals?: number | null;
}
/** columnGroup.ageBreaks：bucket 是 age（帳齡分段，s3c5 K-06）時的分段界線天數，由小到大。 */
export interface ReportLayout { kind: 'statement'; columnGroup?: { field: ReportFieldRef; bucket?: string | null; ageBreaks?: number[] | null } | null; lines: ReportLine[] }
export interface ReportChild { moduleKey: string; linkFieldId: number }
export interface ReportSort { key: string; desc: boolean }
/** 前 N 名（s3b3 §6.1）：by 是量值 Id；scope：all 全部分組一起排，perParent 最後一層在各自的上層分組內排；others 其餘併成「其他」。 */
export interface ReportTopN { n: number; by: string; desc: boolean; scope: 'all' | 'perParent'; others: boolean }
export interface ReportDefinition {
  version: number;
  /** 省略等於 module；任務資料來源的 mainModuleKey 為空字串。 */
  dataset?: ReportDataset;
  mainModuleKey: string;
  child?: ReportChild | null;
  columns: ReportFieldRef[];
  groups: ReportGroup[];
  measures: ReportMeasure[];
  filters: ReportFilter[];
  primaryDateField?: ReportFieldRef | null;
  dateRange?: ReportDateRange | null;
  sort?: ReportSort[];
  viz: ReportViz;
  /** 顯示除最後一層以外每一層的小計（兩個以上分組才能開，s3b3 §5）。 */
  subtotals?: boolean;
  topN?: ReportTopN | null;
  /** 列結構（s3b4）；沒有就是一般分組版面。 */
  layout?: ReportLayout | null;
}
export interface ReportDetail extends ReportItem { definition: ReportDefinition; canExport: boolean }

/** 分享對話框的目標群組：只有 id 與名稱（對應後端 ReportShareTarget）。 */
export interface ReportShareTarget { id: number; name: I18nText }

/** 對應後端 GetReportCatalogHandler 的回應；旗標由後端決定，前端不重算。 */
export interface CatalogOption { id: string; label: string; active: boolean }
export interface CatalogField {
  id: number; label: string; type: string; canGroup: boolean; canSum: boolean; canMinMax: boolean; isDate: boolean;
  options?: CatalogOption[] | null;
  /** 參照欄位的目標（module 或 entity）與鍵，挑選器據此決定 light 網址；非參照欄位沒有。 */
  refKind?: string | null; refKey?: string | null;
  /** 參照的是明細列（明細追溯）：沒有可以挑明細的入口，條件只給不必挑值的運算子。 */
  refIsDetail?: boolean;
}
export interface CatalogVia { fieldId: number; label: string; targetKey: string; fields: CatalogField[] }
export interface CatalogChild {
  moduleKey: string; name: string; linkFieldId: number; linkLabel: string; isDetail: boolean; fields: CatalogField[]; via: CatalogVia[];
}
export interface ModuleCatalog { fields: CatalogField[]; via: CatalogVia[]; children: CatalogChild[]; maxDecimals?: number }
export interface CatalogModule { key: string; name: string }
