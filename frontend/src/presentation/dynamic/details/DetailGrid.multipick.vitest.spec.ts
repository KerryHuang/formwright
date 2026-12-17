import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { linePickMatchProps } from 'src/presentation/dynamic/field-type-registry';
import type { DetailRowState } from './detail-rows';
import DetailGrid from './DetailGrid.vue';
import LineMultiPickDialog from './LineMultiPickDialog.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecord: vi.fn(), lineOptions: vi.fn(), previewRow: vi.fn() } }));
const api = vi.mocked(dynamicApi);

/** s3c3 K-07：明細的多選挑選器（通用元件）。 */
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const src: SchemaField = {
  id: 1, key: 'f_1', type: 'reference', label: { 'zh-TW': '原出貨明細' }, options: [],
  config: { ...base, refTarget: { kind: 'module', key: 'shipment-line' } },
  reference: {
    kind: 'module', key: 'shipment-line', name: { 'zh-TW': '出貨明細' }, lightUrl: '/modules/shipment-line/records/light',
    pickUrl: '/fields/1/line-options', linePick: true,
    pick: { multiple: true, match: [{ field: 'f_8', scope: 'header', label: { 'zh-TW': '客戶' } }] },
  },
};
const qty: SchemaField = { id: 2, key: 'f_2', type: 'decimal', label: { 'zh-TW': '數量' }, options: [], config: base };
const detail: SchemaDetail = {
  moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_2', fields: [src, qty], rules: [],
};
const t = (key: string, args?: Record<string, unknown>) => `${key}:${JSON.stringify(args ?? {})}`;

function mountGrid(rows: DetailRowState[], headerValues: Record<string, unknown>) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(DetailGrid, {
    props: {
      detail, modelValue: rows, readonly: false, errors: new Map(), headerValues,
      'onUpdate:modelValue': (v: DetailRowState[]) => w.setProps({ modelValue: v }),
    },
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  return w;
}
const rowsOf = (w: ReturnType<typeof mountGrid>) => w.props('modelValue') as DetailRowState[];

describe('line pick match', () => {
  it('sends the header value as match and blocks until it is set', () => {
    expect(linePickMatchProps(src, {}, { f_8: 7 }, 'zh-TW', t)).toEqual({ lightUrl: '/fields/1/line-options?match.f_8=7' });
    expect(linePickMatchProps(src, {}, {}, 'zh-TW', t).blocked).toContain('dynamic.reference.chooseParent');
    expect(linePickMatchProps(qty, {}, {}, 'zh-TW', t)).toEqual({});
  });
});

describe('DetailGrid multi pick', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.previewRow.mockResolvedValue({ patch: {}, scales: {}, references: {} });
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('adds one row per picked line with the defaults, skipping lines already in the grid', async () => {
    api.lineOptions.mockResolvedValue({
      total: 3, columns: [{ key: 'f_31', label: { 'zh-TW': '數量' } }],
      items: [
        { id: '11', label: 'S1 #1', headerId: '1', fields: { f_31: '3' }, defaults: { f_2: 3 } },
        { id: '12', label: 'S1 #2', headerId: '1', fields: { f_31: '4' }, defaults: { f_2: 4 } },
        { id: '13', label: 'S2 #1', headerId: '2', fields: { f_31: '5' }, defaults: { f_2: 5 } },
      ],
    });
    const w = mountGrid([{ uid: 'u0', values: { f_1: 13, f_2: 1 }, deleted: false }], { f_8: 7 });
    await w.get('[data-testid="line-pick-open-f_1"]').trigger('click');
    await flushPromises();
    expect(api.lineOptions).toHaveBeenCalledWith('/fields/1/line-options?match.f_8=7', expect.objectContaining({ page: 1 }));
    const dialog = w.findComponent(LineMultiPickDialog);
    expect(dialog.props('excluded')).toEqual(['13']);
    dialog.vm.$emit('pick', [
      { id: '11', label: 'S1 #1', headerId: '1', fields: {}, defaults: { f_2: 3 } },
      { id: '12', label: 'S1 #2', headerId: '1', fields: {}, defaults: { f_2: 4 } },
    ]);
    await flushPromises();
    const rows = rowsOf(w);
    expect(rows).toHaveLength(3);
    expect(rows.slice(1).map((r) => r.values)).toEqual([{ f_1: 11, f_2: 3 }, { f_1: 12, f_2: 4 }]);
  });

  it('試算回來的推得欄位（例：挑到的發票幣別）寫進新列，畫面的驗證才拿得到（s3c5 走查必修 B）', async () => {
    api.lineOptions.mockResolvedValue({ total: 1, columns: [], items: [{ id: '11', label: 'S1 #1', headerId: '1', fields: {}, defaults: {} }] });
    api.previewRow.mockResolvedValue({ patch: { f_2: 9 }, scales: {}, references: {} });
    const w = mountGrid([], { f_8: 7 });
    await w.get('[data-testid="line-pick-open-f_1"]').trigger('click');
    await flushPromises();
    w.findComponent(LineMultiPickDialog).vm.$emit('pick', [{ id: '11', label: 'S1 #1', headerId: '1', fields: {}, defaults: {} }]);
    await flushPromises();
    await vi.waitFor(() => expect(api.previewRow).toHaveBeenCalled());   // 試算有防抖
    await flushPromises();
    expect(api.previewRow).toHaveBeenCalledWith('line', expect.objectContaining({ values: expect.objectContaining({ f_1: 11 }), headerValues: { f_8: 7 } }));
    expect(rowsOf(w)[0]!.values).toEqual({ f_1: 11, f_2: 9 });
  });

  it('does not open the picker before the header value is chosen', async () => {
    const w = mountGrid([], {});
    await w.get('[data-testid="line-pick-open-f_1"]').trigger('click');
    await flushPromises();
    expect(api.lineOptions).not.toHaveBeenCalled();
  });

  it('shows no picker button when the grid is read-only', () => {
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(DetailGrid, {
      props: { detail, modelValue: [], readonly: true, errors: new Map(), headerValues: { f_8: 7 } },
      global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    expect(w.find('[data-testid="line-pick-open-f_1"]').exists()).toBe(false);
  });
});
