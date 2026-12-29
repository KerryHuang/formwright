import type { ReportColumn, ReportGroupResult } from 'src/domain/dynamic/report-types';

const EPOCH_DAY_NUMBER = 719162; // DateOnly(1970-01-01).DayNumber

/** DateOnly.DayNumber（0001-01-01 為 0）換成 yyyy-MM-dd。 */
export function dayNumberToDate(n: number): string {
  return new Date((n - EPOCH_DAY_NUMBER) * 86_400_000).toISOString().slice(0, 10);
}

/**
 * 量值與明細格的顯示：ratio 是 0 到 1 的比例；dayNumber 換成日期；沒有值顯示破折號。decimals 是量值設定的固定小數位數（#153）；
 * 沒有固定位數時，amountDecimals 是金額要補零到的位數（#532），超過的位數照留。
 */
export function formatValue(
  v: string | number | null | undefined, valueType: string, locale: string, decimals?: number | null, amountDecimals?: number | null,
): string {
  if (v === null || v === undefined || v === '') return '—';
  if (typeof v === 'string') return v;
  const digits = decimals != null ? { minimumFractionDigits: decimals, maximumFractionDigits: decimals }
    : { minimumFractionDigits: amountDecimals ?? 0, maximumFractionDigits: Math.max(4, amountDecimals ?? 0) };
  switch (valueType) {
    case 'dayNumber': return dayNumberToDate(v);
    case 'ratio': return `${(v * 100).toLocaleString(locale, { maximumFractionDigits: 1 })}%`;
    case 'percent': return `${v.toLocaleString(locale, digits)}%`;
    default: return v.toLocaleString(locale, digits);
  }
}

/** 多個分組欄位的標籤合成一個類別名稱。 */
export const groupName = (g: ReportGroupResult) => g.groupLabels.join(' / ');
