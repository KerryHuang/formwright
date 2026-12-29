import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField, SchemaWorkflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import GenericSelect from 'src/components/framework/GenericSelect.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DynamicField from './DynamicField.vue';
import DynamicForm from './DynamicForm.vue';
import DetailGrid from 'src/presentation/dynamic/details/DetailGrid.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecord: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const text = (id: number, label: string, config: Partial<SchemaField['config']> = {}): SchemaField =>
  ({ id, key: `f_${id}`, type: 'text', label: { 'zh-TW': label }, options: [], config: { ...base, ...config } });
const status: SchemaField = {
  id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, config: base,
  options: [11, 12, 13].map((n) => ({ value: `opt_${n}`, label: { 'zh-TW': `s${n}` }, active: true })),
};
const customer: SchemaField = {
  id: 10, key: 'f_10', type: 'reference', label: { 'zh-TW': '客戶' }, options: [],
  config: { ...base, refTarget: { kind: 'module', key: 'cust' }, fill: { mode: 'lock', map: [{ from: 31, to: 2 }, { from: 32, to: 3 }] } },
  reference: { kind: 'module', key: 'cust', name: { 'zh-TW': '客戶' }, lightUrl: '/modules/cust/light' },
};
const workflow: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: true }, { value: 'opt_13', readOnly: true }],
  transitions: [{ from: 'opt_11', to: 'opt_12' }, { from: 'opt_12', to: 'opt_13' }],
};
const schema = (extra: Partial<ModuleSchema> = {}): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    text(1, '名稱'), text(2, '客戶名稱', { readOnly: true }), text(3, '付款條件'), status, customer,
  ] }], ...extra,
});
const record = (state: string): DynamicRecord => ({
  id: 7, moduleKey: 'm', title: 'abc', values: { f_1: 'abc', f_5: state }, ownerUserId: 'a', createdUserId: 'a', createdTime: '',
  modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv1', references: {}, hostKey: null,
});

function mountForm(props: Record<string, unknown>) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema: schema(), mode: 'create', ...props },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}
const fieldProps = (w: ReturnType<typeof mountForm>, key: string) =>
  w.findAllComponents(DynamicField).find((c) => c.props('field').key === key)!.props();

const allowed = (w: ReturnType<typeof mountForm>, key: string) => [...(fieldProps(w, key).allowedOptions as Set<string>)].sort();

