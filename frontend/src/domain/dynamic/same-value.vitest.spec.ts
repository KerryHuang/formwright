import { describe, expect, it } from 'vitest';
import { sameValue } from './same-value';

describe('sameValue', () => {
  it('null 與 undefined 都是「沒有值」', () => {
    expect(sameValue(undefined, null)).toBe(true);
  });

  it('空字串、0、false 不等於沒有值', () => {
    expect([sameValue('', null), sameValue(0, null), sameValue(false, null)]).toEqual([false, false, false]);
  });

  it('陣列與物件比內容（順序有別），型別不同就不同', () => {
    expect(sameValue([1, 2], [1, 2])).toBe(true);
    expect(sameValue([1, 2], [2, 1])).toBe(false);
    expect(sameValue(1, '1')).toBe(false);
  });
});
