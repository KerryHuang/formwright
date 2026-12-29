import { flushPromises, mount } from '@vue/test-utils';
import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { DetailRowPayload, DynamicRecord, ModuleSchema, SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import SubLineDrawer from 'src/presentation/dynamic/details/SubLineDrawer.vue';
import type { DetailRowState } from 'src/presentation/dynamic/details/detail-rows';
import { dynamicApi } from 'src/services/api/dynamic-api';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DynamicForm from './DynamicForm.vue';

// s2g5 C-05：表單開子表抽屜、改分配後隨表頭一起送；伺服器的巢狀錯誤對回抽屜；表頭唯讀時抽屜唯讀。全部虛構。
const field = (id: number, type: SchemaField['type'], label: string): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
});
const sub: SchemaDetail = {
  moduleKey: 'alloc', name: { 'zh-TW': '分配' }, parentFieldId: 21, parentFieldKey: 'f_21', titleFieldKey: null, rules: [],
  fields: [field(21, 'reference', '明細'), field(22, 'text', '代號'), field(23, 'decimal', '數量')],
  allocation: { sumFieldKey: 'f_14', qtyFieldKey: 'f_23', needFieldKey: 'f_13' },
};
const line: SchemaDetail = {
  moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 11, parentFieldKey: 'f_11', titleFieldKey: null, rules: [],
  fields: [field(11, 'reference', '單據'), field(13, 'decimal', '數量'), field(14, 'rollup', '已分配')], details: [sub],
};
const schema = (extra: Partial<ModuleSchema> = {}): ModuleSchema => ({
  key: 'doc', programCode: 'DYN_DOC', name: { 'zh-TW': '單據' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '基本' }, collapsed: false, columns: 1, fields: [field(1, 'text', '單號')] }], details: [line], ...extra,
});
const rec = (id: number, values: Record<string, unknown>, extra: Partial<DynamicRecord> = {}): DynamicRecord => ({
  id, moduleKey: 'm', title: '', values, references: {}, hostKey: null, ownerUserId: 'u', createdUserId: 'u', createdTime: '',
  modifiedUserId: 'u', modifiedTime: '', rowVersion: `v${id}`, ...extra,
});
const record = (extra: Partial<DynamicRecord> = {}) => rec(1, { f_1: 'D-1' }, {
  details: { line: [rec(2, { f_13: 10, f_14: 4 }, { details: { alloc: [rec(5, { f_22: 'A', f_23: 4 })] } })] }, ...extra,
});

