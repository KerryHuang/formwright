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

  it('不同實例的物件，內容相同就相同、內容不同就不同', () => {
    expect(sameValue({ a: 1, b: [2] }, { a: 1, b: [2] })).toBe(true);
    expect(sameValue({ a: 1, b: [2] }, { a: 1, b: [3] })).toBe(false);
  });

  it('刻意鎖定：鍵插入順序不同的物件判為不同（比序列化字串，不是深比較）', () => {
    expect(sameValue({ a: 1, b: 2 }, { b: 2, a: 1 })).toBe(false);
  });
});
