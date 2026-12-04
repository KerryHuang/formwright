import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import MoneyNumberInput from 'src/components/framework/MoneyNumberInput.vue';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import type { SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { DetailRowState } from './detail-rows';
import DetailGrid from './DetailGrid.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecord: vi.fn(), previewRow: vi.fn() } }));
const api = vi.mocked(dynamicApi);

// f_1 品項、f_2 單位（上層＝品項，可空）、f_3 數量（位數看單位）、f_4 來源列（追溯，鎖單位）
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const reference = (key: string, extra = {}) => ({ kind: 'module' as const, key, name: { 'zh-TW': key }, lightUrl: `/modules/${key}/light`, ...extra });
const fields: SchemaField[] = [
  { id: 1, key: 'f_1', type: 'reference', label: { 'zh-TW': '品項' }, options: [], config: base, reference: reference('item') },
  {
    id: 2, key: 'f_2', type: 'reference', label: { 'zh-TW': '單位' }, options: [], config: base,
    reference: reference('unit', { pickUrl: '/modules/unit/light?sourceField=f_2', parent: { field: 'f_1', label: { 'zh-TW': '品項' } }, parentOptional: true }),
  },
  { id: 3, key: 'f_3', type: 'decimal', label: { 'zh-TW': '數量' }, options: [], config: { ...base, scale: 3, scaleFrom: { fieldId: 99, via: [2] } } },
  { id: 4, key: 'f_4', type: 'reference', label: { 'zh-TW': '來源訂單明細' }, options: [], config: { ...base, readOnly: true, derive: [{ from: 50, to: 2 }] }, reference: reference('order-line') },
];
const detail: SchemaDetail = { moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_1', fields, rules: [] };

function mountGrid(rows: DetailRowState[]) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(DetailGrid, {
    props: { detail, modelValue: rows, readonly: false, errors: new Map(), headerValues: {}, 'onUpdate:modelValue': (v: DetailRowState[]) => w.setProps({ modelValue: v }) },
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  return w;
}
const row = (values: Record<string, unknown>): DetailRowState => ({ uid: 'u1', values, deleted: false });
const rowsOf = (w: ReturnType<typeof mountGrid>) => w.props('modelValue') as DetailRowState[];
const picker = (w: ReturnType<typeof mountGrid>, label: number) => w.findAllComponents(PopupSelect)[label]!;

describe('DetailGrid 單位（s2g1）', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.previewRow.mockResolvedValue({ patch: {}, scales: { f_3: 0 }, references: {} });
  });
  afterEach(() => vi.useRealTimers());

  it('changeItem_ClearsUnit_NotifiesParentCleared', async () => {
    const w = mountGrid([row({ f_1: 7, f_2: 10, f_3: 1, f_4: null })]);
    picker(w, 0).vm.$emit('update:modelValue', 8);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_2).toBeNull();
  });

  it('scaleFromPreview_AppliedToQtyInput', async () => {
    const w = mountGrid([row({ f_1: 7, f_2: 10, f_3: 1, f_4: null })]);
    expect(w.findComponent(MoneyNumberInput).props('scale')).toBe(3);
    picker(w, 1).vm.$emit('update:modelValue', 11);
    await vi.advanceTimersByTimeAsync(300);
    await flushPromises();
    expect(api.previewRow.mock.calls[0]![0]).toBe('line');
    expect(w.findComponent(MoneyNumberInput).props('scale')).toBe(0);
  });

  it('derivedTrace_UnitReadonly_ShowsHint', () => {
    const w = mountGrid([row({ f_1: 7, f_2: 10, f_3: 1, f_4: 55 })]);
    expect(picker(w, 1).props('readonly')).toBe(true);
    expect(w.text()).toContain('由來源訂單明細帶入');
  });

  it('manualRow_UnitEditable', () => {
    const w = mountGrid([row({ f_1: null, f_2: null, f_3: 1, f_4: null })]);
    expect(picker(w, 1).props('readonly')).toBeFalsy();
    expect(picker(w, 1).props('blocked')).toBeFalsy();
  });
});
