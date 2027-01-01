import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { DynamicRecord, I18nText, SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import { SIDEBAR_WIDTH } from 'src/domain/theme/theme-model';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { readonlyMinWidthOf } from './detail-columns';
import DetailTables from './DetailTables.vue';

const field = (id: number, type: SchemaField['type'], label: string, extra: Partial<SchemaField> = {}): SchemaField => ({
  id, key: `f_${id}`, type, label: { 'zh-TW': label }, options: [],
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false }, ...extra,
});
const product = field(3, 'reference', '產品', { reference: { kind: 'module', key: 'product', name: { 'zh-TW': '產品' }, lightUrl: '' } });
const detail = (name: string, key = 'line'): SchemaDetail => ({
  moduleKey: key, name: { 'zh-TW': name }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_1',
  fields: [field(9, 'reference', '表頭'), field(1, 'text', '品名'), field(2, 'decimal', '數量', { config: { ...field(2, 'decimal', '').config, scale: 2 } }), product],
  rules: [],
});
const row = (id: number, values: Record<string, unknown>, references: DynamicRecord['references'] = {}): DynamicRecord => ({
  id, moduleKey: 'line', title: '', values, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'v', references, hostKey: null,
});

async function mountTables(details: SchemaDetail[], rows: Record<string, DynamicRecord[]>) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
  await router.push('/');
  return mount(DetailTables, {
    props: { details, rows },
    global: { plugins: [[quasar.Quasar, { components: quasar }], router, i18n] },
  });
}

