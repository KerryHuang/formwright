import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import DynamicForm from 'src/presentation/dynamic/components/DynamicForm.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import BoardMoveFormDialog from './BoardMoveFormDialog.vue';

const cfg = { required: false, readOnly: false, showInList: false, isFilterable: true, isSortable: false };
const opt = (id: number, label: string) => ({ value: `opt_${id}`, label: { 'zh-TW': label }, active: true });
const status: SchemaField = { id: 1, key: 'f_1', type: 'enum', label: { 'zh-TW': '狀態' }, options: [opt(1, '處理中'), opt(2, '結案')], config: cfg };
const resolution: SchemaField = { id: 2, key: 'f_2', type: 'text', label: { 'zh-TW': '處理說明' }, options: [], config: cfg };

// 結案後全單唯讀、結案時處理說明必填（設備報修的同款規則）
const schema: ModuleSchema = {
  key: 'repair', programCode: 'DYN_REPAIR', name: { 'zh-TW': '報修' }, titleFieldKey: 'f_2', version: 1,
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  rules: [
    { kind: 'readOnly', targets: ['*'], condition: { field: 1, op: 'eq', value: 'opt_2' }, options: [] },
    { kind: 'required', targets: ['field:2'], condition: { field: 1, op: 'eq', value: 'opt_2' }, options: [] },
  ],
  blocks: [{ id: 1, label: { 'zh-TW': '基本資料' }, collapsed: false, columns: 2, fields: [status, resolution] }],
};

const record: DynamicRecord = {
  id: 7, moduleKey: 'repair', title: '', values: { f_1: 'opt_1', f_2: null }, ownerUserId: 'admin',
  createdUserId: 'admin', createdTime: '', modifiedUserId: 'admin', modifiedTime: '', rowVersion: 'rv1', references: {}, hostKey: null,
};

function mountDialog() {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(BoardMoveFormDialog, {
    props: { schema, recordId: 7, groupByKey: 'f_1', value: 'opt_2', columnLabel: '結案', modelValue: true },
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
      stubs: { QDialog: { template: '<div><slot /></div>' } },
    },
  });
}

const resolutionInput = (w: ReturnType<typeof mountDialog>) =>
  w.findAll('.q-field').find((f) => f.text().includes('處理說明'))!.find('input');

async function submit(w: ReturnType<typeof mountDialog>) {
  await w.find('form').trigger('submit');
  await new Promise((r) => setTimeout(r, 30)); // vee-validate validates asynchronously
  await flushPromises();
}

describe('BoardMoveFormDialog（審查 r1 必修 1、7）', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    vi.spyOn(dynamicApi, 'getRecord').mockResolvedValue(record);
  });
  afterEach(() => vi.restoreAllMocks());

  it('移到「結案」時，結案後全單唯讀的規則還沒成立：欄位能填、有存檔鈕，必填照目標狀態判斷', async () => {
    const update = vi.spyOn(dynamicApi, 'updateRecord').mockResolvedValue({ ...record, values: { f_1: 'opt_2', f_2: '更換軸承' }, rowVersion: 'rv2' });
    const w = mountDialog();
    await flushPromises();
    expect(w.text()).not.toContain(zhTW.dynamic.recordReadOnly);
    expect(w.find('button[type="submit"]').exists()).toBe(true);
    expect(resolutionInput(w).attributes('readonly')).toBeUndefined();

    await submit(w);
    expect(update).not.toHaveBeenCalled(); // 處理說明必填（目標狀態是結案）

    await resolutionInput(w).setValue('更換軸承');
    await submit(w);
    expect(update).toHaveBeenCalledTimes(1);
    const [id, values, rowVersion] = update.mock.calls[0]!;
    expect(id).toBe(7);
    expect(values).toEqual({ f_1: 'opt_2', f_2: '更換軸承' });
    expect(rowVersion).toBe('rv1');
    expect(w.emitted('saved')).toBeTruthy();
  });

  it('冪等鍵跟著內容：重送同樣的內容沿用，改過說明就換；同一筆送出中不會再送', async () => {
    const update = vi.spyOn(dynamicApi, 'updateRecord').mockRejectedValue({ status: 0 });
    const w = mountDialog();
    await flushPromises();
    for (const text of ['更換軸承', '更換軸承', '更換馬達']) {
      await resolutionInput(w).setValue(text);
      await submit(w);
    }
    const keys = update.mock.calls.map((c) => c[4]);
    expect(keys).toHaveLength(3);
    for (const k of keys) expect(k).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    expect(keys[1]).toBe(keys[0]);
    expect(keys[2]).not.toBe(keys[0]);
    update.mockReturnValue(new Promise(() => {}));
    w.findComponent(DynamicForm).vm.$emit('submit', { f_2: 'x' }, {});
    w.findComponent(DynamicForm).vm.$emit('submit', { f_2: 'x' }, {});
    await flushPromises();
    expect(update).toHaveBeenCalledTimes(4);
  });

  it('表單裡上傳附件後，存檔用上傳回來的新版本', async () => {
    const update = vi.spyOn(dynamicApi, 'updateRecord').mockResolvedValue({ ...record, values: { f_1: 'opt_2', f_2: '更換軸承' }, rowVersion: 'rv3' });
    const w = mountDialog();
    await flushPromises();
    w.findComponent(DynamicForm).vm.$emit('rowVersion', 'rv2');
    await resolutionInput(w).setValue('更換軸承');
    await submit(w);
    expect(update).toHaveBeenCalledTimes(1);
    expect(update.mock.calls[0]![2]).toBe('rv2');
  });

  it('存檔回 200 但狀態沒變（後端略過不可寫的輸入）當成沒移成，讓看板重新整理', async () => {
    vi.spyOn(dynamicApi, 'updateRecord').mockResolvedValue({ ...record, values: { f_1: 'opt_1', f_2: '更換軸承' }, rowVersion: 'rv2' });
    const w = mountDialog();
    const notify = vi.spyOn(w.vm.$q, 'notify').mockImplementation(() => () => {});
    await flushPromises();
    await resolutionInput(w).setValue('更換軸承');
    await submit(w);
    expect(w.emitted('saved')).toBeFalsy();
    expect(w.emitted('stale')).toBeTruthy();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: zhTW.recordBoard.moveIgnored }));
  });
});
