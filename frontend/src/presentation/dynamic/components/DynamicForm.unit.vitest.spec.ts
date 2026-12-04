import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicForm from './DynamicForm.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecord: vi.fn(), previewRow: vi.fn(), light: vi.fn() } }));

const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const stockUnit: SchemaField = {
  id: 1, key: 'f_1', type: 'reference', label: { 'zh-TW': '庫存單位' }, options: [], config: base,
  reference: {
    kind: 'module', key: 'unit', name: { 'zh-TW': '單位' }, lightUrl: '/modules/unit/light', pickUrl: '/modules/unit/light?sourceField=f_1',
    lookupSelf: { detailKey: 'uom', candidateField: 'f_2', except: true },
  },
};
const schema: ModuleSchema = {
  key: 'item', programCode: '', name: { 'zh-TW': '品項' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '基本' }, collapsed: false, columns: 1, fields: [stockUnit] }],
  details: [{
    moduleKey: 'uom', name: { 'zh-TW': '換算' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_2', rules: [],
    fields: [{ id: 2, key: 'f_2', type: 'integer', label: { 'zh-TW': '單位' }, options: [], config: base }],
  }],
};
const record = (extra: Partial<DynamicRecord>) => ({
  id: 5, moduleKey: 'item', title: '氣泡水', values: { f_1: 3 }, references: {}, rowVersion: 'v',
  details: { uom: [{ id: 6, rowVersion: 'v', values: { f_2: 4 }, references: {} }] }, ...extra,
}) as unknown as DynamicRecord;

async function open(extra: Partial<DynamicRecord> = {}) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(DynamicForm, {
    props: { schema, mode: 'edit', record: record(extra) },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return w;
}

describe('DynamicForm 單位（s2g1）', () => {
  beforeEach(() => vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }));

  it('lockedByReference field is read-only with a hint', async () => {
    const w = await open({ lockedByReference: ['f_1'] });
    expect(w.findComponent(PopupSelect).props('readonly')).toBe(true);
    expect(w.text()).toContain('已有其他記錄使用，不能修改');
  });

  it('lookupSelf picker excludes units used by the detail rows', async () => {
    const w = await open();
    expect(w.findComponent(PopupSelect).props('readonly')).toBeFalsy();
    expect(w.findComponent(PopupSelect).props('lightUrl')).toBe('/modules/unit/light?sourceField=f_1&excludeIds=4');
  });
});
