import type { I18nText } from './types';
import { addDays, addMonths, dayNumber, startOfMonth, startOfWeek } from './task-gantt';

/**
 * 核心工作日曆（HRM 設計 §6.1、§6.2）：班別、例外日、匯入結果的型別與月曆用的純函式。
 * 日期一律是 yyyy-MM-dd 字串；今天與週起始日由伺服器回，前端不自己算。
 */
export type WeekDayKind = 'work' | 'rest' | 'off';
export type CalendarDayKind = 'holiday' | 'workday';
/** 某天實際怎麼算：例外日優先，否則看預設班別的週型態。 */
export type EffectiveDayKind = WeekDayKind | CalendarDayKind;

export const WEEK_DAY_KINDS: WeekDayKind[] = ['work', 'rest', 'off'];
export const CALENDAR_DAY_KINDS: CalendarDayKind[] = ['holiday', 'workday'];

export interface WorkBreak {
  start: string;
  end: string;
}

export interface WorkScheduleInput {
  code: string;
  name: I18nText;
  start: string;
  end: string;
  breaks: WorkBreak[];
  /** 週一到週日，7 個。 */
  weekPattern: WeekDayKind[];
  isDefault: boolean;
  active: boolean;
  sortOrder: number;
}

export interface WorkSchedule extends WorkScheduleInput {
  id: number;
  dailyHours: number;
}

export interface CalendarDay {
  date: string;
  kind: CalendarDayKind;
  name: I18nText;
}

export interface WorkCalendar {
  schedules: WorkSchedule[];
  days: CalendarDay[];
  /** 休息時段上限（技術限制，伺服器給）。 */
  maxBreaks: number;
  today: string;
  /** 政策 calendar.weekStart，例如 monday。 */
  weekStart: string;
}

export interface CalendarImportChange {
  line: number;
  date: string;
  kind: string;
  name: string;
  /** add 新增例外日、update 覆蓋、remove 和預設班別相同而移除例外日。 */
  change: 'add' | 'update' | 'remove';
}

export interface CalendarImportResult {
  changes: CalendarImportChange[];
  errors: { line: number; message: string }[];
  unchanged: number;
  skipped: number;
  /** 預覽依據的檔案與日曆狀態；確認時帶回，不同時後端回 409 calendarImportStale。 */
  fingerprint: string;
}

/** 星期一為 0 的星期序（週型態的索引）。 */
export const mondayIndex = (iso: string): number => (((dayNumber(iso) + 3) % 7) + 7) % 7;

/** 月曆一頁：從該月一日所在週的週起始日排到月底那週結束，固定是 7 的倍數。 */
export function monthCells(month: string, weekStart: string): string[] {
  const first = startOfMonth(month);
  const last = addDays(addMonths(first, 1), -1);
  const cells: string[] = [];
  for (let d = startOfWeek(first, weekStart); dayNumber(d) <= dayNumber(last) || cells.length % 7 !== 0; d = addDays(d, 1)) cells.push(d);
  return cells;
}

/** 某天實際怎麼算；沒有預設班別時（不應發生）只看例外日，其餘當上班日。 */
export function effectiveKind(iso: string, exceptions: ReadonlyMap<string, CalendarDay>, schedule: WorkSchedule | undefined): EffectiveDayKind {
  const ex = exceptions.get(iso);
  if (ex) return ex.kind;
  return schedule?.weekPattern[mondayIndex(iso)] ?? 'work';
}

/** 不上班的日子：放假例外日，或週型態的休息日、例假日；補班日與上班日都算上班。 */
export const isOffDay = (k: EffectiveDayKind): boolean => k === 'holiday' || k === 'rest' || k === 'off';