describe('DynamicForm workflow', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });

  it('on create starts at the initial state and offers only it', async () => {
    const w = mountForm({ schema: schema({ workflow }) });
    await flushPromises();
    expect(allowed(w, 'f_5')).toEqual(['opt_11']);
    await w.find('form').trigger('submit');
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
    expect((w.emitted('submit')![0]![0] as Record<string, unknown>).f_5).toBe('opt_11');
  });

  it('on edit offers the current state plus the reachable ones', async () => {
    const w = mountForm({ schema: schema({ workflow }), mode: 'edit', record: record('opt_11') });
    await flushPromises();
    expect(allowed(w, 'f_5')).toEqual(['opt_11', 'opt_12']);
    expect(w.find('[data-testid="workflow-readonly"]').exists()).toBe(false);
  });

  it('status field hint names the approval targets', async () => {
    const wf: SchemaWorkflow = { ...workflow, transitions: [{ from: 'opt_11', to: 'opt_12', approval: true }, { from: 'opt_11', to: 'opt_13' }] };
    const w = mountForm({ schema: schema({ workflow: wf }), mode: 'edit', record: record('opt_11') });
    await flushPromises();
    expect(allowed(w, 'f_5')).toEqual(['opt_11', 'opt_13']);
    expect(w.find('[data-testid="approval-use-submit-hint"]').text()).toContain('s12');
    expect(w.find('[data-testid="approval-use-submit-hint"]').text()).not.toContain('s13');
    const plain = mountForm({ schema: schema({ workflow }), mode: 'edit', record: record('opt_11') });
    await flushPromises();
    expect(plain.find('[data-testid="approval-use-submit-hint"]').exists()).toBe(false);
  });

  it('a read-only state locks every field except the status, which can still advance', async () => {
    const w = mountForm({ schema: schema({ workflow }), mode: 'edit', record: record('opt_12') });
    await flushPromises();
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe(zhTW.docflow.readOnlyState);
    expect(fieldProps(w, 'f_1').readonly).toBe(true);
    expect(fieldProps(w, 'f_5').readonly).toBe(false);
    expect(allowed(w, 'f_5')).toEqual(['opt_12', 'opt_13']);
    expect(w.find('button[type="submit"]').exists()).toBe(true);
  });

  it('a record an event already posted locks every field except the status, and says why', async () => {
    const w = mountForm({ schema: schema({ workflow }), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true } });
    await flushPromises();
    expect(w.find('[data-testid="frozen-readonly"]').text()).toBe(zhTW.ledger.frozenStatusOnly);   // 沒有可補欄位：不提補註記（審查 N7）
    expect(w.find('[data-testid="workflow-readonly"]').exists()).toBe(false);
    expect(fieldProps(w, 'f_1').readonly).toBe(true);
    expect(fieldProps(w, 'f_5').readonly).toBe(false);
    expect(w.find('button[type="submit"]').exists()).toBe(true);
  });

  // 代做 #8 主控裁決（s2e §4.13）：以「保存值＋新狀態」投影判斷，只放行保存值為空、因這次改狀態才變必填的欄位
  const withReason = (rules: ModuleSchema['rules']) => {
    const s = schema({ workflow, rules });
    s.blocks[0]!.fields.push(text(4, '取消原因'), text(6, '說明'));
    return s;
  };
  const pickStatus = async (w: ReturnType<typeof mountForm>, value: string) => {
    w.findAllComponents(DynamicField).find((c) => c.props('field').key === 'f_5')!.findComponent(GenericSelect).vm.$emit('update:modelValue', value);
    await flushPromises();
  };
  const toCancel = (field: number) => ({ kind: 'required' as const, targets: [`field:${field}`], condition: { field: 5, op: 'eq' as const, value: 'opt_12' }, options: [] });

  it('已記帳：改狀態才變必填、保存值為空的欄位（例如取消原因）跟著狀態開放，其他欄位仍鎖住', async () => {
    const w = mountForm({ schema: withReason([toCancel(4)]), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true } });
    await flushPromises();
    expect(fieldProps(w, 'f_4').readonly).toBe(true);
    await pickStatus(w, 'opt_12');
    expect(fieldProps(w, 'f_4').readonly).toBe(false);
    expect(fieldProps(w, 'f_4').required).toBe(true);
    expect(fieldProps(w, 'f_10').readonly).toBe(true);
  });

  // fl1 第三次複審 R3：唯讀狀態（沒有事實鎖）合法轉移時，隨狀態必填的欄位同樣跟著開放（與後端同一份豁免）
  it('唯讀狀態：轉出時才變必填、保存值為空的欄位跟著狀態開放，其他欄位仍鎖住', async () => {
    const toClose = { kind: 'required' as const, targets: ['field:4'], condition: { field: 5, op: 'eq' as const, value: 'opt_13' }, options: [] };
    const w = mountForm({ schema: withReason([toClose]), mode: 'edit', record: record('opt_12') });
    await flushPromises();
    expect(fieldProps(w, 'f_4').readonly).toBe(true);
    await pickStatus(w, 'opt_13');
    expect(fieldProps(w, 'f_4').readonly).toBe(false);
    expect(fieldProps(w, 'f_4').required).toBe(true);
    expect(fieldProps(w, 'f_1').readonly).toBe(true);
  });

  it('已記帳：改狀態才變必填但保存值已有值的欄位照鎖', async () => {
    const w = mountForm({ schema: withReason([toCancel(1)]), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true } });
    await flushPromises();
    await pickStatus(w, 'opt_12');
    expect(fieldProps(w, 'f_1').readonly).toBe(true);
  });

  it('已記帳：只依保存值＋新狀態判斷，不看表單即時值（取消原因填「其他」才必填的說明不開放）', async () => {
    const other = { kind: 'required' as const, targets: ['field:6'], options: [],
      condition: { all: [{ field: 5, op: 'eq' as const, value: 'opt_12' }, { field: 4, op: 'eq' as const, value: '其他' }] } };
    const w = mountForm({ schema: withReason([toCancel(4), other]), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true } });
    await flushPromises();
    await pickStatus(w, 'opt_12');
    w.findAllComponents(DynamicField).find((c) => c.props('field').key === 'f_4')!.findComponent(quasar.QInput).vm.$emit('update:modelValue', '其他');
    await flushPromises();
    expect(fieldProps(w, 'f_6').readonly).toBe(true);
  });

  it('已記帳：可手記的履約格子只在非唯讀狀態開放（唯讀狀態不開、也不能存）', async () => {
    const qty = text(21, '已出貨量');
    const details = [{ moduleKey: 'm-line', name: { 'zh-TW': '明細' }, parentFieldId: 20, parentFieldKey: 'f_20', titleFieldKey: null, fields: [qty], rules: [] }];
    const lines = { 'm-line': [{ ...record('opt_11'), id: 71, moduleKey: 'm-line', values: { f_21: '1' }, manualTraceFields: ['f_21'] }] };
    const open = mountForm({ schema: schema({ workflow, details }), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true, details: lines } });
    await flushPromises();
    expect((open.vm as unknown as { canSave: boolean }).canSave).toBe(true);
    // opt_13 唯讀、沒有轉出：表頭在唯讀狀態時例外不適用（§4.13 第 4 點）
    const locked = mountForm({ schema: schema({ workflow, details }), mode: 'edit', record: { ...record('opt_13'), frozenByEffects: true, details: lines } });
    await flushPromises();
    expect((locked.vm as unknown as { canSave: boolean }).canSave).toBe(false);
  });

  // 審查 N2：所屬期間已鎖定時不開手記（期間鎖的豁免只給純補註記），沒鎖時照開
  it('已記帳：期間鎖定時可手記的履約格子也不開', async () => {
    const qty = text(21, '已出貨量');
    const details = [{ moduleKey: 'm-line', name: { 'zh-TW': '明細' }, parentFieldId: 20, parentFieldKey: 'f_20', titleFieldKey: null, fields: [qty], rules: [] }];
    const lines = { 'm-line': [{ ...record('opt_11'), id: 71, moduleKey: 'm-line', values: { f_21: '1' }, manualTraceFields: ['f_21'] }] };
    const lock = { code: 'close', name: { 'zh-TW': '月結' }, lockedThrough: '2026-10-31', header: false };
    const open = mountForm({ schema: schema({ workflow, details }), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true, details: lines } });
    await flushPromises();
    expect(open.findComponent(DetailGrid).props('manualOnly')).toBe(true);
    const locked = mountForm({ schema: schema({ workflow, details }), mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true, details: lines, periodLock: lock } });
    await flushPromises();
    expect(locked.findComponent(DetailGrid).props('manualOnly')).toBe(false);
    expect((locked.vm as unknown as { canSave: boolean }).canSave).toBe(false);
  });

  // fl1 第四次複審 M6、M3：真實 DTO 帶編輯等級。沒有轉移、沒有可補欄位、只有履約手記可改的已記帳單，後端回 limited 照樣能存；
  // 回 none（手記也關了）時不能存，提示「只能檢視」而不是「只能變更狀態」
  it('已記帳：只有履約手記可改時 limited 能存；none 不能存、提示只能檢視', async () => {
    const qty = text(21, '已出貨量');
    const details = [{ moduleKey: 'm-line', name: { 'zh-TW': '明細' }, parentFieldId: 20, parentFieldKey: 'f_20', titleFieldKey: null, fields: [qty], rules: [] }];
    const stuck = { ...workflow, transitions: [] };
    const row = (manual: string[]) => ({ 'm-line': [{ ...record('opt_11'), id: 71, moduleKey: 'm-line', values: { f_21: '1' }, manualTraceFields: manual }] });
    const open = mountForm({ schema: schema({ workflow: stuck, details }), mode: 'edit',
      record: { ...record('opt_11'), frozenByEffects: true, editAccess: 'limited', details: row(['f_21']) } });
    await flushPromises();
    expect((open.vm as unknown as { canSave: boolean }).canSave).toBe(true);
    expect(open.findComponent(DetailGrid).props('manualOnly')).toBe(true);
    const none = mountForm({ schema: schema({ workflow: stuck, details }), mode: 'edit',
      record: { ...record('opt_11'), frozenByEffects: true, editAccess: 'none', details: row([]) } });
    await flushPromises();
    expect((none.vm as unknown as { canSave: boolean }).canSave).toBe(false);
    expect(none.find('[data-testid="frozen-readonly"]').text()).toBe(zhTW.docflow.recordLockedForYou);
  });

  it('#564 表單橫幅：只剩履約手記可改時寫實；還能轉狀態時兩者都寫', async () => {
    const qty = text(21, '已出貨量');
    const details = [{ moduleKey: 'm-line', name: { 'zh-TW': '明細' }, parentFieldId: 20, parentFieldKey: 'f_20', titleFieldKey: null, fields: [qty], rules: [] }];
    const lines = { 'm-line': [{ ...record('opt_11'), id: 71, moduleKey: 'm-line', values: { f_21: '1' }, manualTraceFields: ['f_21'] }] };
    const posted = { ...record('opt_11'), frozenByEffects: true, editAccess: 'limited' as const, details: lines };
    const banner = async (s: ModuleSchema) => {
      const w = mountForm({ schema: s, mode: 'edit', record: posted });
      await flushPromises();
      return w.find('[data-testid="frozen-readonly"]').text();
    };
    expect(await banner(schema({ workflow: { ...workflow, transitions: [] }, details }))).toBe(zhTW.ledger.frozenTraceOnly);
    expect(await banner(schema({ workflow, details }))).toBe(zhTW.ledger.frozenStatusOrTrace);
    expect(await banner(schema({ details }))).toBe(zhTW.ledger.frozenStatusOnly);
  });

  it('a posted record without a state machine has nothing to save', async () => {
    const w = mountForm({ mode: 'edit', record: { ...record('opt_11'), frozenByEffects: true } });
    await flushPromises();
    expect(fieldProps(w, 'f_1').readonly).toBe(true);
    expect(w.find('button[type="submit"]').exists()).toBe(false);
  });

  it('a read-only state with no way out has nothing to save', async () => {
    const w = mountForm({ schema: schema({ workflow }), mode: 'edit', record: record('opt_13') });
    await flushPromises();
    expect(w.find('button[type="submit"]').exists()).toBe(false);
  });

  it('the status field cannot be cleared: it is required, so the select shows no clear button', async () => {
    const w = mountForm({ schema: schema({ workflow }), mode: 'edit', record: record('opt_11') });
    await flushPromises();
    expect(fieldProps(w, 'f_5').required).toBe(true);
    expect(fieldProps(w, 'f_1').required).toBe(false);
    const select = w.findAllComponents(DynamicField).find((c) => c.props('field').key === 'f_5')!.findComponent(quasar.QSelect);
    expect(select.props('clearable')).toBe(false);
  });

  it('without a workflow nothing changes', async () => {
    const w = mountForm({ mode: 'edit', record: record('opt_11') });
    await flushPromises();
    expect(fieldProps(w, 'f_5').allowedOptions).toBeUndefined();
    expect(fieldProps(w, 'f_5').required).toBe(false);
    expect(fieldProps(w, 'f_1').readonly).toBe(false);
  });
});

