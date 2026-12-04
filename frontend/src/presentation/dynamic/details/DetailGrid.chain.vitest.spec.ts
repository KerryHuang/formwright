import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import type { DynamicRecord, SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { buildDetailPayload, type DetailRowState } from './detail-rows';
import { fieldTypeRegistry } from 'src/presentation/dynamic/field-type-registry';
import DetailGrid from './DetailGrid.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecord: vi.fn(), previewRow: vi.fn() } }));
const api = vi.mocked(dynamicApi);

// 明細：品項（參照 f_1）、超交容許 %（f_3，帶值鏈：表頭客戶 f_50 → 客戶的 f_60，再品項 f_1 → 品項的 f_70）
const base = { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false };
const item: SchemaField = {
  id: 1, key: 'f_1', type: 'reference', label: { 'zh-TW': '品項' }, options: [],
  config: { ...base, refTarget: { kind: 'module', key: 'item' } },
  reference: { kind: 'module', key: 'item', name: { 'zh-TW': '品項' }, lightUrl: '/modules/item/light' },
};
const pct = (fallback?: number): SchemaField => ({
  id: 3, key: 'f_3', type: 'percent', label: { 'zh-TW': '超交容許 %' }, options: [],
  config: { ...base, defaultChain: [{ refFieldId: 50, parent: true, fieldId: 60 }, { refFieldId: 1, parent: false, fieldId: 70 }] },
  ...(fallback !== undefined && { toleranceFallbackPercent: fallback }),
});
const detail = (f = pct()): SchemaDetail => ({
  moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_1', fields: [item, f], rules: [],
});
const records: Record<number, DynamicRecord> = {
  100: { id: 100, values: { f_60: null } } as unknown as DynamicRecord,   // 客戶沒設
  101: { id: 101, values: { f_60: 5 } } as unknown as DynamicRecord,      // 客戶 5%
  200: { id: 200, values: { f_70: 10 } } as unknown as DynamicRecord,     // 品項 10%
  201: { id: 201, values: { f_70: 3 } } as unknown as DynamicRecord,      // 品項 3%
};

function mountGrid(rows: DetailRowState[], headerValues: Record<string, unknown>, d = detail(), errors = new Map<string, Record<string, string>>()) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const w = mount(DetailGrid, {
    props: {
      detail: d, modelValue: rows, readonly: false, errors, headerValues,
      'onUpdate:modelValue': (v: DetailRowState[]) => w.setProps({ modelValue: v }),
    },
    global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  return w;
}
const rowsOf = (w: ReturnType<typeof mountGrid>) => w.props('modelValue') as DetailRowState[];

describe('DetailGrid 帶值鏈（s2f §8.1）', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getRecord.mockImplementation(async (id: number) => records[id]!);
  });

  it('newRow_PreviewsChain：新增列先取表頭客戶的比例', async () => {
    const w = mountGrid([], { f_50: 101 });
    await w.find('[data-testid="add-row"]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(5);
  });

  it('客戶沒設時，選品項後改取品項的比例', async () => {
    const w = mountGrid([], { f_50: 100 });
    await w.find('[data-testid="add-row"]').trigger('click');
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBeNull();
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 200);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(10);
  });

  it('使用者手填的比例不被覆蓋', async () => {
    const w = mountGrid([{ uid: 'u1', values: { f_1: null, f_3: 7 }, deleted: false }], { f_50: 100 });
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 200);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(7);
  });

  it('修正輪 1：新列先選品項 A（10%）再選 B（3%）→ 3%（自動帶入的值不算手改）', async () => {
    const w = mountGrid([], { f_50: 100 });
    await w.find('[data-testid="add-row"]').trigger('click');
    await flushPromises();
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 200);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(10);
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 201);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(3);
  });

  it('修正輪 1：自動帶入後手改過，換品項保留手改值', async () => {
    const w = mountGrid([], { f_50: 100 });
    await w.find('[data-testid="add-row"]').trigger('click');
    await flushPromises();
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 200);
    await flushPromises();
    const row = rowsOf(w)[0]!;
    await w.setProps({ modelValue: [{ ...row, values: { ...row.values, f_3: 7 } }] });   // 使用者改成 7
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 201);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(7);
  });

  it('修正輪 2：A 帶 10 → 手改 7 → 換 B 保留 7 → 手改回 10，存檔照送 10（手改即清掉自動來源標記）', async () => {
    const w = mountGrid([], { f_50: 100 });
    await w.find('[data-testid="add-row"]').trigger('click');
    await flushPromises();
    const pctCell = () => w.findComponent(fieldTypeRegistry.percent.component);
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 200);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(10);
    pctCell().vm.$emit('update:modelValue', 7);
    await flushPromises();
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 201);
    await flushPromises();
    expect(rowsOf(w)[0]!.values.f_3).toBe(7);
    pctCell().vm.$emit('update:modelValue', 10);
    await flushPromises();
    expect(buildDetailPayload(rowsOf(w)).items[0]!.values!.f_3).toBe(10);
  });

  it('blankPct_ShowsFallbackHintFromSchema：比例空白時提示退回轉換設定的比例（數字來自 schema）', async () => {
    const w = mountGrid([{ uid: 'u1', id: 1, rowVersion: 'v', values: { f_1: 200, f_3: null }, original: { f_1: 200, f_3: null }, deleted: false }], {}, detail(pct(4)));
    await flushPromises();
    // 窄欄（1366 寬）不折成多行：畫面顯示精簡一行，完整說明放在 title
    expect(w.text()).toContain('依轉換設定 4%');
    expect(w.text()).not.toContain('未設定');
    expect(w.find('.tolerance-fallback input').attributes('title')).toBe('未設定，依轉換設定 4%');
  });

  it('修正輪 3：比例空白但有錯誤時，錯誤完整顯示，不套單行省略與退回說明', async () => {
    const long = '超交容許 % 必須介於 0 到 100 之間，最多兩位小數，請重新輸入這一列的比例';
    const w = mountGrid([{ uid: 'u1', id: 1, rowVersion: 'v', values: { f_1: 200, f_3: null }, original: { f_1: 200, f_3: null }, deleted: false }], {},
      detail(pct(4)), new Map([['u1', { f_3: long }]]));
    await flushPromises();
    expect(w.text()).toContain(long);
    expect(w.find('.tolerance-fallback').exists()).toBe(false);
    expect(w.find('input[title]').exists()).toBe(false);
  });

  it('有值時不顯示退回提示', async () => {
    const w = mountGrid([{ uid: 'u1', id: 1, rowVersion: 'v', values: { f_1: 200, f_3: 3 }, original: { f_1: 200, f_3: 3 }, deleted: false }], {}, detail(pct(4)));
    await flushPromises();
    expect(w.text()).not.toContain('依轉換設定');
    expect(w.find('.tolerance-fallback').exists()).toBe(false);
  });

  it('鏈項是查表（lookup）時走伺服器試算，不把欄位寫成空的', async () => {
    const looked: SchemaField = {
      ...pct(),
      config: {
        ...base, required: true,
        defaultChain: [{ refFieldId: 0, parent: false, fieldId: 0, lookup: { moduleId: 8, match: [{ fieldId: 81, eqFieldId: 1, eqParent: false }] } }],
      },
    };
    api.previewRow.mockResolvedValue({ patch: { f_3: 12 }, scales: {}, references: {} });
    const w = mountGrid([{ uid: 'u1', values: { f_1: null, f_3: null }, deleted: false }], {}, detail(looked));
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 200);
    await new Promise((r) => setTimeout(r, 400));
    await flushPromises();
    expect(api.previewRow).toHaveBeenCalled();
    expect(rowsOf(w)[0]!.values.f_3).toBe(12);
    expect(buildDetailPayload(rowsOf(w)).items[0]).toEqual({ values: { f_1: 200 } });
  });

  it('混合鏈（參照取值＋查表備援）只換一般參照也走試算並更新畫面', async () => {
    const mixed: SchemaField = {
      ...pct(),
      config: {
        ...base,
        defaultChain: [
          { refFieldId: 1, parent: false, fieldId: 70 },
          { refFieldId: 0, parent: false, fieldId: 0, lookup: { moduleId: 8, match: [{ fieldId: 81, eqFieldId: 4, eqParent: false }] } },
        ],
      },
    };
    api.previewRow.mockResolvedValue({ patch: { f_3: 3 }, scales: {}, references: {} });
    const w = mountGrid([{ uid: 'u1', values: { f_1: 200, f_3: null }, deleted: false }], {}, detail(mixed));
    w.findComponent(PopupSelect).vm.$emit('update:modelValue', 201);
    await new Promise((r) => setTimeout(r, 400));
    await flushPromises();
    expect(api.previewRow).toHaveBeenCalled();
    expect(rowsOf(w)[0]!.values.f_3).toBe(3);
  });
});
