import { describe, expect, it } from 'vitest';
import { formatBytes, formatMegabytes } from './format-bytes';

describe('formatBytes', () => {
  it.each([
    [0, '0 B'],
    [1023, '1,023 B'],
    [1024, '1 KB'],
    [1536, '1.5 KB'],
    [1.5 * 1024 ** 2, '1.5 MB'],
    [1024 ** 2 - 1, '1 MB'], // 進位後滿 1024 就升單位，不顯示「1,024 KB」
    [1024 ** 3 - 1, '1 GB'],
    [1024 ** 2, '1 MB'],
    [1024 ** 3, '1 GB'],
    [2048 * 1024 ** 4, '2,048 TB'],
  ])('%d → %s', (n, text) => {
    expect(formatBytes(n, 'zh-TW')).toBe(text);
  });

  it('小數點與千分位照語系', () => {
    expect(formatBytes(1536, 'vi')).toBe('1,5 KB');
    expect(formatBytes(1023, 'vi')).toBe('1.023 B');
    expect(formatBytes(1536, 'en-US')).toBe('1.5 KB');
  });
});

describe('formatMegabytes', () => {
  it('固定 MB、只回數字、最多兩位小數、照語系', () => {
    expect(formatMegabytes(5 * 1024 ** 2, 'zh-TW')).toBe('5');
    expect(formatMegabytes(1.25 * 1024 ** 2, 'zh-TW')).toBe('1.25');
    expect(formatMegabytes(10240, 'zh-TW')).toBe('0.01');
    expect(formatMegabytes(1.5 * 1024 ** 2, 'vi')).toBe('1,5');
  });
});

describe('邊界與非法輸入', () => {
  it('B 依整數精度判斷升級，不顯示「1,024 B」', () => {
    expect(formatBytes(1023.4, 'zh-TW')).toBe('1,023 B');
    expect(formatBytes(1023.5, 'zh-TW')).toBe('1 KB');
  });

  it('負數照絕對值換單位再加負號；捨入成 0 不帶負號', () => {
    expect(formatBytes(-1536, 'zh-TW')).toBe('-1.5 KB');
    expect(formatBytes(-1023.5, 'zh-TW')).toBe('-1 KB');
    expect(formatBytes(-0.2, 'zh-TW')).toBe('0 B');
    expect(formatBytes(-0, 'zh-TW')).toBe('0 B');
    expect(formatMegabytes(-1.5 * 1024 ** 2, 'zh-TW')).toBe('-1.5');
  });

  it.each([NaN, Infinity, -Infinity])('非有限數 %d → —', (n) => {
    expect(formatBytes(n, 'zh-TW')).toBe('—');
    expect(formatMegabytes(n, 'zh-TW')).toBe('—');
  });

  it.each(['zh_TW', ''])('格式錯誤的 locale「%s」退回預設格式，不拋例外', (bad) => {
    const num = (1.5).toLocaleString(undefined, { maximumFractionDigits: 1 });
    expect(formatBytes(1536, bad)).toBe(`${num} KB`);
    expect(formatMegabytes(1.5 * 1024 ** 2, bad)).toBe(num);
  });
});
