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
import { buildDetailPayload, type DetailRowState } from './detail-rows';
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

function mountGrid(rows: DetailRowState[], shown: SchemaDetail = detail) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(DetailGrid, {
    props: { detail: shown, modelValue: rows, readonly: false, errors: new Map(), headerValues: {}, 'onUpdate:modelValue': (v: DetailRowState[]) => w.setProps({ modelValue: v }) },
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

  it('previewDenied_MessageOnThatRow_NoNotify', async () => {
    api.previewRow.mockRejectedValue({ status: 403, message: '挑選條件看不到' });
    const notify = vi.spyOn(quasar.Notify, 'create');
    const w = mountGrid([row({ f_1: 7, f_2: 10, f_3: 1, f_4: null }), { ...row({ f_1: 7, f_2: 10, f_3: 1, f_4: null }), uid: 'u2' }]);
    picker(w, 1).vm.$emit('update:modelValue', 11);
    await vi.advanceTimersByTimeAsync(300);
    await flushPromises();
    expect(w.findAll('[data-testid="row-error"]').map((x) => x.text())).toEqual(['挑選條件看不到']);
    expect(notify).not.toHaveBeenCalled();
  });

  it('configReadOnly_NumberCell_Readonly', () => {
    const ratio: SchemaField = { id: 5, key: 'f_5', type: 'decimal', label: { 'zh-TW': '換算率' }, options: [], config: { ...base, scale: 6, readOnly: true } };
    const w = mountGrid([row({ f_1: 7, f_2: 10, f_3: 1, f_4: null, f_5: 24 })], { ...detail, fields: [...fields, ratio] });
    const input = w.findAllComponents(MoneyNumberInput).at(-1)!;
    expect(input.find('input').attributes('readonly')).toBeDefined();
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

  it('filledPerUnitPrice_NotSentAsManual_ServerConverts', async () => {
    // 選品項帶入的參考單價只是預覽：不能當手打值送出，否則換單位時伺服器不換算
    const priced: SchemaDetail = {
      ...detail,
      fields: [
        { ...fields[0]!, config: { ...base, fill: { mode: 'default', map: [{ from: 90, to: 5 }] } } },
        fields[1]!, fields[2]!,
        { id: 5, key: 'f_5', type: 'currency', label: { 'zh-TW': '單價' }, options: [], config: { ...base, perUnitOfFieldId: 6 } },
      ],
    };
    api.getRecord.mockResolvedValue({ values: { f_90: 480 }, references: {} } as never);
    const w = mountGrid([row({ f_1: null, f_2: null, f_3: 1, f_5: null })], priced);
    picker(w, 0).vm.$emit('update:modelValue', 8);
    await flushPromises();
    await vi.advanceTimersByTimeAsync(300);
    expect(rowsOf(w)[0]!.values.f_5).toBe(480);
    expect(api.previewRow.mock.calls.at(-1)![1].values).not.toHaveProperty('f_5');
    expect((buildDetailPayload(rowsOf(w)).items[0] as { values: object }).values).not.toHaveProperty('f_5');
  });
});
