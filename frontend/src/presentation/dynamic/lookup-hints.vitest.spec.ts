import { describe, expect, it } from 'vitest';
import type { DynamicRecord } from 'src/domain/dynamic/types';
import { hintLines } from './lookup-hints';

const t = (key: string, params?: Record<string, unknown>) => `${key}:${JSON.stringify(params ?? {})}`;
const record = (hints: DynamicRecord['hints']) => ({ hints } as DynamicRecord);

describe('hintLines', () => {
  it('沒有提示時不顯示', () => {
    expect(hintLines(record(undefined), 'f_1', t)).toEqual([]);
  });

  it('只有查到的日期：一行一般色', () => {
    const lines = hintLines(record([{ field: 'f_1', kind: 'asOf', params: { date: '2026-12-04' } }]), 'f_1', t);
    expect(lines).toEqual([{ text: 'dynamic.hints.asOf:{"date":"2026-12-04"}', warn: false }]);
  });

  it('過期時只說過期，偏離另起一行，都用警示色；別的欄位的提示不混進來', () => {
    const lines = hintLines(record([
      { field: 'f_1', kind: 'asOf', params: { date: '2026-12-04' } },
      { field: 'f_1', kind: 'stale', params: { date: '2026-12-04', days: 16 } },
      { field: 'f_1', kind: 'deviation', params: { expected: 31.8, percent: 10.06 } },
      { field: 'f_2', kind: 'asOf', params: { date: '2026-12-01' } },
    ]), 'f_1', t);
    expect(lines).toEqual([
      { text: 'dynamic.hints.stale:{"date":"2026-12-04","days":16}', warn: true },
      { text: 'dynamic.hints.deviation:{"expected":31.8,"percent":10.06}', warn: true },
    ]);
  });
});
