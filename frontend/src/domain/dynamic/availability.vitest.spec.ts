import { describe, expect, it } from 'vitest';
import { availabilityQuery, hintDims, type AvailabilityHint } from './availability';

const hint: AvailabilityHint = { allocationModuleKey: 'hold', dims: [{ side: 'line', fieldKey: 'f_1' }, { side: 'header', fieldKey: 'f_9' }] };

describe('hintDims', () => {
  it('依維度順序從列與表頭取值', () => {
    expect(hintDims(hint, { f_1: '12' }, { f_9: 7 })).toEqual([12, 7]);
  });
  it('較細的維度沒值時填 null（不限）', () => {
    expect(hintDims(hint, { f_1: 12 }, {})).toEqual([12, null]);
    expect(hintDims(hint, { f_1: 12 }, undefined)).toEqual([12, null]);
  });
  it('第一個維度沒值就不查', () => {
    expect(hintDims(hint, { f_1: null }, { f_9: 7 })).toBeNull();
    expect(hintDims(hint, { f_1: '' }, { f_9: 7 })).toBeNull();
    expect(hintDims(hint, {}, { f_9: 7 })).toBeNull();
  });
});

describe('availabilityQuery（審查 S2）', () => {
  it('first 另放、其餘進 where，沒選的不帶', () => {
    expect(availabilityQuery({ first: '12', '34': 'opt_5', '56': null })).toEqual({ first: '12', where: { '34': 'opt_5' } });
    expect(availabilityQuery({})).toEqual({ first: null, where: {} });
  });
});
