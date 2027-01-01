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
    getModuleSchema: vi.fn(), getRecord: vi.fn(), related: vi.fn(), recordHistory: vi.fn(), getRecordConversions: vi.fn(), convertRecord: vi.fn(), getConversionInputs: vi.fn(),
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
  return w;
}

const conversion = (extra: Partial<RecordConversion> = {}): RecordConversion => ({
  key: 'q2o', name: { 'zh-TW': '報價轉訂單' }, targetModuleKey: 'order', targetName: { 'zh-TW': '訂單' }, allowed: true, targets: [], tolerancePercent: 0, ...extra,
});

describe('必修 7：轉單框開著就換到另一張單據 (#612)', () => {
  // 沒有快取的那張，轉換清單晚到；有快取的立刻就有
  it.each([['有快取', true], ['沒有快取', false]])('%s：框收掉，不會在新單據上重開；原本那次的結果用通知說', async (_, cached) => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    let done!: (r: unknown) => void;
    api.getConversionInputs.mockResolvedValue([]);
    api.convertRecord.mockImplementation(() => new Promise((r) => { done = r; }) as never);
    const w = await mountPage(schema(), record('opt_11'), [conversion()]);
    const router = w.vm.$router;
    api.getRecord.mockImplementation(async (id) => ({ ...record('opt_11'), id, title: id === 5 ? '記錄五' : `記錄${id}` }));
    if (cached) { await router.push('/dynamic/m/6'); await flushPromises(); await router.push('/dynamic/m/5'); await flushPromises(); }
    const dialog = () => document.body.querySelector('[data-testid="convert-dialog"]');
    await w.get('[data-testid="convert-open-q2o"]').trigger('click');
    await flushPromises();
    document.body.querySelector<HTMLElement>('[data-testid="convert-submit"]')!.click();
    await flushPromises();
    expect(api.convertRecord).toHaveBeenCalledOnce();
    await router.push('/dynamic/m/6');
    await flushPromises();
    expect(w.find('[data-testid="convert-open-q2o"]').exists()).toBe(true); // 新單據也有同一個轉換
    await vi.waitFor(() => expect(dialog()).toBeNull());
    const notify = vi.spyOn(w.vm.$q, 'notify');
    done({ id: 99, moduleKey: 'order', title: 'SO-1' });
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/dynamic/m/6');
    expect(dialog()).toBeNull();
    expect(notify.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ message: '「記錄五」轉成訂單已完成', timeout: 0 })]);
    w.unmount();
  });
});

describe('DetailPage document flow', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('a read-only state hides delete, and edit when the status cannot advance', async () => {
    const stuck = await mountPage(schema({ workflow }), record('opt_13'));
    expect(textWithoutHistory(stuck)).not.toContain(zhTW.dynamic.delete);
    expect(stuck.text()).not.toContain(zhTW.dynamic.edit);
    const movable = await mountPage(schema({ workflow }), record('opt_12'));
    expect(textWithoutHistory(movable)).not.toContain(zhTW.dynamic.delete);
    expect(movable.text()).toContain(zhTW.dynamic.edit);
  });

  it('S-01：狀態的可修改群組鎖住時（stateEditLocked）收起刪除、顯示唯讀提示；狀態看不到時提示不帶原因', async () => {
    const locked = await mountPage(schema({ workflow }), { ...record('opt_11'), stateEditLocked: true });
    expect(textWithoutHistory(locked)).not.toContain(zhTW.dynamic.delete);
    expect(locked.find('[data-testid="state-edit-locked-banner"]').text()).toContain('這個狀態的單據你只能檢視，要修改請洽有權限的同事');

    const hiddenStatus = schema();
    hiddenStatus.blocks[0]!.fields = hiddenStatus.blocks[0]!.fields.filter((f) => f.key !== 'f_5');
    const generic = await mountPage(hiddenStatus, { ...record('opt_11'), values: { f_1: '記錄五' }, stateEditLocked: true });
    expect(textWithoutHistory(generic)).not.toContain(zhTW.dynamic.delete);
    expect(generic.find('[data-testid="state-edit-locked-banner"]').text()).toContain('這筆單據你目前只能檢視');
    expect(generic.find('[data-testid="state-edit-locked-banner"]').text()).not.toContain('狀態');

    const free = await mountPage(schema({ workflow }), record('opt_11'));
    expect(free.find('[data-testid="state-edit-locked-banner"]').exists()).toBe(false);
  });

  it('an editable state keeps both buttons', async () => {
    const w = await mountPage(schema({ workflow }), record('opt_11'));
    expect(w.text()).toContain(zhTW.dynamic.delete);
    expect(w.text()).toContain(zhTW.dynamic.edit);
  });

  it('shows a convert button only for allowed conversions, and the reason for the others', async () => {
    const w = await mountPage(schema(), record('opt_11'), [
      conversion(),
      conversion({ key: 'q2x', name: { 'zh-TW': '報價轉出貨' }, allowed: false, reason: '來源狀態不符' }),
    ]);
    expect(w.find('[data-testid="convert-open-q2o"]').exists()).toBe(true);
    expect(w.find('[data-testid="convert-open-q2x"]').exists()).toBe(false);
    expect(w.find('[data-testid="convert-reason-q2x"]').text()).toContain('來源狀態不符');
  });

  // #590：兩個轉換指向同一目標時，按鈕要分得出來
  it('同一目標有多個轉換時按鈕改用轉換名稱，只有一個時維持「轉成目標」', async () => {
    const one = await mountPage(schema(), record('opt_11'), [conversion()]);
    expect(one.find('[data-testid="convert-open-q2o"]').text()).toContain('轉成訂單');

    const two = await mountPage(schema(), record('opt_11'), [
      conversion(),
      conversion({ key: 'q2s', name: { 'zh-TW': '報價服務轉訂單' } }),
      conversion({ key: 'q2x', name: { 'zh-TW': '報價轉出貨' }, targetModuleKey: 'ship', targetName: { 'zh-TW': '出貨單' } }),
    ]);
    const text = (k: string) => two.find(`[data-testid="convert-open-${k}"]`).text();
    expect(text('q2o')).toContain('報價轉訂單');
    expect(text('q2s')).toContain('報價服務轉訂單');
    expect(text('q2x')).toContain('轉成出貨單');
  });

  // #590：判斷用畫面上的名稱，不是目標模組代碼——同名的按鈕使用者分不出來
  it('不同目標模組但名稱相同時，按鈕也改用轉換名稱', async () => {
    const w = await mountPage(schema(), record('opt_11'), [
      conversion(),
      conversion({ key: 'q2w', name: { 'zh-TW': '報價轉門市訂單' }, targetModuleKey: 'store-order' }),
    ]);
    expect(w.find('[data-testid="convert-open-q2o"]').text()).toContain('報價轉訂單');
    expect(w.find('[data-testid="convert-open-q2w"]').text()).toContain('報價轉門市訂單');
  });

  it('lists the documents already converted out, linked to their records', async () => {
    const w = await mountPage(schema(), record('opt_11'), [conversion({ targets: [{ id: 9, title: 'SO-0009', moduleKey: 'order' }] })]);
    const link = w.find('[data-testid="convert-targets-q2o"] a');
    expect(link.text()).toBe('SO-0009');
    expect(link.attributes('href')).toBe('/dynamic/order/9');
  });

  it('shows nothing about conversions when there are none', async () => {
    const w = await mountPage(schema(), record('opt_11'), []);
    expect(w.find('[data-testid="record-conversions"]').exists()).toBe(false);
  });
});
