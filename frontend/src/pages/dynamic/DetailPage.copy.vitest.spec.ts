import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { DynamicRecord, ModuleSchema, RecordConversion, SchemaField, SchemaWorkflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DetailPage from './DetailPage.vue';
import { textWithoutHistory } from 'src/test-utils/page-text';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getModuleSchema: vi.fn(), getRecord: vi.fn(), related: vi.fn(), recordHistory: vi.fn(), getRecordConversions: vi.fn(), convertRecord: vi.fn(), copyRecord: vi.fn(), explodeStructure: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const base = { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true };
const status: SchemaField = {
  id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, config: base,
  options: [11, 12, 13].map((n) => ({ value: `opt_${n}`, label: { 'zh-TW': `s${n}` }, active: true })),
};
const workflow: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: true }, { value: 'opt_13', readOnly: true }],
  transitions: [{ from: 'opt_12', to: 'opt_13' }],
};
const schema = (extra: Partial<ModuleSchema> = {}): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config: base }, status,
  ] }], ...extra,
});
const record = (state: string): DynamicRecord => ({
  id: 5, moduleKey: 'm', title: '記錄五', values: { f_1: '記錄五', f_5: state }, ownerUserId: 'a', createdUserId: 'a', createdTime: '',
  modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv', references: {}, hostKey: null,
});

async function mountPage(s: ModuleSchema, rec: DynamicRecord, conversions: RecordConversion[] = []) {
  setActivePinia(createPinia());
  api.getModuleSchema.mockResolvedValue(s);
  api.getRecord.mockResolvedValue(rec);
  api.related.mockResolvedValue([]);
  api.recordHistory.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
  api.getRecordConversions.mockResolvedValue(conversions);
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey/:id', component: DetailPage }] });
  await router.push('/dynamic/m/5');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(DetailPage))) };
  const w = mount(Host, {
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router, i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return { w, router };
}


describe('DetailPage copy and structures (s4p2)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('offers Copy only when the schema says the reader may copy', async () => {
    const { w: without } = await mountPage(schema(), record('opt_11'));
    expect(without.find('[data-testid="record-copy"]').exists()).toBe(false);
    const { w } = await mountPage(schema({ canCopy: true }), record('opt_11'));
    expect(w.find('[data-testid="record-copy"]').exists()).toBe(true);
  });

  it('a closed app hides Copy even when the schema allows it', async () => {
    const { w } = await mountPage(schema({ canCopy: true, readOnly: true }), record('opt_11'));
    expect(w.find('[data-testid="record-copy"]').exists()).toBe(false);
  });

  it('copies into a new draft and opens it', async () => {
    api.copyRecord.mockResolvedValue({ ...record('opt_11'), id: 9 });
    const { w, router } = await mountPage(schema({ canCopy: true }), record('opt_11'));
    await w.find('[data-testid="record-copy"]').trigger('click');
    await flushPromises();
    expect(api.copyRecord).toHaveBeenCalledWith(5, expect.any(String));
    expect(router.currentRoute.value.fullPath).toBe('/dynamic/m/9');
  });

  it('shows the multi-level breakdown section only for structure headers', async () => {
    const { w: plain } = await mountPage(schema(), record('opt_11'));
    expect(plain.find('[data-testid="record-structures"]').exists()).toBe(false);
    const { w } = await mountPage(schema({ structures: ['bom'] }), record('opt_11'));
    expect(w.find('[data-testid="record-structures"]').exists()).toBe(true);
  });
});
