import { describe, expect, it } from 'vitest';
import type { DynamicRecord, SchemaField } from 'src/domain/dynamic/types';
import { fieldColumn, modifierColumns, modifierLabel } from './field-column';

const t = (key: string) => `[${key}]`;
const row = (modifiedUserId: string) => ({ id: 1, modifiedUserId }) as DynamicRecord;

describe('modifierLabel', () => {
  it('外部資料來源的身分（feed: 開頭）顯示成通用的「資料自動更新」，不帶來源代碼', () => {
    expect(modifierLabel('feed:currency.bot-fx', t)).toBe('[dynamic.modifiedByFeed]');
  });

  it('系統身分（系統寫入的空字串、system）顯示成「系統」', () => {
    expect(modifierLabel('', t)).toBe('[dynamic.modifiedBySystem]');
    expect(modifierLabel('system', t)).toBe('[dynamic.modifiedBySystem]');
  });

  it('一般使用者原樣顯示；沒有值顯示空字串', () => {
    expect(modifierLabel('sales01', t)).toBe('sales01');
    expect(modifierLabel(null, t)).toBe('');
    expect(modifierLabel(undefined, t)).toBe('');
  });
});

describe('modifierColumns', () => {
  it('不是外部資料來源目標的模組不多一欄（不看這頁的資料）', () => {
    expect(modifierColumns({ feedTarget: false }, t)).toEqual([]);
    expect(modifierColumns({}, t)).toEqual([]);
    expect(modifierColumns(undefined, t)).toEqual([]);
  });

  it('外部資料來源的目標模組固定多一個修改者欄，這頁沒有自動更新的記錄也一樣，逐列用同一個對應', () => {
    const cols = modifierColumns({ feedTarget: true }, t);
    expect(cols).toHaveLength(1);
    expect(cols[0]!.label).toBe('[dynamic.modifiedBy]');
    const field = cols[0]!.field as (r: DynamicRecord) => string;
    expect([row('sales01'), row('feed:currency.bot-fx'), row('')].map(field))
      .toEqual(['sales01', '[dynamic.modifiedByFeed]', '[dynamic.modifiedBySystem]']);
  });
});

describe('fieldColumn 金額位數（#532）', () => {
  it('#532 列表同一欄逐列照各記錄的位數補零', () => {
    const f: SchemaField = {
      id: 1, key: 'amount', type: 'formula', label: { 'zh-TW': '金額' }, options: [],
      config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false, resultType: 'currency', scale: 6, scaleFrom: { fieldId: 9 } },
    };
    const value = fieldColumn(f, t, 'zh-TW').field as (r: DynamicRecord) => string;
    const of = (amount: number, scale?: number) =>
      value({ values: { amount }, references: {}, ...(scale === undefined ? {} : { amountScales: { amount: scale } }) } as unknown as DynamicRecord);
    expect([of(1000, 0), of(1000, 2), of(1000)]).toEqual(['1,000', '1,000.00', '1,000']);
  });
});
