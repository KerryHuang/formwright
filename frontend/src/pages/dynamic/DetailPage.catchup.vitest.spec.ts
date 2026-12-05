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
    getRecordLedger: vi.fn(), getRecordEffects: vi.fn(), reverseRecord: vi.fn(), catchUpRecord: vi.fn(), runRecordAction: vi.fn(),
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
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: false }, { value: 'opt_13', readOnly: true }],
  transitions: [{ from: 'opt_11', to: 'opt_12' }],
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

describe('DetailPage 補連動（s2e §4.14）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  const withCatchUp = record({ catchUp: [{ event: 'prod-order-to-workorder', name: { 'zh-TW': '訂單確認建工令' } }] });

  it('記錄回應沒有 catchUp 時不顯示按鈕', async () => {
    const { w } = await mountPage(schema(), record());
    expect(w.text()).not.toContain('補連動');
  });

  it('按鈕先確認，確認後送出事件鍵並重讀記錄', async () => {
    api.catchUpRecord.mockResolvedValue({});
    const { w } = await mountPage(schema(), withCatchUp);
    const btn = w.find('[data-testid="catch-up-prod-order-to-workorder"]');
    expect(btn.text()).toContain('補連動：訂單確認建工令');
    await btn.trigger('click');
    await flushPromises();
    expect($('catch-up-confirm')?.textContent).toContain('會依目前的資料補建連動記錄');
    expect(api.catchUpRecord).not.toHaveBeenCalled();
    $('catch-up-run')!.click();
    await flushPromises();
    expect(api.catchUpRecord).toHaveBeenCalledWith(5, 'prod-order-to-workorder', expect.any(String));
    expect(api.getRecord.mock.calls.length).toBeGreaterThan(1);
  });

  it('帶 Idempotency-Key：網路失敗後重試沿用同一把，成功後才換鍵（修正輪 1 必修 6）', async () => {
    api.catchUpRecord.mockRejectedValueOnce({ status: 0, message: 'Network Error' }).mockResolvedValue({});
    const { w } = await mountPage(schema(), withCatchUp);
    await w.find('[data-testid="catch-up-prod-order-to-workorder"]').trigger('click');
    await flushPromises();
    $('catch-up-run')!.click();
    await flushPromises();
    expect($('catch-up-confirm')).not.toBeNull();   // 網路失敗：確認框留著讓使用者重試
    $('catch-up-run')!.click();
    await flushPromises();
    const keys = api.catchUpRecord.mock.calls.map((c) => c[2]);
    expect(keys[0]).toBeTruthy();
    expect(keys[1]).toBe(keys[0]);
    api.getRecord.mockResolvedValue(withCatchUp);
    await w.find('[data-testid="catch-up-prod-order-to-workorder"]').trigger('click');
    await flushPromises();
    $('catch-up-run')!.click();
    await flushPromises();
    expect(api.catchUpRecord.mock.calls[2]?.[2]).not.toBe(keys[0]);
  });

  it('冪等鍵依記錄＋事件保存：A 單回應遺失後到 B 單執行同一事件，B 用新鍵（修正輪 2 🟡）', async () => {
    api.catchUpRecord.mockRejectedValueOnce({ status: 0, message: 'Network Error' }).mockResolvedValue({});
    const { w, push } = await mountPage(schema(), withCatchUp);
    await w.find('[data-testid="catch-up-prod-order-to-workorder"]').trigger('click');
    await flushPromises();
    $('catch-up-run')!.click();
    await flushPromises();
    const keyA = api.catchUpRecord.mock.calls[0]?.[2];

    api.getRecord.mockResolvedValue({ ...withCatchUp, id: 6, title: '記錄六' });
    await push('/dynamic/m/6');
    await flushPromises();
    await w.find('[data-testid="catch-up-prod-order-to-workorder"]').trigger('click');
    await flushPromises();
    $('catch-up-run')!.click();
    await flushPromises();
    expect(api.catchUpRecord.mock.calls[1]?.[0]).toBe(6);
    expect(api.catchUpRecord.mock.calls[1]?.[2]).toBeTruthy();
    expect(api.catchUpRecord.mock.calls[1]?.[2]).not.toBe(keyA);
  });

  it('伺服器 409（前提不成立）顯示後端訊息、關閉確認框', async () => {
    api.catchUpRecord.mockRejectedValue({ status: 409, message: '這筆記錄目前不能補連動：已經連動過' });
    const { w } = await mountPage(schema(), withCatchUp);
    await w.find('[data-testid="catch-up-prod-order-to-workorder"]').trigger('click');
    await flushPromises();
    $('catch-up-run')!.click();
    await flushPromises();
    await vi.waitFor(() => expect(document.body.querySelector('.q-notifications')?.textContent).toContain('這筆記錄目前不能補連動：已經連動過'));
    expect($('catch-up-confirm')).toBeNull();
  });

  it('臨時讀取權（簽核代讀）不顯示補連動', async () => {
    const { w } = await mountPage(schema(), { ...withCatchUp, approvalGrant: true } as DynamicRecord);
    expect(w.find('[data-testid="catch-up-prod-order-to-workorder"]').exists()).toBe(false);
  });
});

describe('DetailPage 手動動作（s2g4 C-09）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  const withAction = record({ actions: [{ event: 'inv-order-reserve-now', name: { 'zh-TW': '重新預留' } }] });

  it('記錄回應沒有 actions 時不顯示按鈕', async () => {
    const { w } = await mountPage(schema(), record());
    expect(w.find('[data-testid="record-action-inv-order-reserve-now"]').exists()).toBe(false);
  });

  it('按下直接執行、重讀記錄並提示完成', async () => {
    api.runRecordAction.mockResolvedValue({});
    const { w } = await mountPage(schema(), withAction);
    const btn = w.find('[data-testid="record-action-inv-order-reserve-now"]');
    expect(btn.text()).toContain('重新預留');
    await btn.trigger('click');
    await flushPromises();
    expect(api.runRecordAction).toHaveBeenCalledWith(5, 'inv-order-reserve-now');
    expect(api.getRecord.mock.calls.length).toBeGreaterThan(1);
    await vi.waitFor(() => expect(document.body.querySelector('.q-notifications')?.textContent).toContain('已執行「重新預留」'));
  });

  it('伺服器 409 顯示後端訊息', async () => {
    api.runRecordAction.mockRejectedValue({ status: 409, message: '記錄目前的狀態不能執行「重新預留」' });
    const { w } = await mountPage(schema(), withAction);
    await w.find('[data-testid="record-action-inv-order-reserve-now"]').trigger('click');
    await flushPromises();
    await vi.waitFor(() => expect(document.body.querySelector('.q-notifications')?.textContent).toContain('記錄目前的狀態不能執行'));
  });

  it('臨時讀取權（簽核代讀）不顯示手動動作', async () => {
    const { w } = await mountPage(schema(), { ...withAction, approvalGrant: true } as DynamicRecord);
    expect(w.find('[data-testid="record-action-inv-order-reserve-now"]').exists()).toBe(false);
  });
});
