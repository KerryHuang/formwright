import { describe, expect, it } from 'vitest';
import { formatLocalMinute } from './format-minute';

describe('formatLocalMinute', () => {
  it('沒帶時區的字串照原本的牆上時間顯示到分鐘', () => {
    expect(formatLocalMinute('2026-01-05T09:07:59')).toBe('2026-01-05 09:07');
  });

  it('帶時區的字串換成瀏覽器時區', () => {
    const iso = '2026-11-10T01:00:00Z';
    const d = new Date(iso);
    const two = (n: number) => String(n).padStart(2, '0');
    expect(formatLocalMinute(iso)).toBe(`${d.getFullYear()}-${two(d.getMonth() + 1)}-${two(d.getDate())} ${two(d.getHours())}:${two(d.getMinutes())}`);
  });
});
