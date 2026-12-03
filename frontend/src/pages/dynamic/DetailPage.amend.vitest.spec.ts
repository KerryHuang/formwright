import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { RecordEffects, RecordLedger } from 'src/domain/dynamic/events-ledger';
import type { DynamicRecord, ModuleSchema, SchemaField, SchemaWorkflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DetailPage from './DetailPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getModuleSchema: vi.fn(), getRecord: vi.fn(), related: vi.fn(), recordHistory: vi.fn(), getRecordConversions: vi.fn(),
    getRecordLedger: vi.fn(), getRecordEffects: vi.fn(), reverseRecord: vi.fn(), catchUpRecord: vi.fn(), updateRecord: vi.fn(), recordAmendments: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const base = { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true };
const status: SchemaField = {
  id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, config: base,
  options: [11, 12, 13].map((n) => ({ value: `opt_${n}`, label: { 'zh-TW': ({ 11: '已確認', 12: '變更中', 13: '已取消' } as Record<number, string>)[n]! }, active: true })),
};
const workflow: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  // opt_11 已確認、opt_12 變更中（原因必填）、opt_13 已取消
  states: [{ value: 'opt_11', readOnly: true }, { value: 'opt_12', readOnly: false, amending: true, amendReasonRequired: true }, { value: 'opt_13', readOnly: true }],
  transitions: [{ from: 'opt_11', to: 'opt_12' }, { from: 'opt_12', to: 'opt_11' }, { from: 'opt_12', to: 'opt_13' }],
};
const all = { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true };
const schema = (extra: Partial<ModuleSchema> = {}): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [], permissions: all,
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config: base }, status,
  ] }], ...extra,
});
const record = (extra: Partial<DynamicRecord> = {}): DynamicRecord => ({
  id: 5, moduleKey: 'm', title: '記錄五', values: { f_1: '記錄五', f_5: 'opt_11' }, ownerUserId: 'a', createdUserId: 'a', createdTime: '',
  modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv', references: {}, hostKey: null, ...extra,
});

async function mountPage(s: ModuleSchema, rec: DynamicRecord, ledger?: RecordLedger, effects?: RecordEffects) {
  setActivePinia(createPinia());
  api.getModuleSchema.mockResolvedValue(s);
  api.getRecord.mockResolvedValue(rec);
  api.related.mockResolvedValue([]);
  api.recordHistory.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
  api.getRecordConversions.mockResolvedValue([]);
  api.getRecordLedger.mockResolvedValue(ledger ?? { reversible: false, reversedBy: null, reverses: null });
  api.getRecordEffects.mockResolvedValue(effects ?? { items: [], hiddenCount: 0 });
  api.recordAmendments.mockResolvedValue([]);
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey/:id', component: DetailPage }] });
  await router.push('/dynamic/m/5');
  const push = vi.spyOn(router, 'push');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(DetailPage))) };
  const w = mount(Host, {
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router, i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return { w, push };
}
const $ = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

describe('DetailPage 變更（s2f §4）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  const s = () => schema({ workflow });

  it('已確認時標題列有「進入變更中」動作；按下開原因對話框，送出只帶狀態與 amendReason', async () => {
    api.updateRecord.mockResolvedValue(record({ values: { f_1: '記錄五', f_5: 'opt_12' } }));
    const { w } = await mountPage(s(), record());
    const btn = w.find('[data-testid="amend-opt_12"]');
    expect(btn.text()).toContain('進入變更中');
    await btn.trigger('click');
    await flushPromises();
    expect($('amend-dialog')?.textContent).toContain('進入變更中');
    const input = document.body.querySelector('textarea[data-testid="amend-reason"]') as HTMLTextAreaElement;
    input.value = '客戶追加一項';
    input.dispatchEvent(new Event('input'));
    await flushPromises();
    $('amend-confirm')!.click();
    await flushPromises();
    expect(api.updateRecord).toHaveBeenCalledWith(5, { f_5: 'opt_12' }, 'rv', undefined, expect.any(String), '客戶追加一項');
  });

  it('修正輪 1：已有下游事實（frozenByEffects）的已確認單照樣有「進入變更中」——這正是變更要處理的情境', async () => {
    const { w } = await mountPage(s(), record({ frozenByEffects: true }));
    expect(w.find('[data-testid="amend-opt_12"]').exists()).toBe(true);
  });

  it('變更中不再出現進入動作', async () => {
    const { w } = await mountPage(s(), record({ values: { f_1: '記錄五', f_5: 'opt_12' }, amendment: { seq: 3, reason: 'r', openedUserId: 'a', openedUserName: 'A', openedTime: '' } }));
    expect(w.find('[data-testid="amend-opt_12"]').exists()).toBe(false);
  });

  it('amendmentCount = 2 顯示「變更 2」', async () => {
    const { w } = await mountPage(s(), record({ amendmentCount: 2 }));
    expect(w.find('[data-testid="amendment-badge"]').text()).toBe('變更 2');
  });

  it('沒有變更過不顯示標籤也不查變更紀錄', async () => {
    const { w } = await mountPage(s(), record());
    expect(w.find('[data-testid="amendment-badge"]').exists()).toBe(false);
    expect(api.recordAmendments).not.toHaveBeenCalled();
  });

  it('變更中顯示「變更中（第 3 次）」、原因橫幅與變更紀錄區塊', async () => {
    const { w } = await mountPage(s(), record({
      values: { f_1: '記錄五', f_5: 'opt_12' }, amendmentCount: 2,
      amendment: { seq: 3, reason: '客戶追加一項', openedUserId: 'a', openedUserName: 'A', openedTime: '2030-01-01T00:00:00' },
    }));
    expect(w.find('[data-testid="amendment-badge"]').text()).toBe('變更中（第 3 次）');
    expect(w.find('[data-testid="amend-reason-banner"]').text()).toContain('變更原因：客戶追加一項');
    expect(w.find('#amendments').exists()).toBe(true);
    expect(api.recordAmendments).toHaveBeenCalledWith(5, 'zh-TW');
  });
});
