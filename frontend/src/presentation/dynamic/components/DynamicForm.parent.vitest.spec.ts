import { flushPromises, mount } from '@vue/test-utils';
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaDetail, SchemaField, SchemaRule } from 'src/domain/dynamic/types';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import DetailGrid from 'src/presentation/dynamic/details/DetailGrid.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicForm from './DynamicForm.vue';

// rf1（上層過濾）：挑選框依上層值、上層改值清空下層。
const PICK = '/modules/person/records/light?sourceModule=m&sourceField=';
const ref = (id: number, label: string, parent?: { id: number; label: string; scope?: 'header' }, config: Partial<SchemaField['config']> = {}): SchemaField => ({
  id, key: `f_${id}`, type: 'reference', label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, refTarget: { kind: 'module', key: 'person' }, ...config },
  reference: {
    kind: 'module', key: 'person', name: {}, lightUrl: '/modules/person/records/light',
    ...(parent && { pickUrl: `${PICK}f_${id}`, parent: { field: `f_${parent.id}`, label: { 'zh-TW': parent.label }, ...(parent.scope && { scope: parent.scope }) } }),
  },
});

const detail: SchemaDetail = {
  moduleKey: 'row', name: { 'zh-TW': '明細' }, parentFieldId: 20, parentFieldKey: 'f_20', titleFieldKey: 'f_21', rules: [],
  fields: [ref(21, '收件人', { id: 1, label: '客戶', scope: 'header' }), ref(22, '代收人', { id: 21, label: '收件人' })],
};
const fields = (): SchemaField[] => [
  ref(1, '客戶'),
  ref(2, '聯絡人', { id: 1, label: '客戶' }),
  ref(3, '代理人', { id: 2, label: '聯絡人' }),
  ref(4, '來源', undefined, { fill: { mode: 'lock', map: [{ from: 10, to: 1 }] } }),
];
const schemaOf = (list = fields(), extra: Partial<ModuleSchema> = {}): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '基本' }, collapsed: false, columns: 2, fields: list }], ...extra,
});
const rowRecord = (id: number, values: Record<string, unknown>): DynamicRecord => ({
  id, moduleKey: 'row', title: '', values, ownerUserId: 'admin', createdUserId: 'admin', createdTime: '',
  modifiedUserId: 'admin', modifiedTime: '', rowVersion: 'rv', references: {}, hostKey: null,
});
const record = (details?: DynamicRecord[]): DynamicRecord => ({
  ...rowRecord(7, { f_1: 5, f_2: 51, f_3: 52, f_4: null }), moduleKey: 'm', ...(details && { details: { row: details } }),
});

