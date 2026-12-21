import { describe, expect, it } from 'vitest';
import { indentOf, levelMark, MAX_INDENT, parseQty, statusKey } from './structure';

describe('structure explode view', () => {
  it('indents one step per level, capped at three', () => {
    expect([1, 2, 3, 4, 5, 20].map(indentOf)).toEqual([0, 1, 2, 3, 3, 3]);
    expect(indentOf(0)).toBe(0);
    expect(MAX_INDENT).toBe(3);
  });

  it('marks every level so deep rows stay readable on phone cards', () => {
    expect(levelMark(1)).toBe('L1');
    expect(levelMark(12)).toBe('L12');
  });

  it('only warns for components without an active version or without a structure', () => {
    expect(statusKey('ok')).toBeNull();
    expect(statusKey('none')).toBe('structures.status.none');
    expect(statusKey('noActive')).toBe('structures.status.noActive');
  });

  it('blank quantity falls back to the base, bad input is not sent', () => {
    expect(parseQty('')).toBeNull();
    expect(parseQty(null)).toBeNull();
    expect(parseQty('7')).toBe(7);
    expect(parseQty(2.5)).toBe(2.5);
    expect(parseQty('0')).toBeUndefined();
    expect(parseQty('-1')).toBeUndefined();
    expect(parseQty('abc')).toBeUndefined();
  });
});