describe('DynamicForm fill', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  const pick = async (w: ReturnType<typeof mountForm>, id: number | null) => {
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', id);
    await flushPromises();
  };
  const submitted = async (w: ReturnType<typeof mountForm>) => {
    await w.find('form').trigger('submit');
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
    return w.emitted('submit')![0]![0] as Record<string, unknown>;
  };

  it('copies the picked record into the mapped fields and keeps lock targets read-only', async () => {
    api.getRecord.mockResolvedValue({ ...record('x'), id: 3, values: { f_31: 'Acme', f_32: 'Net 30' } });
    const w = mountForm({});
    await pick(w, 3);
    expect(api.getRecord).toHaveBeenCalledWith(3);
    expect(fieldProps(w, 'f_2').readonly).toBe(true);
    const values = await submitted(w);
    expect(values).toMatchObject({ f_2: 'Acme', f_3: 'Net 30', f_10: 3 });
  });

  it('clearing the reference clears the lock targets', async () => {
    api.getRecord.mockResolvedValue({ ...record('x'), id: 3, values: { f_31: 'Acme', f_32: 'Net 30' } });
    const w = mountForm({});
    await pick(w, 3);
    await pick(w, null);
    expect((await submitted(w)).f_2).toBeNull();
  });

  it('does not fetch when an existing record loads with its reference already set', async () => {
    const rec = { ...record('x'), values: { f_1: 'abc', f_10: 3, f_2: 'Acme' } };
    mountForm({ mode: 'edit', record: rec });
    await flushPromises();
    expect(api.getRecord).not.toHaveBeenCalled();
  });

  it('fills a prefilled reference on create', async () => {
    api.getRecord.mockResolvedValue({ ...record('x'), id: 3, values: { f_31: 'Acme' } });
    const w = mountForm({ initial: { f_10: 3 } });
    await flushPromises();
    expect(api.getRecord).toHaveBeenCalledWith(3);
    expect((await submitted(w)).f_2).toBe('Acme');
  });
});
