import { describe, expect, it } from 'vitest';
import { matchesPattern, violatesPattern } from './text-pattern';

// s3c K-10（T-K6）：前端同一樣式即時提示；後端必驗
describe('text pattern', () => {
  const code = String.raw`[A-Z]{2}\d{8}`;

  it('matches the whole value', () => {
    expect(matchesPattern(code, 'AB12345678')).toBe(true);
    expect(matchesPattern(code, 'ab12345678')).toBe(false);
    expect(matchesPattern(code, 'AB1234567')).toBe(false);
    expect(matchesPattern(code, 'XAB12345678')).toBe(false);
    expect(matchesPattern(code, ' AB12345678 ')).toBe(true);   // 同後端先去頭尾空白
  });

  it('cannot judge patterns the browser does not compile', () => {
    expect(matchesPattern('a)|(b', 'a')).toBeNull();
    expect(matchesPattern('[a-', 'a')).toBeNull();
  });

  it('only flags new or changed values that surely do not match', () => {
    expect(violatesPattern(code, 'ab', undefined)).toBe(true);
    expect(violatesPattern(code, 'legacy', 'legacy')).toBe(false);   // 未變動的舊值豁免
    expect(violatesPattern(code, 'legacy-2', 'legacy')).toBe(true);
    expect(violatesPattern(undefined, 'anything', undefined)).toBe(false);
    expect(violatesPattern(code, '', undefined)).toBe(false);
    expect(violatesPattern('a)|(b', 'zzz', undefined)).toBe(false);   // 判斷不到不先擋，交給後端
  });
});