function mountForm(props: Record<string, unknown> = {}) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  return mount(DynamicForm, {
    props: { schema: schema(), mode: 'edit', record: record(), ...props },
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
}

describe('DynamicForm 子表', () => {
  beforeEach(() => vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }));
  afterEach(() => { vi.restoreAllMocks(); document.body.innerHTML = ''; });

  it('開抽屜改分配，存檔時明細列帶巢狀 details', async () => {
    const w = mountForm();
    await flushPromises();
    await w.get('[data-testid="open-sub-alloc"]').trigger('click');
    const drawer = w.findComponent(SubLineDrawer);
    expect(drawer.exists()).toBe(true);
    expect(drawer.props('readonly')).toBe(false);
    const rows = drawer.props('row').sub!.alloc as DetailRowState[];
    drawer.vm.$emit('update:rows', [{ ...rows[0]!, values: { ...rows[0]!.values, f_23: 10 } }]);
    await flushPromises();
    expect(w.get('[data-testid="sub-allocated-alloc"]').text()).toContain('已分配 10／10');

    await w.get('form').trigger('submit');
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
    const [, details] = w.emitted('submit')![0] as [unknown, Record<string, DetailRowPayload[]>];
    expect(details.line).toEqual([{ id: 2, rowVersion: 'v2', values: {}, details: { alloc: [{ id: 5, rowVersion: 'v5', values: { f_23: 10 } }] } }]);
  });

  it('伺服器的巢狀錯誤對回抽屜的那一列，明細列提示子表有錯', async () => {
    const w = mountForm();
    await flushPromises();
    await w.get('[data-testid="open-sub-alloc"]').trigger('click');
    const drawer = () => w.findComponent(SubLineDrawer);
    const rows = drawer().props('row').sub!.alloc as DetailRowState[];
    drawer().vm.$emit('update:rows', [{ ...rows[0]!, values: { ...rows[0]!.values, f_23: 0 } }]);
    await flushPromises();
    await w.get('form').trigger('submit');
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
    await w.setProps({ detailErrors: { 'details.line[0].details.alloc[0].f_23': ['數量必須大於 0'] } });
    await flushPromises();
    expect(drawer().props('errors').get(rows[0]!.uid)).toEqual({ f_23: '數量必須大於 0' });
    expect(w.find('[data-testid="sub-error"]').exists()).toBe(true);
  });

  it('子表的用戶端驗證照抽屜回報的逐列小數位，不照欄位預設位數', async () => {
    const qty0 = { ...field(23, 'decimal', '數量'), config: { ...field(23, 'decimal', '').config, scale: 0 } };
    const sub0: SchemaDetail = { ...sub, fields: [field(21, 'reference', '明細'), field(22, 'text', '代號'), qty0] };
    const w = mountForm({ schema: schema({ details: [{ ...line, details: [sub0] }] }) });
    await flushPromises();
    await w.get('[data-testid="open-sub-alloc"]').trigger('click');
    const drawer = w.findComponent(SubLineDrawer);
    const rows = drawer.props('row').sub!.alloc as DetailRowState[];
    drawer.vm.$emit('update:rows', [{ ...rows[0]!, values: { ...rows[0]!.values, f_23: 1.25 } }]);
    drawer.vm.$emit('scales', new Map([[rows[0]!.uid, { f_23: 2 }]]));
    await flushPromises();
    await w.get('form').trigger('submit');
    await vi.waitFor(() => expect(w.emitted('submit')).toBeTruthy());
  });

  it('VG-90：試算被拒的說明在抽屜關掉再開後還在，下一次試算成功才消失', async () => {
    const preview = vi.spyOn(dynamicApi, 'previewRow').mockRejectedValueOnce({ status: 403, message: '挑選條件看不到' })
      .mockResolvedValue({ patch: {}, scales: {}, references: {} } as never);
    const scaled = { ...field(23, 'decimal', '數量'), config: { ...field(23, 'decimal', '').config, scaleFrom: { fieldId: 22 } } } as unknown as SchemaField;
    const w = mountForm({ schema: schema({ details: [{ ...line, details: [{ ...sub, fields: [field(21, 'reference', '明細'), field(22, 'text', '代號'), scaled] }] }] }) });
    await flushPromises();
    const drawer = () => w.findComponent(SubLineDrawer);
    const toggle = async (open: boolean) => {
      if (open) await w.get('[data-testid="open-sub-alloc"]').trigger('click');
      else drawer().vm.$emit('update:modelValue', false);
      await flushPromises();
    };
    const typeQty = async (v: string) => {
      const cell = [...document.body.querySelectorAll<HTMLInputElement>('[data-testid="sub-line-drawer"] input')].at(-1)!;
      cell.value = v;
      cell.dispatchEvent(new Event('input'));
      await flushPromises();
    };
    await toggle(true);
    await typeQty('5');
    await vi.waitFor(() => expect(document.body.textContent).toContain('挑選條件看不到'));
    await toggle(false);
    expect(drawer().exists()).toBe(false);
    await toggle(true);
    expect(document.body.textContent).toContain('挑選條件看不到');
    await typeQty('6');
    await vi.waitFor(() => expect(preview).toHaveBeenCalledTimes(2));
    await vi.waitFor(() => expect(document.body.textContent).not.toContain('挑選條件看不到'));
    await toggle(false);
    await toggle(true);
    expect(document.body.textContent).not.toContain('挑選條件看不到');
  });

  it('表頭在唯讀狀態時抽屜唯讀', async () => {
    const status = { ...field(2, 'enum', '狀態'), options: [{ value: 'opt_1', label: { 'zh-TW': '草稿' }, active: true }, { value: 'opt_2', label: { 'zh-TW': '已過帳' }, active: true }] };
    const w = mountForm({
      schema: schema({
        blocks: [{ id: 1, label: {}, collapsed: false, columns: 1, fields: [field(1, 'text', '單號'), status as SchemaField] }],
        workflow: { statusFieldKey: 'f_2', initialState: 'opt_1', states: [{ value: 'opt_1', readOnly: false }, { value: 'opt_2', readOnly: true }], transitions: [] },
      }),
      record: record({ values: { f_1: 'D-1', f_2: 'opt_2' } }),
    });
    await flushPromises();
    await w.get('[data-testid="open-sub-alloc"]').trigger('click');
    expect(w.findComponent(SubLineDrawer).props('readonly')).toBe(true);
  });
});
