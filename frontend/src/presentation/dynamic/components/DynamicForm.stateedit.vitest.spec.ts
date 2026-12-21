import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaDetail, SchemaField, SchemaWorkflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DetailGrid from 'src/presentation/dynamic/details/DetailGrid.vue';
import DynamicField from './DynamicField.vue';
import DynamicForm from './DynamicForm.vue';

// 狀態的可修改群組（gr1 K-01，T-GR21）：伺服器帶 stateEditLocked 時整張唯讀、明細唯讀、附件不能增減，只剩狀態欄位，提示和唯讀狀態不同。
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const field = (id: number, label: string, type: SchemaField['type'] = 'text'): SchemaField =>
  ({ id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [], config: { ...base } });
const status: SchemaField = {
  ...field(5, '狀態', 'enum'),
  options: [11, 12, 13].map((n) => ({ value: `opt_${n}`, label: { 'zh-TW': `s${n}` }, active: true })),
};
const workflow: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: false }, { value: 'opt_13', readOnly: true }],
  transitions: [{ from: 'opt_11', to: 'opt_12' }, { from: 'opt_12', to: 'opt_13' }],
};
const line: SchemaDetail = {
  moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_11', fields: [field(11, '品名')], rules: [],
};
const schema: ModuleSchema = {
  key: 'req', programCode: 'DYN_REQ', name: { 'zh-TW': '申請單' }, titleFieldKey: 'f_1', version: 1, rules: [], workflow, details: [line],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [field(1, '名稱'), field(3, '備註'), field(4, '附件', 'attachment'), status] }],
};
const record = (state: string, stateEditLocked?: boolean): DynamicRecord => ({
  id: 7, moduleKey: 'req', title: 'abc', values: { f_1: 'abc', f_3: 'm', f_5: state }, ownerUserId: 'a', createdUserId: 'a', createdTime: '',
  modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv1', references: {}, hostKey: null, ...(stateEditLocked && { stateEditLocked }),
});

function mountForm(rec: DynamicRecord, s: ModuleSchema = schema) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema: s, mode: 'edit', record: rec },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}
const readonlyOf = (w: ReturnType<typeof mountForm>, key: string) =>
  w.findAllComponents(DynamicField).find((c) => c.props('field').key === key)!.props('readonly');

describe('DynamicForm 狀態的可修改群組', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });

  it('被鎖時表頭、附件、明細唯讀，只剩狀態欄位，提示說明要找有權限的同事', async () => {
    const w = mountForm(record('opt_12', true));
    await flushPromises();
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(readonlyOf(w, 'f_3')).toBe(true);
    expect(readonlyOf(w, 'f_4')).toBe(true);
    expect(readonlyOf(w, 'f_5')).toBe(false);
    expect(w.findComponent(DetailGrid).props('readonly')).toBe(true);
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe('這個狀態的單據你只能檢視，要修改請洽有權限的同事');
  });

  it('沒帶旗標時照常可改，沒有提示', async () => {
    const w = mountForm(record('opt_12'));
    await flushPromises();
    expect(readonlyOf(w, 'f_1')).toBe(false);
    expect(w.findComponent(DetailGrid).props('readonly')).toBe(false);
    expect(w.find('[data-testid="workflow-readonly"]').exists()).toBe(false);
  });

  it('唯讀狀態維持原本的提示', async () => {
    const w = mountForm(record('opt_13', true));
    await flushPromises();
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe('目前狀態為唯讀，只能變更狀態');
  });

  it('看不到狀態欄位（schema 不帶狀態機）時照樣唯讀，提示不帶狀態或原因（P1-05）', async () => {
    const hidden: ModuleSchema = { ...schema, workflow: undefined, blocks: [{ ...schema.blocks[0]!, fields: schema.blocks[0]!.fields.filter((f) => f.key !== 'f_5') }] };
    const rec = record('opt_12', true);
    delete rec.values.f_5;
    const w = mountForm(rec, hidden);
    await flushPromises();
    expect(readonlyOf(w, 'f_1')).toBe(true);
    expect(w.find('[data-testid="workflow-readonly"]').text()).toBe('這筆單據你目前只能檢視');
  });

  it('被鎖時只改狀態送出的內容只有狀態、沒有明細', async () => {
    const w = mountForm(record('opt_12', true));
    await flushPromises();
    w.findAllComponents(DynamicField).find((c) => c.props('field').key === 'f_5')!.findComponent({ name: 'QSelect' }).vm.$emit('update:modelValue', 'opt_13');
    await flushPromises();
    await w.find('form').trigger('submit');
    // 送出前的驗證是非同步的，CI 較慢時一次 flushPromises 等不到（gr1 修正第二輪）；照其他表單測試等到真的送出
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
    const [values, details] = w.emitted('submit')!.at(-1) as [Record<string, unknown>, Record<string, unknown[]>];
    expect(values).toEqual({ f_5: 'opt_13' });
    expect(details).toEqual({});
  });
});
