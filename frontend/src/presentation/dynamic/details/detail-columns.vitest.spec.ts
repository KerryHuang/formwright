import { describe, expect, it } from 'vitest';
import type { FieldConfig, FieldType, SchemaField } from 'src/domain/dynamic/types';
import { secondaryKeys } from './detail-columns';

const field = (id: number, type: FieldType, config: Partial<FieldConfig> = {}): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': `欄${id}` }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, ...config },
});

describe('secondaryKeys（#278）', () => {
  const fields = [
    field(1, 'autonumber'), field(2, 'formula'), field(3, 'rollup'), field(4, 'decimal', { readOnly: true }),
    field(5, 'reference', { fill: { mode: 'lock', map: [{ from: 90, to: 6 }] } }), field(6, 'text'),
    field(7, 'reference', { fill: { mode: 'default', map: [{ from: 91, to: 8 }] } }), field(8, 'text'),
    field(9, 'reference', { derive: [{ from: 92, to: 10 }] }), field(10, 'decimal'),
  ];

  it('收計算、唯讀、鎖定帶入的欄；預設帶入與追溯推得的欄仍是輸入欄', () => {
    expect([...secondaryKeys(fields, new Set())]).toEqual(['f_1', 'f_2', 'f_3', 'f_4', 'f_6']);
  });

  it('伺服器開放手動登記的欄不收', () => {
    expect(secondaryKeys(fields, new Set(['f_4'])).has('f_4')).toBe(false);
  });
});
