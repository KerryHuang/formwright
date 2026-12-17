import { flushPromises, mount } from '@vue/test-utils';
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DefaultChainLink, DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicForm from './DynamicForm.vue';

// s3c5 走查：表頭帶值鏈（例：收款單的幣別跟著收款帳戶）選了參照就在畫面預覽帶入，不必先存檔。
const ref = (id: number, label: string, config: Partial<SchemaField['config']> = {}): SchemaField => ({
  id, key: `f_${id}`, type: 'reference', label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, refTarget: { kind: 'module', key: 'bank' }, ...config },
  reference: { kind: 'module', key: 'bank', name: {}, lightUrl: '/modules/bank/records/light' },
});
const schemaOf = (chain: DefaultChainLink[]): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '基本' }, collapsed: false, columns: 2, fields: [ref(1, '收款帳戶'), ref(2, '幣別', { readOnly: true, defaultChain: chain })] }],
});
const bank = (id: number, currency: number): DynamicRecord => ({
  id, moduleKey: 'bank', title: '', values: { f_50: currency }, ownerUserId: 'admin', createdUserId: 'admin', createdTime: '',
  modifiedUserId: 'admin', modifiedTime: '', rowVersion: 'rv', references: {}, hostKey: null,
});

function mountForm(schema: ModuleSchema, initial: Record<string, unknown>) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema, mode: 'create', initial },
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

  it('選了收款帳戶就帶入它的幣別', async () => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50 }]), { f_1: 9 });
    await flushPromises();
    expect(get).toHaveBeenCalledWith(9);
    expect((await submitted(w)).f_2).toBe(3);
  });

  it('查表的鏈不在畫面試算，交給伺服器', async () => {
    const get = vi.spyOn(dynamicApi, 'getRecord').mockImplementation(async (id: number) => bank(id, 3));
    const w = mountForm(schemaOf([{ refFieldId: 1, parent: false, fieldId: 50, lookup: { moduleId: 7, match: [] } }]), { f_1: 9 });
    await flushPromises();
    expect(get).not.toHaveBeenCalled();
    expect((await submitted(w)).f_2 ?? null).toBeNull();
  });
});
