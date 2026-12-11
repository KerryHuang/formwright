import { describe, expect, it } from 'vitest';
import { formatLocalMinute } from './format-minute';

/** 絕對時間點在測試環境時區下應顯示的字串；用 Date.UTC 給時間點，不經過字串解析。 */
const localText = (utcMs: number) => {
  const d = new Date(utcMs);
  const two = (n: number) => String(n).padStart(2, '0');
  return `${d.getFullYear()}-${two(d.getMonth() + 1)}-${two(d.getDate())} ${two(d.getHours())}:${two(d.getMinutes())}`;
};

describe('formatLocalMinute', () => {
  it('沒帶時區的字串照原本的牆上時間顯示到分鐘', () => {
    expect(formatLocalMinute('2026-01-05T09:07:59')).toBe('2026-01-05 09:07');
  });

  it('沒帶時區的字串落在瀏覽器日光節約跳時缺口也原樣顯示', () => {
    const original = process.env.TZ;
    process.env.TZ = 'America/New_York';
    try {
      // 確認時區切換真的生效：經 Date 解析會落到 03:30
      expect(new Date('2026-03-08T02:30:00').getHours()).toBe(3);
      expect(formatLocalMinute('2026-03-08T02:30:00')).toBe('2026-03-08 02:30');
    } finally {
      if (original === undefined) delete process.env.TZ;
      else process.env.TZ = original;
    }
  });

  it('帶時區的字串換成瀏覽器時區', () => {
    expect(formatLocalMinute('2026-11-10T01:00:00Z')).toBe(localText(Date.UTC(2026, 10, 10, 1, 0)));
  });

  it('正偏移照偏移換算，UTC 時間點落在前一天（跨年）', () => {
    expect(formatLocalMinute('2026-01-01T09:07:00+14:00')).toBe(localText(Date.UTC(2025, 11, 31, 19, 7)));
  });

  it('負偏移照偏移換算，UTC 時間點落在後一天（跨年）', () => {
    expect(formatLocalMinute('2026-12-31T20:30:00-10:00')).toBe(localText(Date.UTC(2027, 0, 1, 6, 30)));
  });
});
