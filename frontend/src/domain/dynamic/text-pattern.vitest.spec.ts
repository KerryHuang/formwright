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

  // 審查必修：瀏覽器是回溯式引擎，.NET NonBacktracking 收得下的病態樣式不能拿來即時比，否則卡住整個分頁
  it('does not run catastrophic patterns on long input', () => {
    const long = 'a'.repeat(5000) + 'c';
    const started = performance.now();
    for (const p of ['(a+)+b', '(a|aa)+b', '(a*)*b', 'a*a*a*a*a*a*a*a*a*a*b', '(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)(?:a|a)b'])
      expect(matchesPattern(p, long)).toBeNull();
    expect(violatesPattern('(a+)+b', long, undefined)).toBe(false);   // 判斷不到不先擋，後端照樣必驗
    expect(performance.now() - started).toBeLessThan(1000);
  });

  it('still checks ordinary patterns, including short inputs of riskier ones', () => {
    expect(matchesPattern(String.raw`[0-9]{8}`, '1234567')).toBe(false);
    expect(matchesPattern(String.raw`-?\d+(\.\d+)?`, '12.5')).toBe(true);
    expect(matchesPattern(String.raw`-?\d+(\.\d+)?`, '12.')).toBe(false);
    expect(matchesPattern(String.raw`[A-Z]+-\d+`, 'AB-12')).toBe(true);
    expect(matchesPattern(String.raw`(?<yy>\d{4})/\p{Nd}{2}`, '2026/12')).toBe(true);
    expect(matchesPattern('(a+)+b', 'aaab')).toBe(true);   // 短到上界夠小就照常比
    expect(matchesPattern('(a+)+b', 'aaac')).toBe(false);
  });

  it('cannot judge back-references or lookaround', () => {
    expect(matchesPattern(String.raw`(a)\1`, 'aa')).toBeNull();
    expect(matchesPattern('(?=a)a', 'a')).toBeNull();
    expect(matchesPattern('(?<!b)a', 'a')).toBeNull();
  });
});
