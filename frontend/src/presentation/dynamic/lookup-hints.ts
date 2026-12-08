import type { DynamicRecord } from 'src/domain/dynamic/types';

type Translate = (key: string, params?: Record<string, unknown>) => string;

/** 一個欄位旁要顯示的提示文字（tx1a §5.4 第 5 點）：過期時只說過期（已含日期），否則說查到的日期；偏離另起一行。warn 用警示色。 */
export function hintLines(record: DynamicRecord, fieldKey: string, t: Translate): { text: string; warn: boolean }[] {
  const mine = (record.hints ?? []).filter((h) => h.field === fieldKey);
  const stale = mine.find((h) => h.kind === 'stale');
  const asOf = mine.find((h) => h.kind === 'asOf');
  const deviation = mine.find((h) => h.kind === 'deviation');
  const lines: { text: string; warn: boolean }[] = [];
  if (stale) lines.push({ text: t('dynamic.hints.stale', stale.params), warn: true });
  else if (asOf) lines.push({ text: t('dynamic.hints.asOf', asOf.params), warn: false });
  if (deviation) lines.push({ text: t('dynamic.hints.deviation', deviation.params), warn: true });
  return lines;
}
