import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicDetail from './DynamicDetail.vue';

const field = (id: number, type: SchemaField['type']): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': `欄${id}` }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
});
const schema: ModuleSchema = {
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_2', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [field(1, 'url'), field(2, 'text')] }],
};
const record = (values: Record<string, unknown>) => ({ id: 1, moduleKey: 'm', title: '', values, references: {} }) as unknown as DynamicRecord;
const mountDetail = (values: Record<string, unknown>) => mount(DynamicDetail, {
  props: { schema, record: record(values) },
  global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
});

describe('DynamicDetail 網址欄位', () => {
  it('url 欄位是連結；文字欄位就算值像網址也只顯示文字', () => {
    const w = mountDetail({ f_1: 'https://example.com', f_2: 'https://example.org' });
    expect(w.findAll('a').map((a) => a.attributes('href'))).toEqual(['https://example.com']);
    expect(w.get('[data-testid="f_2"]').text()).toBe('https://example.org');
  });

  it('沒有值時不出連結', () => {
    expect(mountDetail({}).find('a').exists()).toBe(false);
  });
});

describe('DynamicDetail 金額位數（#532）', () => {
  it('#532 記錄頁的金額照 amountScales 補零', () => {
    const amount: SchemaField = { ...field(3, 'currency'), config: { ...field(3, 'currency').config, scale: 6, scaleFrom: { fieldId: 9 } } };
    const w = mount(DynamicDetail, {
      props: { schema: { ...schema, blocks: [{ ...schema.blocks[0]!, fields: [amount] }] }, record: { ...record({ f_3: 1234.5 }), amountScales: { f_3: 2 } } },
      global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
    });
    expect(w.get('[data-testid="f_3"]').text()).toBe('1,234.50');
  });
});
