import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField, SchemaWorkflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicField from './DynamicField.vue';
import DynamicForm from './DynamicForm.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecord: vi.fn() } }));

// T-AN17（fl1 F-01）：已記帳的單據只有可補欄位與狀態能改，可補欄位旁標「可補」；取消類狀態與不在可修改群組時照鎖（D-05、I-07 B'）
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const text = (id: number, label: string, config: Partial<SchemaField['config']> = {}): SchemaField =>
  ({ id, key: `f_${id}`, type: 'text', label: { 'zh-TW': label }, options: [], config: { ...base, ...config } });
const status: SchemaField = {
  id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, config: base,
  options: [11, 12, 13, 14].map((n) => ({ value: `opt_${n}`, label: { 'zh-TW': `s${n}` }, active: true })),
};
const workflow: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: false }, { value: 'opt_13', readOnly: true }, { value: 'opt_14', readOnly: true, cancelled: true }],
  transitions: [{ from: 'opt_11', to: 'opt_12' }, { from: 'opt_12', to: 'opt_13' }],
};
const schema = (withWorkflow = true): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    text(1, '名稱'), text(2, '備註'), text(3, '已歸檔', { editableAfterBooking: true }), status,
  ] }], ...(withWorkflow ? { workflow } : {}),
});
const record = (state: string, extra: Partial<DynamicRecord> = {}): DynamicRecord => ({
  id: 7, moduleKey: 'm', title: 'abc', values: { f_1: 'abc', f_5: state }, ownerUserId: 'a', createdUserId: 'a', createdTime: '',
  modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv1', references: {}, hostKey: null, frozenByEffects: true, ...extra,
});

function mountForm(props: Record<string, unknown>) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema: schema(), mode: 'edit', ...props },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}
const readonlyOf = (w: ReturnType<typeof mountForm>, key: string) =>
  w.findAllComponents(DynamicField).find((c) => c.props('field').key === key)!.props('readonly');

