import { flushPromises, mount } from '@vue/test-utils';
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DefaultChainLink, DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicField from './DynamicField.vue';
import DynamicForm from './DynamicForm.vue';

// s3c5 走查：表頭帶值鏈（例：收款單的幣別跟著收款帳戶）選了參照就在畫面預覽帶入，不必先存檔。
const ref = (id: number, label: string, config: Partial<SchemaField['config']> = {}): SchemaField => ({
  id, key: `f_${id}`, type: 'reference', label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, refTarget: { kind: 'module', key: 'bank' }, ...config },
  reference: { kind: 'module', key: 'bank', name: {}, lightUrl: '/modules/bank/records/light' },
});
const schemaOf = (chain: DefaultChainLink[], target: Partial<SchemaField['config']> = { readOnly: true }): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '基本' }, collapsed: false, columns: 2, fields: [ref(1, '收款帳戶'), ref(2, '幣別', { ...target, defaultChain: chain })] }],
});
const bank = (id: number, currency: number): DynamicRecord => ({
  id, moduleKey: 'bank', title: '', values: { f_50: currency }, ownerUserId: 'admin', createdUserId: 'admin', createdTime: '',
  modifiedUserId: 'admin', modifiedTime: '', rowVersion: 'rv', references: { f_50: { key: String(currency), title: `幣別${currency}`, state: 'ok' } }, hostKey: null,
});
const stored = (values: Record<string, unknown>): DynamicRecord => ({ ...bank(5, 0), moduleKey: 'm', values, references: {} });

function mountForm(schema: ModuleSchema, initial: Record<string, unknown>, mode: 'create' | 'edit' = 'create', record?: DynamicRecord) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema, mode, initial, record },
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
}

async function submitted(w: ReturnType<typeof mountForm>) {
  await w.find('form').trigger('submit');
  await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
  return w.emitted('submit')![0]![0] as Record<string, unknown>;
}

describe('DynamicForm 表頭帶值鏈預覽', () => {
  afterEach(() => vi.restoreAllMocks());

  it('選了收款帳戶就帶入它的幣別，顯示標題；自動值存檔時不送，交後端求值（複審必修 4）', async () => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50 }]), { f_1: 9 });
    await flushPromises();
    expect(get).toHaveBeenCalledWith(9);
    const currency = w.findAllComponents(DynamicField).find((c) => c.props('field').key === 'f_2')!;
    expect(currency.props('reference')).toMatchObject({ key: '3', title: '幣別3' });
    const sent = await submitted(w);
    expect(sent.f_1).toBe(9);
    expect('f_2' in sent).toBe(false);
  });

  it('使用者改過帶入值才送', async () => {
    vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50 }], { readOnly: false }), { f_1: 9 });
    await flushPromises();
    (w.vm as unknown as { $: { setupState: { setFieldValue: (k: string, v: unknown) => void } } }).$.setupState.setFieldValue('f_2', 4);
    await flushPromises();
    expect((await submitted(w)).f_2).toBe(4);
  });

  it('編輯時 onCreateOnly 的鏈不預覽', async () => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50, onCreateOnly: true }]), {}, 'edit', stored({ f_1: 9, f_2: 7 }));
    await flushPromises();
    (w.vm as unknown as { $: { setupState: { setFieldValue: (k: string, v: unknown) => void } } }).$.setupState.setFieldValue('f_1', 8);
    await flushPromises();
    expect(get).not.toHaveBeenCalled();
  });

  it('重新載入記錄後不沿用上一筆的自動值：之後手改成同一個值照樣送出', async () => {
    vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50 }], { readOnly: false }), {}, 'edit', stored({ f_1: 9, f_2: 7 }));
    const set = (k: string, v: unknown) => (w.vm as unknown as { $: { setupState: { setFieldValue: (k: string, v: unknown) => void } } }).$.setupState.setFieldValue(k, v);
    await flushPromises();
    set('f_1', 8);
    await flushPromises();
    await w.setProps({ record: stored({ f_1: 8, f_2: 5 }) });
    await flushPromises();
    set('f_2', 3);
    await flushPromises();
    expect((await submitted(w)).f_2).toBe(3);
  });

  it('伺服器求值的必填鏈欄位留空也能送出（走查：匯率由匯率表帶）', async () => {
    vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50, lookup: { moduleId: 7, match: [] } }], { required: true }), { f_1: 9 });
    await flushPromises();
    expect((await submitted(w)).f_2 ?? null).toBeNull();
  });

  it('鏈欄位留空時不在畫面套以它為條件的驗證規則（走查 r3：收款匯率要大於 0）', async () => {
    vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const schema = schemaOf([{ refFieldId: 1, parent: false, fieldId: 50, lookup: { moduleId: 7, match: [] } }]);
    schema.rules = [{ kind: 'validation', condition: { field: 2, op: 'isNotEmpty' }, targets: ['field:2'], options: [], message: { 'zh-TW': '要有值' } }];
    const w = mountForm(schema, { f_1: 9 });
    await flushPromises();
    expect((await submitted(w)).f_2 ?? null).toBeNull();
  });

  it('查表的鏈不在畫面試算，交給伺服器', async () => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50, lookup: { moduleId: 7, match: [] } }]), { f_1: 9 });
    await flushPromises();
    expect(get).not.toHaveBeenCalled();
    expect((await submitted(w)).f_2 ?? null).toBeNull();
  });
});
