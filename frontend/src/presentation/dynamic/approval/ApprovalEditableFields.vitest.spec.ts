import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField, SchemaRule } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import ApprovalEditableFields from './ApprovalEditableFields.vue';

const field = (id: number, label: string, required = false): SchemaField => ({
  id, key: `f_${id}`, type: 'text', label: { 'zh-TW': label }, options: [],
  config: { required, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
});
const needWhen = (conditionField: number, message?: string): SchemaRule => ({
  kind: 'required', targets: ['field:2'], options: [], condition: { field: conditionField, op: 'eq', value: 'big' },
  ...(message && { message: { 'zh-TW': message } }),
});

function mountFields(rules: SchemaRule[], { required = true, keys = ['f_2'], values = {} as Record<string, unknown> } = {}) {
  const schema: ModuleSchema = {
    key: 'po', programCode: 'DYN_PO', name: { 'zh-TW': '採購單' }, titleFieldKey: 'f_1', version: 1, rules,
    permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
    blocks: [{
      id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2,
      fields: [field(1, '類別'), field(2, '核定原因', required), field(3, '級距'), { ...field(4, '總額'), type: 'formula' }],
    }],
  };
  const record = { id: 9, values: { f_1: 'big', f_2: 'old', f_3: 'small', ...values }, references: {} } as unknown as DynamicRecord;
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(ApprovalEditableFields, {
    props: { keys, schema, record },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
}
type W = ReturnType<typeof mountFields>;
const settle = async () => { await flushPromises(); await new Promise((r) => setTimeout(r, 20)); await flushPromises(); };
const type = async (w: W, index: number, v: string) => { await w.findAll('input')[index]!.setValue(v); await settle(); };
const collect = async (w: W) => {
  const out = await (w.vm as unknown as { collect(): Promise<Record<string, unknown> | null> }).collect();
  await settle();
  return out;
};

describe('ApprovalEditableFields 必填規則訊息（#181 D-05、D-07）', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('欄位本身必填、條件看不可改欄位的規則成立時，擋下並顯示規則訊息', async () => {
    const w = mountFields([needWhen(1, '大額要寫原因')]);
    await type(w, 0, '');
    expect(await collect(w)).toBeNull();
    expect(w.text()).toContain('大額要寫原因');
    expect(w.text()).not.toContain('此欄位必填');
  });

  it('規則不成立時是通用句', async () => {
    const w = mountFields([needWhen(1, '大額要寫原因')], { values: { f_1: 'small' } });
    await type(w, 0, '');
    expect(await collect(w)).toBeNull();
    expect(w.text()).toContain('此欄位必填');
    expect(w.text()).not.toContain('大額要寫原因');
  });

  it('條件看可改欄位時跟著輸入值走', async () => {
    const w = mountFields([needWhen(3, '大額要寫原因')], { keys: ['f_2', 'f_3'] });
    await type(w, 0, '');
    expect(await collect(w)).toBeNull();
    expect(w.text()).toContain('此欄位必填');
    await type(w, 1, 'big');
    expect(await collect(w)).toBeNull();
    expect(w.text()).toContain('大額要寫原因');
  });

  const overTotal = (message?: string): SchemaRule => ({
    kind: 'required', targets: ['field:2'], options: [], condition: { field: 4, op: 'gt', value: 100 },
    ...(message && { message: { 'zh-TW': message } }),
  });

  it('帶訊息的必填規則條件看計算欄位時，前端不用通用句搶先擋，交後端回規則訊息', async () => {
    const w = mountFields([overTotal('總額超過 100 要寫原因')], { values: { f_4: 200 } });
    await type(w, 0, '');
    expect(await collect(w)).toEqual({ f_2: null });
    expect(w.text()).not.toContain('此欄位必填');
    await w.setProps({ errors: { f_2: '總額超過 100 要寫原因' } });
    await settle();
    expect(w.text()).toContain('總額超過 100 要寫原因');
  });

  it('條件看計算欄位但沒有訊息的規則，欄位本身必填照舊在前端擋', async () => {
    const w = mountFields([overTotal()], { values: { f_4: 200 } });
    await type(w, 0, '');
    expect(await collect(w)).toBeNull();
    expect(w.text()).toContain('此欄位必填');
  });

  it('只靠規則必填的欄位照常送出，由後端裁定', async () => {
    const w = mountFields([needWhen(1, '大額要寫原因')], { required: false });
    await type(w, 0, '');
    expect(await collect(w)).toEqual({ f_2: null });
  });
});
