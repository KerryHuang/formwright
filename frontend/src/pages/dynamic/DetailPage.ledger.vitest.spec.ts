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
import { textWithoutHistory } from 'src/test-utils/page-text';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getModuleSchema: vi.fn(), getRecord: vi.fn(), related: vi.fn(), recordHistory: vi.fn(), getRecordConversions: vi.fn(),
    getRecordLedger: vi.fn(), getRecordEffects: vi.fn(), reverseRecord: vi.fn(),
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

describe('DetailPage ledger', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('a ledger module shows no edit or delete (the schema flags are off) and says why', async () => {
    const { w } = await mountPage(schema({ ledger: true, permissions: { ...all, edit: false, delete: false } }), record());
    const buttons = w.findAll('button, a').map((b) => b.text());
    expect(buttons).not.toContain(zhTW.dynamic.edit);
    expect(buttons).not.toContain(zhTW.dynamic.delete);
    expect(w.find('[data-testid="record-ledger"]').text()).toContain(zhTW.ledger.entryNotice);
  });

  it('a module that is not a ledger does not even ask', async () => {
    await mountPage(schema(), record());
    expect(api.getRecordLedger).not.toHaveBeenCalled();
  });

  it('offers to reverse a reversible entry, asks first, and goes to the new entry', async () => {
    api.reverseRecord.mockResolvedValue(record({ id: 9 }));
    const { w, push } = await mountPage(schema({ ledger: true }), record(), { reversible: true, reversedBy: null, reverses: null });
    expect(api.getRecordLedger).toHaveBeenCalledWith(5);
    await w.find('[data-testid="reverse-open"]').trigger('click');
    await flushPromises();
    expect(api.reverseRecord).not.toHaveBeenCalled();
    expect($('reverse-dialog')!.textContent).toContain(zhTW.ledger.reverse.confirm);
    $('reverse-confirm')!.click();
    await flushPromises();
    expect(api.reverseRecord).toHaveBeenCalledWith(5, {}, expect.stringMatching(/^[A-Za-z0-9_-]{8,64}$/));
    expect(push).toHaveBeenCalledWith('/dynamic/m/9');
  });

  it('a reverse retried after a failure carries the same Idempotency-Key', async () => {
    api.reverseRecord.mockRejectedValueOnce({ status: 0 }).mockResolvedValue(record({ id: 9 }));
    const { w } = await mountPage(schema({ ledger: true }), record(), { reversible: true, reversedBy: null, reverses: null });
    await w.find('[data-testid="reverse-open"]').trigger('click');
    await flushPromises();
    for (let i = 0; i < 2; i++) {
      $('reverse-confirm')!.click();
      await flushPromises();
    }
    const keys = api.reverseRecord.mock.calls.map((c) => c[2]);
    expect(keys).toHaveLength(2);
    expect(keys[1]).toBe(keys[0]);
  });

  it('shows the server message when the entry cannot be reversed', async () => {
    api.reverseRecord.mockRejectedValue({ status: 409, message: '這筆紀錄已經沖銷過了' });
    const { w } = await mountPage(schema({ ledger: true }), record(), { reversible: true, reversedBy: null, reverses: null });
    await w.find('[data-testid="reverse-open"]').trigger('click');
    await flushPromises();
    $('reverse-confirm')!.click();
    await flushPromises();
    await vi.waitFor(() => expect(document.body.querySelector('.q-notifications')?.textContent).toContain('這筆紀錄已經沖銷過了'));
  });

  it('a reversing entry links to the original and has no reverse button', async () => {
    const { w } = await mountPage(schema({ ledger: true }), record(), { reversible: false, reversedBy: null, reverses: { id: 3, title: '原紀錄' } });
    expect(w.find('[data-testid="reverse-open"]').exists()).toBe(false);
    const link = w.find('[data-testid="ledger-reverses"] a');
    expect(link.text()).toBe('原紀錄');
    expect(link.attributes('href')).toBe('/dynamic/m/3');
  });

  it('a reversed entry links to its reversal and has no reverse button', async () => {
    const { w } = await mountPage(schema({ ledger: true }), record(), { reversible: false, reversedBy: { id: 8, title: '' }, reverses: null });
    expect(w.find('[data-testid="reverse-open"]').exists()).toBe(false);
    const link = w.find('[data-testid="ledger-reversed-by"] a');
    expect(link.attributes('href')).toBe('/dynamic/m/8');
    expect(link.text()).toBe('#8');
  });
});

