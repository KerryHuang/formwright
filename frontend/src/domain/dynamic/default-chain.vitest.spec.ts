import { describe, expect, it } from 'vitest';
import cases from '../../../../shared/default-chain-cases.json';
import { defaultChainPatch, resolveDefaultChain } from './default-chain';

describe('resolveDefaultChain（共用案例，s2f §8.1）', () => {
  for (const c of cases.cases) {
    it(c.name, () => {
      expect(resolveDefaultChain(c.candidates)).toEqual(c.expected);
    });
  }
});

describe('defaultChainPatch（未手改才帶入，同 fillPatch 的 untouched 判斷）', () => {
  it('新列本欄空白時帶入', () => {
    expect(defaultChainPatch('f_9', [null, 5], {})).toEqual({ f_9: 5 });
  });
  it('新列已手填不覆蓋', () => {
    expect(defaultChainPatch('f_9', [null, 5], { f_9: 3 })).toEqual({});
  });
  it('既有列沒手改：照鏈重算，含求值為空', () => {
    expect(defaultChainPatch('f_9', [8], { f_9: 5 }, { f_9: 5 })).toEqual({ f_9: 8 });
    expect(defaultChainPatch('f_9', [null], { f_9: 5 }, { f_9: 5 })).toEqual({ f_9: null });
  });
  it('既有列已手改不覆蓋', () => {
    expect(defaultChainPatch('f_9', [8], { f_9: 6 }, { f_9: 5 })).toEqual({});
  });
  it('修正輪 1：值等於上次自動帶入的值，視為未手改照鏈重算', () => {
    expect(defaultChainPatch('f_9', [3], { f_9: 10 }, undefined, { f_9: 10 })).toEqual({ f_9: 3 });
    expect(defaultChainPatch('f_9', [3], { f_9: 10 }, { f_9: 5 }, { f_9: 10 })).toEqual({ f_9: 3 });
  });
  it('修正輪 1：自動帶入後手改，不覆蓋', () => {
    expect(defaultChainPatch('f_9', [3], { f_9: 7 }, undefined, { f_9: 10 })).toEqual({});
  });
});
