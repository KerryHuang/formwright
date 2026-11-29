import { describe, expect, it } from 'vitest';
import { formatValue } from './report-format';

describe('formatValue decimals (#153)', () => {
  it('without a setting keeps up to four decimals', () => {
    expect(formatValue(4.857142857, 'number', 'zh-TW')).toBe('4.8571');
    expect(formatValue(3, 'number', 'zh-TW', null)).toBe('3');
  });

  it('with a setting pads and rounds to that many decimals, for numbers and percents', () => {
    expect(formatValue(4.857142857, 'number', 'zh-TW', 1)).toBe('4.9');
    expect(formatValue(3, 'number', 'zh-TW', 1)).toBe('3.0');
    expect(formatValue(1234.5, 'number', 'zh-TW', 0)).toBe('1,235');
    expect(formatValue(12.345, 'percent', 'zh-TW', 2)).toBe('12.35%');
  });
});