describe('DetailPage linked results', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.querySelectorAll('.q-dialog').forEach((el) => el.remove());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  const effects: RecordEffects = {
    items: [
      { eventKey: 'ship-post', effectCode: 'post', kind: 'create', targetModuleKey: 'stock-move', targetModuleName: { 'zh-TW': '庫存異動' }, targetRecordId: 31, title: '出貨 A', createdTime: '2026-11-08T09:30:00' },
      { eventKey: 'ship-post', effectCode: 'post', kind: 'create', targetModuleKey: 'stock-move', targetModuleName: { 'zh-TW': '庫存異動' }, targetRecordId: 32, title: null, createdTime: '2026-11-08T09:30:00' },
    ],
    hiddenCount: 2,
  };

  it('lists the records this one produced, linked, with a placeholder for the ones the user may not see', async () => {
    const { w } = await mountPage(schema(), record(), undefined, effects);
    expect(api.getRecordEffects).toHaveBeenCalledWith(5);
    const section = w.find('[data-testid="record-effects"]');
    expect(section.text()).toContain(zhTW.events.results.title);
    const link = section.find('a');
    expect(link.text()).toBe('出貨 A');
    expect(link.attributes('href')).toBe('/dynamic/stock-move/31');
    expect(section.findAll('a')).toHaveLength(1);
    expect(section.text()).toContain('（無權限檢視）');
    expect(section.text()).toContain('另有 2 筆你看不到的記錄');
  });

  it('shows nothing when no record was produced', async () => {
    const { w } = await mountPage(schema(), record());
    expect(w.find('[data-testid="record-effects"]').exists()).toBe(false);
  });

  it('only a count when every produced record is out of sight', async () => {
    const { w } = await mountPage(schema(), record(), undefined, { items: [], hiddenCount: 3 });
    expect(w.find('[data-testid="record-effects"]').text()).toContain('另有 3 筆你看不到的記錄');
  });

  it('a posted record cannot be deleted or edited, and says so', async () => {
    const { w } = await mountPage(schema(), record({ frozenByEffects: true }));
    expect(textWithoutHistory(w)).not.toContain(zhTW.dynamic.delete);
    expect(w.text()).not.toContain(zhTW.dynamic.edit);
    expect(w.find('[data-testid="frozen-notice"]').text()).toContain(zhTW.ledger.frozenStatusOnly);   // 沒有可補欄位：不提補註記（審查 N7）
  });

  it('a posted record can still be edited while the status can move (the cancel flow)', async () => {
    const { w } = await mountPage(schema({ workflow }), record({ frozenByEffects: true }));
    expect(w.text()).toContain(zhTW.dynamic.edit);
    expect(textWithoutHistory(w)).not.toContain(zhTW.dynamic.delete);
    const stuck = await mountPage(schema({ workflow }), record({ frozenByEffects: true, values: { f_1: 'x', f_5: 'opt_13' } }));
    expect(stuck.w.text()).not.toContain(zhTW.dynamic.edit);
  });
  it('s3b §12.1 a record in a locked period: banner, edit and delete disabled with the reason, reverse dialog explains the date', async () => {
    const lock = { code: 'close', name: { 'zh-TW': '庫存月結' }, lockedThrough: '2026-10-31', header: false };
    const { w } = await mountPage(schema({ ledger: true }), record({ periodLock: lock }), { reversible: true, reversedBy: null, reverses: null });
    const reason = '所屬期間已鎖定（庫存月結，鎖定至 2026-10-31），只能檢視';
    expect(w.find('[data-testid="period-lock-banner"]').text()).toContain(reason);
    for (const id of ['record-edit', 'record-delete']) {
      const btn = w.find(`[data-testid="${id}"]`);
      expect(btn.exists()).toBe(true);
      expect(btn.attributes('disabled') !== undefined || btn.classes().includes('disabled') || btn.attributes('aria-disabled') === 'true').toBe(true);
      expect(btn.attributes('title')).toBe(reason);
    }
    await w.find('[data-testid="reverse-open"]').trigger('click');
    await flushPromises();
    expect($('reverse-period-hint')!.textContent).toContain('日期會改填今天');
  });

  it('s3b §12.2 the reverse dialog shows the date the server will use', async () => {
    const lock = { code: 'close', name: { 'zh-TW': '庫存月結' }, lockedThrough: '2026-10-31', header: false };
    const { w } = await mountPage(schema({ ledger: true }), record({ periodLock: lock }), {
      reversible: true, reversedBy: null, reverses: null, reverseDates: [{ field: 'f_2', label: { 'zh-TW': '單據日期' }, value: '2026-12-05' }],
    });
    await w.find('[data-testid="reverse-open"]').trigger('click');
    await flushPromises();
    expect($('reverse-period-hint')!.textContent).toContain('沖銷紀錄的單據日期會改填 2026-12-05');
  });

  it('an open-period record has no banner and keeps edit', async () => {
    const { w } = await mountPage(schema(), record());
    expect(w.find('[data-testid="period-lock-banner"]').exists()).toBe(false);
    expect(w.findAll('button, a').map((b) => b.text())).toContain(zhTW.dynamic.edit);
    const edit = w.find('[data-testid="record-edit"]');
    expect(edit.attributes('disabled')).toBeUndefined();
    expect(edit.attributes('title')).toBeUndefined();
  });
});

