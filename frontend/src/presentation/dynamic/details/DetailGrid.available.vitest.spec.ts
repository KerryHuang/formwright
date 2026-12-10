import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { AvailableAmount } from 'src/domain/dynamic/availability';
import type { SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DetailGrid from './DetailGrid.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getAvailabilityHints: vi.fn(), getAvailable: vi.fn() } }));
const api = vi.mocked(dynamicApi);

// f_1 品項（列）、f_9 倉庫（表頭）
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const ref = (id: number, label: string): SchemaField => ({
  id, key: `f_${id}`, type: 'reference', label: { 'zh-TW': label }, options: [], config: base,
  reference: { kind: 'module', key: `m${id}`, name: { 'zh-TW': label }, lightUrl: `/modules/m${id}/light` },
});
const detail: SchemaDetail = { moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 5, parentFieldKey: 'f_5', titleFieldKey: 'f_1', fields: [ref(1, '品項')], rules: [] };

const top: AvailableAmount = { available: 8, onHand: 8, allocated: 0, unit: '個' };
const row = (values: Record<string, unknown>) => [{ uid: 'u1', values, deleted: false }];

async function mountGrid(shown: SchemaDetail, values: Record<string, unknown>, headerValues: Record<string, unknown>) {
  const w = mount(DetailGrid, {
    props: { detail: shown, modelValue: row(values), readonly: false, errors: new Map(), headerValues, headerFields: [ref(9, '倉庫')] },
    global: {
      plugins: [[quasar.Quasar, { components: quasar }], createPinia(), createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient() }]],
    },
  });
  await settle();
  return w;
}
const settle = async () => { await flushPromises(); await flushPromises(); };
const textOf = (w: Awaited<ReturnType<typeof mountGrid>>) => w.find('[data-testid="available-hint-f_1"]').text();

async function hintText(deep: AvailableAmount | Error, headerValues: Record<string, unknown> = { f_9: 20 }) {
  api.getAvailable.mockImplementation((_key, dims) => {
    if (dims.length === 1) return Promise.resolve(top);
    return deep instanceof Error ? Promise.reject(deep) : Promise.resolve(deep);
  });
  return textOf(await mountGrid(detail, { f_1: 7 }, headerValues));
}
const amount = (title: string | null): AvailableAmount => ({ available: 3, onHand: 3, allocated: 0, unit: '個', dims: [{ id: 7, title: '螺絲' }, { id: 20, title }] });

describe('DetailGrid 可用量提示（#251）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getAvailabilityHints.mockResolvedValue([{ allocationModuleKey: 'hold', dims: [{ side: 'line', fieldKey: 'f_1' }, { side: 'header', fieldKey: 'f_9' }] }]);
  });

  it('deeperDimension_ShowsRecordTitle_NotFieldLabel', async () => {
    expect(await hintText(amount('台中倉'))).toBe('可用 8 個（台中倉 3）');
  });

  it('titleNotReadable_ShowsNoAccess_WithoutNestedBrackets', async () => {
    expect(await hintText(amount(null))).toBe('可用 8 個（無權限檢視 3）');
  });

  it('titleEmpty_ShowsRecordId', async () => {
    expect(await hintText(amount(''))).toBe('可用 8 個（#20 3）');
  });

  it('lineDimension_ChangeRecord_NameAndNumberFollow', async () => {
    api.getAvailabilityHints.mockResolvedValue([{ allocationModuleKey: 'hold', dims: [{ side: 'line', fieldKey: 'f_1' }, { side: 'line', fieldKey: 'f_2' }] }]);
    const places: Record<number, [string, number]> = { 20: ['台中倉', 3], 21: ['高雄倉', 5] };
    api.getAvailable.mockImplementation((_key, dims) => {
      if (dims.length === 1) return Promise.resolve(top);
      const [title, available] = places[dims[1]!]!;
      return Promise.resolve({ ...top, available, dims: [{ id: 7, title: '螺絲' }, { id: dims[1]!, title }] });
    });
    const w = await mountGrid({ ...detail, fields: [ref(1, '品項'), ref(2, '倉庫')] }, { f_1: 7, f_2: 20 }, {});
    expect(textOf(w)).toBe('可用 8 個（台中倉 3）');

    await w.setProps({ modelValue: row({ f_1: 7, f_2: 21 }) });
    await settle();
    expect(textOf(w)).toBe('可用 8 個（高雄倉 5）');
  });

  it('firstDimensionOnly_PlainHint', async () => {
    expect(await hintText(amount('台中倉'), {})).toBe('可用 8 個');
  });

  it('deeperQueryForbidden_PlainHint', async () => {
    expect(await hintText(new Error('403'))).toBe('可用 8 個');
  });
});