describe('DynamicForm annotation fields after booking', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });

  it('keeps the annotation field and the status editable, locks the rest, and marks the annotation', async () => {
    const w = mountForm({ record: record('opt_12') });
    await flushPromises();
    expect(w.find('[data-testid="frozen-readonly"]').text()).toBe(zhTW.ledger.frozen);
    expect(readonlyOf(w, 'f_3')).toBe(false);
    expect(readonlyOf(w, 'f_5')).toBe(false);
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(readonlyOf(w, 'f_2')).toBe(true);
    expect(w.find('[data-testid="annotation-hint-f_3"]').text()).toBe(zhTW.ledger.annotationHint);
    expect(w.find('[data-testid="annotation-hint-f_2"]').exists()).toBe(false);
  });

  it("I-07 B': a read-only state that is not cancelled still opens the annotation field and says so", async () => {
    const w = mountForm({ record: record('opt_13', { frozenByEffects: false }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(false);
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe(zhTW.docflow.readOnlyStateAnnotation);
    expect(w.find('button[type="submit"]').exists()).toBe(true);
  });

  it('a cancelled state wins over the annotation field', async () => {
    const w = mountForm({ record: record('opt_14') });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(true);
    expect(w.find('button[type="submit"]').exists()).toBe(false);
  });

  // 審查 P1-07：期間鎖定時只開註記欄位，狀態也鎖；沒有可寫的註記就不給存
  const lock = { code: 'close', name: { 'zh-TW': '庫存月結' }, lockedThrough: '2026-10-31', header: false };
  it('posted and in a locked period: only the annotation field is open', async () => {
    const w = mountForm({ record: record('opt_12', { periodLock: lock }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(false);
    expect(readonlyOf(w, 'f_5')).toBe(true);
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(w.find('[data-testid="period-lock-readonly"]').text()).toContain('只能補標示「可補」的欄位');
    expect(w.find('button[type="submit"]').exists()).toBe(true);
  });

  it('only the period is locked: the annotation field is open, the rest is not', async () => {
    const w = mountForm({ record: record('opt_11', { frozenByEffects: false, periodLock: lock }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(false);
    expect(readonlyOf(w, 'f_2')).toBe(true);
    expect(readonlyOf(w, 'f_5')).toBe(true);
  });

  it('a locked period without an annotation the user can write cannot be saved', async () => {
    const s = schema();
    s.blocks[0]!.fields[2] = text(3, '已歸檔', { editableAfterBooking: true, readOnly: true });
    const w = mountForm({ schema: s, record: record('opt_11', { frozenByEffects: false, periodLock: lock }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(true);
    expect(w.find('[data-testid="period-lock-readonly"]').text()).toContain('只能檢視');
    expect(w.find('button[type="submit"]').exists()).toBe(false);
  });

  it('a user outside the editing groups cannot fill the annotation either', async () => {
    const w = mountForm({ record: record('opt_12', { stateEditLocked: true }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(true);
  });

  it('a posted record without a state machine can still be saved for its annotation field', async () => {
    const w = mountForm({ schema: schema(false), record: record('opt_12') });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(false);
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(w.find('button[type="submit"]').exists()).toBe(true);
  });

  // 審查 N7：可寫的註記欄位和詳細頁同一份判斷；參照鎖、簽核鎖、規則唯讀、帶值鎖住的註記不算，沒有可寫的就不給存、也不標「可補」
  it.each([
    ['locked by a reference', { lockedByReference: ['f_3'] }],
    ['locked by an approval', { approvalLock: { fieldKeys: ['f_3'], detailRowsLocked: false } }],
  ])('an annotation %s is not writable, has no mark, and cannot be saved', async (_, extra) => {
    const s = schema();
    s.workflow!.transitions = [];   // 狀態也轉不出去，唯一能存的理由只剩註記
    const w = mountForm({ schema: s, record: record('opt_12', extra as Partial<DynamicRecord>) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(true);
    expect(w.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(false);
    expect(w.find('button[type="submit"]').exists()).toBe(false);
    expect(w.find('[data-testid="frozen-readonly"]').text()).toBe(zhTW.ledger.frozenStatusOnly);
  });

  it('an annotation made read-only by a rule is not writable either', async () => {
    const s = schema();
    s.workflow!.transitions = [];
    s.rules = [{ kind: 'readOnly', targets: ['field:3'], options: [], condition: { field: 1, op: 'eq', value: 'abc' } }] as ModuleSchema['rules'];
    const w = mountForm({ schema: s, record: record('opt_12') });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(true);
    expect(w.find('button[type="submit"]').exists()).toBe(false);
  });

  // 走查第 1～3 項：已取消（已記帳）的單顯示取消的唯讀提示，不標「可補」，狀態下拉停用
  it('a cancelled posted record says it is cancelled, marks nothing and locks the status', async () => {
    const w = mountForm({ record: record('opt_14') });
    await flushPromises();
    expect(w.find('[data-testid="cancelled-readonly"]').text()).toBe(zhTW.docflow.cancelledReadOnly);
    expect(w.find('[data-testid="frozen-readonly"]').exists()).toBe(false);
    expect(w.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(false);
    expect(readonlyOf(w, 'f_5')).toBe(true);
  });

  // 第三次複審 R5、R6：狀態欄位看不到時 schema 不帶狀態機也不帶狀態欄位，前端只靠後端的編輯等級（I-17），提示不說取消或唯讀狀態
  const hiddenStatus = (): ModuleSchema => {
    const s = schema(false);
    s.blocks[0]!.fields = s.blocks[0]!.fields.filter((f) => f.key !== 'f_5');
    return s;
  };
  const hiddenRecord = (extra: Partial<DynamicRecord>) => record('opt_14', { frozenByEffects: false, values: { f_1: 'abc' }, ...extra });

  it('hidden status, cancelled straight from draft, no facts: nothing is writable and the notice is the general one', async () => {
    const w = mountForm({ schema: hiddenStatus(), record: hiddenRecord({ editAccess: 'none' }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(true);
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(w.find('button[type="submit"]').exists()).toBe(false);
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe(zhTW.docflow.recordLockedForYou);
    expect(w.find('[data-testid="cancelled-readonly"]').exists()).toBe(false);
    expect(w.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(false);
  });

  it('hidden status, plain read-only state, no facts: only the annotation opens and the notice gives no reason', async () => {
    const w = mountForm({ schema: hiddenStatus(), record: hiddenRecord({ editAccess: 'limited' }) });
    await flushPromises();
    expect(readonlyOf(w, 'f_3')).toBe(false);
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(readonlyOf(w, 'f_2')).toBe(true);
    expect(w.find('button[type="submit"]').exists()).toBe(true);
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe(zhTW.docflow.recordAnnotationOnly);
    expect(w.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(true);
  });

  it('a full edit level keeps the usual form; a visible cancelled state still says it is cancelled', async () => {
    const full = mountForm({ schema: hiddenStatus(), record: hiddenRecord({ editAccess: 'full' }) });
    await flushPromises();
    expect(readonlyOf(full, 'f_1')).toBe(false);
    expect(full.find('[data-testid="workflow-readonly"]').exists()).toBe(false);
    const shown = mountForm({ record: record('opt_14', { frozenByEffects: false, editAccess: 'none' }) });
    await flushPromises();
    expect(shown.find('[data-testid="cancelled-readonly"]').text()).toBe(zhTW.docflow.cancelledReadOnly);
    expect(shown.find('button[type="submit"]').exists()).toBe(false);
  });

  it('the annotation mark shows in a read-only state and a locked period too, only where the field is writable', async () => {
    const ro = mountForm({ record: record('opt_13', { frozenByEffects: false }) });
    await flushPromises();
    expect(ro.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(true);
    const period = mountForm({ record: record('opt_11', { frozenByEffects: false, periodLock: lock }) });
    await flushPromises();
    expect(period.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(true);
    expect(period.find('[data-testid="annotation-hint-f_2"]').exists()).toBe(false);
  });

  it('a record that is not posted shows no annotation mark', async () => {
    const w = mountForm({ record: record('opt_12', { frozenByEffects: false }) });
    await flushPromises();
    expect(w.find('[data-testid="annotation-hint-f_3"]').exists()).toBe(false);
    expect(readonlyOf(w, 'f_1')).toBe(false);
  });
});