// 審查 P1-07、N7：詳細頁與表單共用可補資格判斷（presentation/dynamic/annotation-access）；期間鎖定時只在你確實有可寫的註記欄位時開「編輯」
describe('DetailPage annotation edit under locks', () => {
  beforeEach(() => { vi.clearAllMocks(); document.body.innerHTML = ''; });
  const lock = { code: 'close', name: { 'zh-TW': '庫存月結' }, lockedThrough: '2026-10-31', header: false };
  const annotated = (readOnly = false): ModuleSchema => schema({
    workflow: { ...workflow, states: [...workflow.states, { value: 'opt_14', readOnly: true, cancelled: true }] },
    blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
      { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config: base },
      { id: 3, key: 'f_3', type: 'boolean', label: { 'zh-TW': '已歸檔' }, options: [], config: { ...base, readOnly, editableAfterBooking: true } }, status,
    ] }],
  });
  const enabled = (w: Awaited<ReturnType<typeof mountPage>>['w']) => {
    const btn = w.find('[data-testid="record-edit"]');
    return btn.exists() && btn.attributes('disabled') === undefined && !btn.classes().includes('disabled') && btn.attributes('aria-disabled') !== 'true';
  };

  it('posted and in a locked period: edit stays open for the annotation and the banner says so', async () => {
    const { w } = await mountPage(annotated(), record({ frozenByEffects: true, periodLock: lock, values: { f_1: 'x', f_5: 'opt_13' } }));
    expect(enabled(w)).toBe(true);
    expect(w.find('[data-testid="period-lock-banner"]').text()).toContain(zhTW.periodLocks.recordBannerAnnotation.replace('{name}', '庫存月結').replace('{date}', '2026-10-31'));
    expect(textWithoutHistory(w)).not.toContain(zhTW.dynamic.delete);
  });

  it('only the period is locked: edit stays open for the annotation, delete stays disabled', async () => {
    const { w } = await mountPage(annotated(), record({ periodLock: lock }));
    expect(enabled(w)).toBe(true);
    const del = w.find('[data-testid="record-delete"]');
    expect(del.attributes('disabled') !== undefined || del.classes().includes('disabled') || del.attributes('aria-disabled') === 'true').toBe(true);
  });

  it('no annotation the user can write: edit is disabled with the view-only reason', async () => {
    const { w } = await mountPage(annotated(true), record({ periodLock: lock }));
    expect(enabled(w)).toBe(false);
    expect(w.find('[data-testid="record-edit"]').attributes('title')).toBe('所屬期間已鎖定（庫存月結，鎖定至 2026-10-31），只能檢視');
  });

  it("I-07 B': a read-only state that is not cancelled keeps edit for the annotation; a cancelled one hides it", async () => {
    const open = await mountPage(annotated(), record({ frozenByEffects: true, values: { f_1: 'x', f_5: 'opt_13' } }));
    expect(enabled(open.w)).toBe(true);
    const cancelled = await mountPage(annotated(), record({ frozenByEffects: true, values: { f_1: 'x', f_5: 'opt_14' } }));
    expect(cancelled.w.find('[data-testid="record-edit"]').exists()).toBe(false);
  });

  // 審查 N7：和表單同一份判斷——參照鎖、簽核鎖、規則唯讀的註記不算可寫，不開「編輯」
  it.each([
    ['locked by a reference', { lockedByReference: ['f_3'] }],
    ['locked by an approval', { approvalLock: { fieldKeys: ['f_3'], detailRowsLocked: false } }],
  ])('an annotation %s does not open edit', async (_, extra) => {
    const { w } = await mountPage(annotated(), record({ frozenByEffects: true, values: { f_1: 'x', f_5: 'opt_13' }, ...(extra as Partial<DynamicRecord>) }));
    expect(w.find('[data-testid="record-edit"]').exists()).toBe(false);
    expect(w.find('[data-testid="frozen-notice"]').text()).toContain(zhTW.ledger.frozenStatusOnly);
  });

  it('an annotation made read-only by a rule does not open edit', async () => {
    const s = annotated();
    s.rules = [{ kind: 'readOnly', targets: ['field:3'], options: [], condition: { field: 1, op: 'eq', value: 'x' } }] as ModuleSchema['rules'];
    const { w } = await mountPage(s, record({ frozenByEffects: true, values: { f_1: 'x', f_5: 'opt_13' } }));
    expect(w.find('[data-testid="record-edit"]').exists()).toBe(false);
  });

  // 走查第 1 項：已取消的單說取消，不說「只能變更狀態或補註記欄位」
  it('a cancelled posted record says it is cancelled when the status is visible', async () => {
    const shown = await mountPage(annotated(), record({ frozenByEffects: true, editAccess: 'none', values: { f_1: 'x', f_5: 'opt_14' } }));
    expect(shown.w.find('[data-testid="frozen-notice"]').text()).toContain(zhTW.docflow.cancelledReadOnly);
  });

  // 第三次複審 R5、R6：狀態欄位看不到時 schema 不帶狀態機與狀態欄位，畫面只靠後端的編輯等級（I-17），提示不帶取消或唯讀狀態的原因
  const hiddenStatus = (withAnnotation = true): ModuleSchema => {
    const s = annotated();
    delete s.workflow;
    s.blocks[0]!.fields = s.blocks[0]!.fields.filter((f) => f.key !== 'f_5' && (withAnnotation || f.key !== 'f_3'));
    return s;
  };

  // 第四次複審 M3：編輯等級 none 時提示「只能檢視」，不說「只能變更狀態」（其實狀態也改不了）
  it('hidden status, posted and cancelled: edit is gone and the notice says view-only without saying cancelled', async () => {
    const { w } = await mountPage(hiddenStatus(), record({ frozenByEffects: true, editAccess: 'none', values: { f_1: 'x' } }));
    expect(w.find('[data-testid="record-edit"]').exists()).toBe(false);
    expect(w.find('[data-testid="frozen-notice"]').text()).toContain(zhTW.docflow.recordLockedForYou);
    expect(textWithoutHistory(w)).not.toContain(zhTW.ledger.frozenStatusOnly);
    expect(textWithoutHistory(w)).not.toContain(zhTW.docflow.cancelledReadOnly);
  });

  it('hidden status, posted and in a locked period with none: both notices say view-only', async () => {
    const { w } = await mountPage(hiddenStatus(), record({ frozenByEffects: true, editAccess: 'none', periodLock: lock, values: { f_1: 'x' } }));
    expect(w.find('[data-testid="frozen-notice"]').text()).toContain(zhTW.docflow.recordLockedForYou);
    expect(w.find('[data-testid="period-lock-banner"]').text()).toContain('只能檢視');
    expect(textWithoutHistory(w)).not.toContain(zhTW.ledger.frozenStatusOnly);
  });

  // 第四次複審 M6：已記帳、沒有可補欄位也沒有轉移，只有明細的履約手記可改：後端給 limited，「編輯」照開；期間鎖定、唯讀狀態不開
  const traced = (extra: Partial<DynamicRecord> = {}) => record({
    frozenByEffects: true, editAccess: 'limited', values: { f_1: 'x', f_5: 'opt_12' },
    details: { 'm-line': [record({ id: 71, moduleKey: 'm-line', values: { f_21: '1' }, manualTraceFields: ['f_21'] })] }, ...extra,
  });
  const noTransitions = (): ModuleSchema => {
    const s = annotated(true);
    s.workflow = { ...s.workflow!, transitions: [] };
    return s;
  };

  it('posted with only manual trace cells open: edit stays open', async () => {
    const { w } = await mountPage(noTransitions(), traced());
    expect(enabled(w)).toBe(true);
  });

  it.each([
    ['in a locked period', { periodLock: lock, editAccess: 'none' as const }],
    ['in a read-only state', { values: { f_1: 'x', f_5: 'opt_13' }, editAccess: 'none' as const }],
  ])('posted with manual trace cells but %s: edit is gone', async (_, extra) => {
    const { w } = await mountPage(noTransitions(), traced(extra));
    expect(enabled(w)).toBe(false);
  });

  // #564：只剩履約手記可改時，橫幅寫實；狀態看得到才換句（I-15、I-17）
  it('#564 posted with only manual trace cells: the banner says so, not "status only"', async () => {
    const { w } = await mountPage(noTransitions(), traced());
    const text = w.find('[data-testid="frozen-notice"]').text();
    expect(text).toContain(zhTW.ledger.frozenTraceOnly);
    expect(text).not.toContain(zhTW.ledger.frozenStatusOnly);
  });

  it('#564 posted with a transition left and manual trace cells: the banner names both', async () => {
    const { w } = await mountPage(annotated(true), traced({ values: { f_1: 'x', f_5: 'opt_11' } }));
    expect(w.find('[data-testid="frozen-notice"]').text()).toContain(zhTW.ledger.frozenStatusOrTrace);
  });

  it('#564 hidden status with only manual trace cells keeps the general notice', async () => {
    const { w } = await mountPage(hiddenStatus(false), traced({ values: { f_1: 'x' } }));
    const text = w.find('[data-testid="frozen-notice"]').text();
    expect(text).toContain(zhTW.ledger.frozenStatusOnly);
    expect(textWithoutHistory(w)).not.toContain(zhTW.ledger.frozenTraceOnly);
    expect(textWithoutHistory(w)).not.toContain(zhTW.ledger.frozenStatusOrTrace);
  });

  it('hidden status, cancelled straight from draft, no facts: edit is gone with the general view-only notice', async () => {
    const { w } = await mountPage(hiddenStatus(), record({ editAccess: 'none', values: { f_1: 'x' } }));
    expect(w.find('[data-testid="record-edit"]').exists()).toBe(false);
    expect(w.find('[data-testid="record-delete"]').exists()).toBe(false);
    expect(w.find('[data-testid="state-edit-locked-banner"]').text()).toContain(zhTW.docflow.recordLockedForYou);
    expect(textWithoutHistory(w)).not.toContain(zhTW.docflow.cancelledReadOnly);
  });

  it('hidden status, plain read-only state, no facts: edit stays open for the annotation without naming the reason', async () => {
    const { w } = await mountPage(hiddenStatus(), record({ editAccess: 'limited', values: { f_1: 'x' } }));
    expect(enabled(w)).toBe(true);
    expect(w.find('[data-testid="record-delete"]').exists()).toBe(false);
    expect(w.find('[data-testid="state-edit-locked-banner"]').text()).toContain(zhTW.docflow.recordAnnotationOnly);
    const blind = await mountPage(hiddenStatus(false), record({ editAccess: 'none', values: { f_1: 'x' } }));
    expect(blind.w.find('[data-testid="record-edit"]').exists()).toBe(false);
    expect(blind.w.find('[data-testid="state-edit-locked-banner"]').text()).toContain(zhTW.docflow.recordLockedForYou);
  });

  it('a reader without edit and an approval grant reader get no annotation or edit-level notice', async () => {
    const reader = await mountPage({ ...hiddenStatus(), permissions: { ...all, edit: false, delete: false } }, record({ values: { f_1: 'x' } }));
    expect(reader.w.find('[data-testid="record-edit"]').exists()).toBe(false);
    expect(reader.w.find('[data-testid="state-edit-locked-banner"]').exists()).toBe(false);
    const granted = await mountPage(hiddenStatus(), record({ approvalGrant: true, values: { f_1: 'x' } }));
    expect(granted.w.find('[data-testid="record-edit"]').exists()).toBe(false);
    expect(granted.w.find('[data-testid="state-edit-locked-banner"]').exists()).toBe(false);
    expect(textWithoutHistory(granted.w)).not.toContain(zhTW.ledger.annotationHint);
  });
});
