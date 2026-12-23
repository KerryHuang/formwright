import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { FieldConfig, FieldType, SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import DetailGrid from './DetailGrid.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getAvailabilityHints: vi.fn().mockResolvedValue([]), getAvailable: vi.fn() } }));

const field = (id: number, type: FieldType, label: string, config: Partial<FieldConfig> = {}): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, ...config },
});
const fields = [
  field(1, 'autonumber', '項次'), field(2, 'text', '品名'), field(3, 'decimal', '數量'),
  field(4, 'decimal', '已出貨量', { readOnly: true }), field(5, 'formula', '金額'),
];
const detail: SchemaDetail = { moduleKey: 'line', name: { 'zh-TW': '明細' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_2', fields, rules: [] };

async function mountGrid(width: number, extra: Record<string, unknown> = {}, row: Record<string, unknown> = {}) {
  vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockReturnValue(width);
  const w = mount(DetailGrid, {
    props: { detail, modelValue: [{ uid: 'u1', values: { f_2: '螺絲' }, deleted: false, ...row }], readonly: false, errors: new Map(), ...extra },
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar }], createPinia(), createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient() }]],
    },
  });
  await flushPromises();
  return w;
}
const heads = (w: Awaited<ReturnType<typeof mountGrid>>) => w.findAll('thead th').map((th) => th.text()).filter(Boolean);

describe('DetailGrid 放不下時收起唯讀欄（#278）', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { vi.restoreAllMocks(); vi.unstubAllGlobals(); document.body.innerHTML = ''; });

  it('放得下全部顯示；放不下只留輸入欄', async () => {
    expect(heads(await mountGrid(1100))).toEqual(['項次', '品名', '數量', '已出貨量', '金額']);
    expect(heads(await mountGrid(400))).toEqual(['品名', '數量']);
  });

  it('收起的欄有伺服器錯誤：展開並看得到訊息', async () => {
    const w = await mountGrid(400, { errors: new Map([['u1', { f_4: '超過訂單數量' }]]) });
    const row = w.find('[data-testid="row-detail"]');
    expect(row.isVisible()).toBe(true);
    expect(row.text()).toContain('超過訂單數量');
  });

  it('有效期標籤的明細，操作欄算寬一點', async () => {
    expect(heads(await mountGrid(560))).toHaveLength(5);
    expect(heads(await mountGrid(560, {}, { dueState: 'expired' }))).toEqual(['品名', '數量']);
  });

  it('記帳後開放手動登記的履約欄位留在表格', async () => {
    expect(heads(await mountGrid(520, { manualOnly: true }, { manualTraceFields: ['f_4'] }))).toEqual(['品名', '數量', '已出貨量']);
  });
});
