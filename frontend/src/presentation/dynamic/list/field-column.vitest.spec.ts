import { describe, expect, it } from 'vitest';
import type { DynamicRecord } from 'src/domain/dynamic/types';
import { modifierColumns, modifierLabel } from './field-column';

const t = (key: string) => `[${key}]`;
const row = (modifiedUserId: string) => ({ id: 1, modifiedUserId }) as DynamicRecord;

describe('modifierLabel', () => {
  it('外部資料來源的身分（feed: 開頭）顯示成通用的「資料自動更新」，不帶來源代碼', () => {
    expect(modifierLabel('feed:currency.bot-fx', t)).toBe('[dynamic.modifiedByFeed]');
  });

  it('一般使用者原樣顯示；沒有值顯示空字串', () => {
    expect(modifierLabel('sales01', t)).toBe('sales01');
    expect(modifierLabel(null, t)).toBe('');
    expect(modifierLabel('', t)).toBe('');
  });
});

describe('modifierColumns', () => {
  it('這頁沒有外部資料來源寫入的記錄時不多一欄', () => {
    expect(modifierColumns([row('sales01'), row('')], t)).toEqual([]);
    expect(modifierColumns([], t)).toEqual([]);
  });

  it('有記錄是外部資料來源寫入時多一個修改者欄，逐列用同一個對應', () => {
    const cols = modifierColumns([row('sales01'), row('feed:currency.bot-fx')], t);
    expect(cols).toHaveLength(1);
    expect(cols[0]!.label).toBe('[dynamic.modifiedBy]');
    const field = cols[0]!.field as (r: DynamicRecord) => string;
    expect([row('sales01'), row('feed:currency.bot-fx')].map(field)).toEqual(['sales01', '[dynamic.modifiedByFeed]']);
  });
});