let notices: string[] = [];
function mountForm(props: Record<string, unknown> = {}) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(DynamicForm, {
    props: { schema: schemaOf(), mode: 'create', ...props },
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  (w.vm as unknown as { $q: { notify: (o: { message: string }) => void } }).$q.notify = (o) => { notices.push(o.message); };
  return w;
}
type Form = ReturnType<typeof mountForm>;
/** 表頭欄位照 schema 順序：客戶、聯絡人、代理人、來源。 */
const header = (w: Form, i: number) => w.findAllComponents(PopupSelect)[i]!;
const values = (w: Form) => [0, 1, 2].map((i) => header(w, i).props('modelValue'));
const cells = (w: Form) => w.findComponent(DetailGrid).findAllComponents(PopupSelect);
async function pick(c: ReturnType<typeof header>, v: number | null) {
  c.vm.$emit('update:modelValue', v);
  await flushPromises();
}

describe('DynamicForm parent filter', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    notices = [];
  });
  afterEach(() => { vi.restoreAllMocks(); document.body.innerHTML = ''; });

  it('RF-01/RF-02: blocks the picker while the parent is blank, then asks with the parent value', async () => {
    const w = mountForm();
    await flushPromises();
    expect(header(w, 1).props('blocked')).toBe('請先選客戶');
    await pick(header(w, 0), 5);
    expect(header(w, 1).props('blocked')).toBeFalsy();
    expect(header(w, 1).props('lightUrl')).toBe(`${PICK}f_2&parentValue=5`);
    expect(header(w, 2).props('blocked')).toBe('請先選聯絡人');
    expect(header(w, 0).props('blocked')).toBeFalsy();
    expect(notices).toEqual([]);
  });

  it('RF-03: opening a record keeps the stored values; the same parent value keeps them too', async () => {
    const w = mountForm({ mode: 'edit', record: record() });
    await flushPromises();
    expect(values(w)).toEqual([5, 51, 52]);
    await pick(header(w, 0), 5);
    expect(values(w)).toEqual([5, 51, 52]);
    expect(notices).toEqual([]);
  });

  it('RF-03: changing the parent clears the whole chain, says so once, and submits the cleared values', async () => {
    const w = mountForm({ mode: 'edit', record: record() });
    await flushPromises();
    await pick(header(w, 0), 6);
    expect(values(w)).toEqual([6, null, null]);
    expect(notices).toEqual(['聯絡人、代理人已清空，因為客戶改了']);
    await w.find('form').trigger('submit');
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
    expect(w.emitted('submit')![0]![0]).toEqual({ f_1: 6, f_2: null, f_3: null });
  });

  it('RF-03: clearing the parent clears the children; a reloaded record does not', async () => {
    const w = mountForm({ mode: 'edit', record: record() });
    await flushPromises();
    await pick(header(w, 0), null);
    expect(values(w)).toEqual([null, null, null]);
    notices = [];
    await w.setProps({ record: { ...record(), values: { f_1: 8, f_2: 81, f_3: 82, f_4: null }, rowVersion: 'rv2' } });
    await flushPromises();
    expect(values(w)).toEqual([8, 81, 82]);
    expect(notices).toEqual([]);
  });

  it('RF-03: a read-only child is left alone', async () => {
    const list = fields();
    list[1] = ref(2, '聯絡人', { id: 1, label: '客戶' }, { readOnly: true });
    const w = mountForm({ mode: 'edit', record: record(), schema: schemaOf(list) });
    await flushPromises();
    await pick(header(w, 0), 6);
    expect(values(w)).toEqual([6, 51, 52]);
    expect(notices).toEqual([]);
  });

  it('RF-03: a fill that writes the parent counts as a change; children written by the same fill stay', async () => {
    const spy = vi.spyOn(dynamicApi, 'getRecord').mockResolvedValue(rowRecord(9, { f_10: 6, f_11: 61 }));
    const w = mountForm({ mode: 'edit', record: record() });
    await flushPromises();
    await pick(header(w, 3), 9);
    expect(spy).toHaveBeenCalledWith(9);
    expect(values(w)).toEqual([6, null, null]);

    const list = fields();
    list[3] = ref(4, '來源', undefined, { fill: { mode: 'lock', map: [{ from: 10, to: 1 }, { from: 11, to: 2 }] } });
    list[1] = ref(2, '聯絡人', { id: 1, label: '客戶' });
    const both = mountForm({ schema: schemaOf(list) });
    await flushPromises();
    await pick(header(both, 3), 9);
    expect(values(both).slice(0, 2)).toEqual([6, 61]);
  });

  it('RF-03: detail cells follow the header; changing it clears every row once, and the row chain', async () => {
    const rows = [rowRecord(31, { f_21: 51, f_22: 53 }), rowRecord(32, { f_21: 52, f_22: null })];
    const w = mountForm({ mode: 'edit', record: record(rows), schema: schemaOf(fields().slice(0, 1), { details: [detail] }) });
    await flushPromises();
    expect(cells(w)[0]!.props('lightUrl')).toBe(`${PICK}f_21&parentValue=5`);
    expect(cells(w)[1]!.props('lightUrl')).toBe(`${PICK}f_22&parentValue=51`);
    await pick(header(w, 0), 6);
    expect(cells(w).map((c) => c.props('modelValue'))).toEqual([null, null, null, null]);
    expect(cells(w)[0]!.props('lightUrl')).toBe(`${PICK}f_21&parentValue=6`);
    expect(cells(w)[1]!.props('blocked')).toBe('請先選收件人');
    expect(notices).toEqual(['收件人、代收人已清空，因為客戶改了']);
  });

  it('RF-03: changing a parent inside a detail row clears that row only', async () => {
    const rows = [rowRecord(31, { f_21: 51, f_22: 53 }), rowRecord(32, { f_21: 52, f_22: 54 })];
    const w = mountForm({ mode: 'edit', record: record(rows), schema: schemaOf(fields().slice(0, 1), { details: [detail] }) });
    await flushPromises();
    await pick(cells(w)[0]!, 55);
    expect(cells(w).map((c) => c.props('modelValue'))).toEqual([55, null, 52, 54]);
    expect(notices).toEqual(['代收人已清空，因為收件人改了']);
  });

  it('RF-03: rows of a read-only record state are not touched', async () => {
    const rules: SchemaRule[] = [];
    const rows = [rowRecord(31, { f_21: 51, f_22: 53 })];
    const locked = { ...record(rows), approvalLock: { fieldKeys: [], detailRowsLocked: true } };
    const w = mountForm({ mode: 'edit', record: locked, schema: schemaOf(fields().slice(0, 1), { details: [{ ...detail, rules }] }) });
    await flushPromises();
    await pick(header(w, 0), 6);
    expect(cells(w).map((c) => c.props('modelValue'))).toEqual([51, 53]);
    expect(notices).toEqual([]);
  });
});