describe('DetailTables', () => {
  beforeEach(() => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('renders one table per schema.details with record.details rows', async () => {
    const w = await mountTables([detail('訂單明細'), detail('出貨明細', 'ship')], {
      line: [row(1, { f_1: '螺絲' }), row(2, { f_1: '螺帽' })],
      ship: [row(3, { f_1: '箱' })],
    });
    expect(w.findAll('table')).toHaveLength(2);
    expect(w.text()).toContain('訂單明細');
    expect(w.text()).toContain('出貨明細');
    expect(w.findAll('table')[0]!.findAll('th').map((th) => th.text()).filter(Boolean)).toEqual(['品名', '數量', '產品']);
    expect(w.findAll('table')[0]!.findAll('tbody tr')).toHaveLength(2);
    expect(w.find('[data-testid="add-row"]').exists()).toBe(false);
  });

  it('明細的單號用等寬字（.code），其他欄不用（#138）', async () => {
    const d = detail('訂單明細');
    d.fields = [d.fields[0]!, field(1, 'autonumber', '序號'), d.fields[2]!];
    const w = await mountTables([d], { line: [row(1, { f_1: 'L-01', f_2: 3 })] });
    expect(w.findAll('.code').map((e) => e.text())).toEqual(['L-01']);
  });

  it('cells formatted by registry, references by referenceView', async () => {
    const w = await mountTables([detail('訂單明細')], {
      line: [
        row(1, { f_1: '螺絲', f_2: 3 }, { f_3: { state: 'ok', key: '7', title: '大螺絲' } } as never),
        row(2, { f_1: '壞', f_2: 1 }, { f_3: { state: 'missing', key: '8' } } as never),
      ],
    });
    const cells = w.findAll('tbody tr')[0]!.findAll('td').map((td) => td.text());
    expect(cells[0]).toBe('螺絲');
    expect(cells[1]).toBe('3');
    expect(cells[2]).toBe('大螺絲');
    expect(w.find('tbody tr a').attributes('href')).toBe('/dynamic/product/7');
    expect(w.findAll('tbody tr')[1]!.text()).toContain(zhTW.dynamic.reference.missing);
  });

  it('empty shows noData', async () => {
    const w = await mountTables([detail('訂單明細')], {});
    expect(w.findAll('tbody tr')).toHaveLength(1);
    expect(w.text()).toContain(zhTW.dynamic.noData);
  });

  it('AC-06: phone width shows every row as an expanded card with labels and values', async () => {
    const resize = async (width: number) => {
      window.innerWidth = width;
      window.dispatchEvent(new Event('resize'));
      await new Promise((r) => setTimeout(r, 150));
      await flushPromises();
    };
    const w = await mountTables([detail('訂單明細')], {
      line: [row(1, { f_1: '螺絲', f_2: 3 }, { f_3: { state: 'ok', key: '7', title: '大螺絲' } } as never), row(2, { f_1: '螺帽' })],
    });
    await resize(390);
    try {
      expect(w.find('table').exists()).toBe(false);
      const cards = w.findAll('[data-testid="row-card"]');
      expect(cards).toHaveLength(2);
      for (const text of ['品名', '螺絲', '數量', '3', '大螺絲']) expect(cards[0]!.text()).toContain(text);
      expect(cards[0]!.find('a').attributes('href')).toBe('/dynamic/product/7');
      expect(w.find('[data-testid="row-card-toggle"]').exists()).toBe(false);
      expect(w.find('[data-testid="add-row"]').exists()).toBe(false);
      expect(w.find('[data-testid="delete-row"]').exists()).toBe(false);
    } finally {
      await resize(1366);
    }
  });
});

describe('DetailTables 數字欄', () => {
  it('數字欄的表頭與儲存格靠右', async () => {
    const w = await mountTables([detail('訂單明細')], { line: [row(1, { f_1: '螺絲', f_2: 3 })] });
    expect(w.findAll('thead th').map((th) => th.classes().includes('text-right'))).toEqual([false, true, false]);
    expect(w.findAll('tbody tr:first-child td').map((td) => td.classes().includes('text-right'))).toEqual([false, true, false]);
  });
});

describe('DetailTables 明細追溯（pb1 D-17）', () => {
  it('lineTrace 顯示後端給的文字、不做連結（明細列沒有自己的頁面）', async () => {
    const trace = field(4, 'reference', '來源明細', {
      reference: { kind: 'module', key: 'po-line', name: { 'zh-TW': '採購明細' }, lightUrl: '' },
      config: { ...field(4, 'reference', '').config, readOnly: true, relation: 'lineTrace' },
    });
    const d = detail('進貨明細');
    d.fields = [d.fields[0]!, trace];
    const w = await mountTables([d], {
      line: [
        row(1, {}, { f_4: { state: 'ok', key: '123', title: 'PO-0107 #1 · 六角螺絲' } }),
        row(2, {}, { f_4: { state: 'restricted', key: '124' } }),
      ],
    });
    expect(w.findAll('tbody tr')[0]!.text()).toContain('PO-0107 #1 · 六角螺絲');
    expect(w.findAll('tbody tr')[1]!.text()).toContain(zhTW.dynamic.reference.restricted);
    expect(w.find('a').exists()).toBe(false);
  });
});

describe('DetailTables 網址欄（#161）', () => {
  it('url 儲存格是另開分頁的連結', async () => {
    const d = detail('訂單明細');
    d.fields = [d.fields[0]!, field(1, 'url', '網站')];
    const w = await mountTables([d], { line: [row(1, { f_1: 'https://example.com' })] });
    expect(w.get('tbody a').attributes()).toMatchObject({ href: 'https://example.com', target: '_blank' });
  });
});

describe('DetailTables 金額位數（#532）', () => {
  it('#532 金額照那一列記錄的位數補零，不捨掉多的位數；沒有位數來源的列維持原樣', async () => {
    const d = detail('訂單明細');
    d.fields = [d.fields[0]!, field(1, 'text', '品名'), field(2, 'currency', '金額', { config: { ...field(2, 'currency', '').config, scale: 6, scaleFrom: { fieldId: 7 } } })];
    const w = await mountTables([d], { line: [
      { ...row(1, { f_2: 1000 }), amountScales: { f_2: 0 } },
      { ...row(2, { f_2: 1234.5 }), amountScales: { f_2: 2 } },
      { ...row(3, { f_2: 1234.567 }), amountScales: { f_2: 2 } },
      row(4, { f_2: 1234.5 }),
    ] });
    expect(w.findAll('tbody tr td:nth-child(2)').map((td) => td.text())).toEqual(['1,000', '1,234.50', '1,234.567', '1,234.5']);
  });
});

describe('DetailTables 欄位多的結果明細（s4p4，四寬）', () => {
  // Quasar 的 screen 以 debounce 更新，換寬度後等它套用
  async function at(width: number, primaryKeys?: string[]) {
    window.innerWidth = width;
    window.dispatchEvent(new Event('resize'));
    const w = await mountTables([detail('結果明細')], { line: [row(1, { f_1: '螺絲', f_2: 5 })] });
    await w.setProps({ primaryKeys });
    await new Promise((r) => setTimeout(r, 150));
    return w;
  }
  const shown = (el: { element: Element }) => (el.element as HTMLElement).style.display !== 'none';
  afterEach(() => { window.innerWidth = 1366; window.dispatchEvent(new Event('resize')); });

  it('平板：表格只留主要欄，其餘在展開區', async () => {
    const w = await at(820, ['f_1']);
    expect(w.findAll('th').map((th) => th.text()).filter(Boolean)).toEqual(['品名']);
    expect(shown(w.get('[data-testid="row-detail"]'))).toBe(false);
    await w.get('[data-testid="row-detail-toggle"]').trigger('click');
    expect(shown(w.get('[data-testid="row-detail"]'))).toBe(true);
    expect(w.get('[data-testid="row-detail"]').text()).toContain('數量');
  });

  it('手機：卡片只列主要欄，按「更多欄位」才展開其餘', async () => {
    const w = await at(390, ['f_1']);
    const card = w.get('[data-testid="row-card"]');
    expect(card.text()).toContain('品名');
    expect(shown(w.get('[data-testid="row-detail"]'))).toBe(false);
    const toggle = w.get('[data-testid="row-detail-toggle"]');
    expect(toggle.text()).toContain(zhTW.dynamic.details.more);
    await toggle.trigger('click');
    expect(shown(w.get('[data-testid="row-detail"]'))).toBe(true);
    expect(toggle.text()).toContain(zhTW.dynamic.details.less);
  });

  it('一般明細不受影響：手機卡片全部列出、沒有展開鈕', async () => {
    const w = await at(390);
    expect(w.get('[data-testid="row-card"]').text()).toContain('數量');
    expect(w.find('[data-testid="row-detail-toggle"]').exists()).toBe(false);
  });
});

describe.each([
  { name: '內建採購的補貨結果（s4p4）', app: 'purchase', line: 'reorder-line', primary: ['品項', '建議數量', '處理結果'], full: [1366, 1920], compact: [820] },
  { name: '內建生產的 MRP 結果（s4p5，T-P39）', app: 'production', line: 'mrp-line', primary: ['品項', '淨需求', '建議數量', '建議單位', '需求日', '處理結果'], full: [1920], compact: [820, 1366] },
])('DetailTables $name，四寬', ({ app, line, primary, full, compact }) => {
  interface PackField { code: string; type: SchemaField['type']; label: I18nText }
  const pack = JSON.parse(readFileSync(resolve(process.cwd(), `../backend/apps/${app}.app.json`), 'utf8')) as {
    modules: { code: string; blocks: { fields: PackField[] }[] }[]; plans: { runLog: { primary?: string[]; columns: Record<string, unknown> } }[];
  };
  const source = pack.modules.find((m) => m.code === line)!.blocks.flatMap((b) => b.fields);
  const fields = source.map((f, i) => field(i + 1, f.type, f.label['zh-TW']!));
  const parent = fields[source.findIndex((f) => f.code === 'run')]!;
  const lines: SchemaDetail = { moduleKey: 'line', name: { 'zh-TW': '結果明細' }, parentFieldId: parent.id, parentFieldKey: parent.key, titleFieldKey: '', fields, rules: [] };
  const labels = fields.filter((f) => f !== parent).map((f) => f.label['zh-TW']);
  const primaryKeys = fields.filter((f) => primary.includes(f.label['zh-TW']!)).map((f) => f.key);
  /** 內容區寬度：扣掉最寬的側邊選單（窄螢幕收起）、頁面左右留白與捲軸。 */
  const content = (screen: number) => screen - (screen > 1024 ? Math.max(...Object.values(SIDEBAR_WIDTH)) : 0) - (screen < 600 ? 16 : screen < 1440 ? 32 : 48) - 17;

  async function at(screen: number) {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    window.innerWidth = screen;
    window.dispatchEvent(new Event('resize'));
    vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockReturnValue(content(screen));
    const w = await mountTables([lines], { line: [row(1, {})] });
    await w.setProps({ primaryKeys });
    await new Promise((r) => setTimeout(r, 150));
    return w;
  }
  const heads = (w: Awaited<ReturnType<typeof at>>) => w.findAll('thead th').map((th) => th.text()).filter(Boolean);
  afterEach(() => { vi.restoreAllMocks(); window.innerWidth = 1366; window.dispatchEvent(new Event('resize')); });

  it.each(full)('%i：全部欄位都在表格裡，欄寬合計放得進內容區', async (screen) => {
    const w = await at(screen);
    expect(labels.length).toBeGreaterThan(12);
    expect(heads(w)).toEqual(labels);
    expect(w.find('[data-testid="row-detail-toggle"]').exists()).toBe(false);
    const widths = w.findAll('thead th').map((th) => parseInt((th.element as HTMLElement).style.minWidth, 10));
    expect(widths.reduce((a, b) => a + b, 0)).toBeLessThanOrEqual(content(screen));
  });

  it.each(compact.filter((s) => s > 1024))('%i：全欄的欄寬合計放不進內容區，所以精簡（不得橫向捲動優先）', (screen) => {
    const needed = fields.filter((f) => f !== parent).reduce((sum, f) => sum + readonlyMinWidthOf(f), 0);
    expect(needed).toBeGreaterThan(content(screen));
  });

  it('全欄時數字不從中間斷行，文字可以換行', async () => {
    const w = await at(full[0]!);
    const styleOf = (label: string) => (w.findAll('tbody td')[labels.indexOf(label)]!.element as HTMLElement).style;
    expect(styleOf('建議數量').whiteSpace).toBe('nowrap');
    expect(styleOf('處理結果').overflowWrap).toBe('anywhere');
  });

  it('放不下的寬度只留主要欄，其餘在展開區；390：卡片', async () => {
    for (const screen of compact) expect(heads(await at(screen)).sort()).toEqual([...primary].sort());
    const phone = await at(390);
    expect(phone.findAll('[data-testid="row-card"]')).toHaveLength(1);
    expect(phone.find('table').exists()).toBe(false);
  });
});
