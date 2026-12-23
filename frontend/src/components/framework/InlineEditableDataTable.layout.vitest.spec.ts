import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { h, nextTick } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import InlineEditableDataTable from './InlineEditableDataTable.vue';

type Row = { id: string };
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
const columns = [
  { name: 'item', label: '品項', minWidth: 200 }, { name: 'qty', label: '數量', minWidth: 100, align: 'right' as const },
  { name: 'shipped', label: '已出貨量', minWidth: 300, secondary: true }, { name: 'amount', label: '金額', minWidth: 300, secondary: true },
];

function mountAt(width: number, extra: Record<string, unknown> = {}) {
  vi.spyOn(HTMLElement.prototype, 'offsetWidth', 'get').mockReturnValue(width);
  return mount(InlineEditableDataTable, {
    props: { columns, rows: [{ id: 'a' }, { id: 'b' }] as Row[], rowKey: (r: unknown) => (r as Row).id, actionsWidth: 60, ...extra },
    slots: {
      ...Object.fromEntries(columns.map((c) => [`cell-${c.name}`, ({ row }: { row: unknown }) => h('span', { class: 'cell' }, `${(row as Row).id}-${c.name}`)])),
      'row-actions': () => h('button', { class: 'act' }, 'x'),
    },
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
  });
}
type W = ReturnType<typeof mountAt>;
const heads = (w: W) => w.findAll('thead th').map((th) => th.text()).filter(Boolean);
const toggles = (w: W) => w.findAll('[data-testid="row-detail-toggle"]');
const shown = (w: W) => w.findAll('[data-testid="row-detail"]').map((r) => r.isVisible());
async function resizeTo(w: W, width: number) {
  w.findComponent(quasar.QResizeObserver).vm.$emit('resize', { width, height: 100 });
  await nextTick();
}

describe('InlineEditableDataTable 放不下時收起唯讀欄（#278）', () => {
  afterEach(async () => {
    vi.restoreAllMocks();
    document.body.innerHTML = '';
    if (window.innerWidth === 1366) return;
    window.innerWidth = 1366;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 150));
  });

  it('放得下：原本的表格，一欄都不收，沒有展開鈕', async () => {
    const w = mountAt(960);
    await nextTick();
    expect(heads(w)).toEqual(['品項', '數量', '已出貨量', '金額']);
    expect(toggles(w)).toHaveLength(0);
  });

  it('放不下：表格只留輸入欄，收起的欄在該列下方展開，可同時展開多列', async () => {
    const w = mountAt(700);
    await nextTick();
    expect(heads(w)).toEqual(['品項', '數量']);
    expect(shown(w)).toEqual([false, false]);
    const [first, second] = toggles(w);
    expect(first!.text()).toContain('#1');
    expect(first!.attributes('aria-label')).toBe('#1 已出貨量 · 金額');
    expect(first!.attributes('aria-expanded')).toBe('false');
    await first!.trigger('click');
    await second!.trigger('click');
    expect(shown(w)).toEqual([true, true]);
    expect(first!.attributes('aria-expanded')).toBe('true');
    const detail = w.findAll('[data-testid="row-detail"]')[0]!;
    expect(detail.attributes('id')).toBe(first!.attributes('aria-controls'));
    expect(detail.text()).toContain('已出貨量');
    expect(detail.findAll('.cell').map((c) => c.text())).toEqual(['a-shipped', 'a-amount']);
    await first!.trigger('click');
    expect(shown(w)).toEqual([false, true]);
  });

  it('收完還是放不下：卡片，所有欄都在', async () => {
    const w = mountAt(400);
    await nextTick();
    expect(w.find('table').exists()).toBe(false);
    expect(w.findAll('[data-testid="row-card"]')).toHaveLength(2);
    expect(w.findAll('.cell')).toHaveLength(8);
  });

  it('收起的欄有錯誤：該列自動展開、不能收合，錯誤消失後維持展開；輸入欄的錯誤不展開', async () => {
    const w = mountAt(700, { hasCellError: (r: unknown, name: string) => (r as Row).id === 'b' ? name === 'amount' : name === 'qty' });
    await nextTick();
    expect(shown(w)).toEqual([false, true]);
    expect(toggles(w).map((b) => b.attributes('aria-disabled'))).toEqual([undefined, 'true']);
    await toggles(w)[1]!.trigger('click');
    expect(shown(w)).toEqual([false, true]);
    await w.setProps({ hasCellError: () => false });
    expect(shown(w)).toEqual([false, true]);
  });

  it('規則隱藏的欄在展開區連欄名一起略過', async () => {
    const w = mountAt(700, { isCellHidden: (_r: unknown, name: string) => name === 'amount' });
    await nextTick();
    const detail = w.findAll('[data-testid="row-detail"]')[0]!;
    expect(detail.text()).toContain('已出貨量');
    expect(detail.text()).not.toContain('金額');
    expect(toggles(w)[0]!.attributes('aria-label')).toBe('#1 已出貨量');
  });

  it('錯誤在規則隱藏的欄：展開區沒有東西可看，不強制展開', async () => {
    const w = mountAt(700, { isCellHidden: (_r: unknown, name: string) => name === 'amount', hasCellError: (_r: unknown, name: string) => name === 'amount' });
    await nextTick();
    expect(shown(w)).toEqual([false, false]);
  });

  it('按「新增一列」加的列不自動展開', async () => {
    const w = mountAt(700);
    await nextTick();
    await w.find('[data-testid="add-row"]').trigger('click');
    await w.setProps({ rows: [{ id: 'a' }, { id: 'b' }, { id: 'c' }] });
    expect(shown(w)).toEqual([false, false, false]);
  });

  it('容器變寬不到 40px 不換版面（捲軸出現又消失），變窄立即換', async () => {
    const w = mountAt(935);
    await nextTick();
    expect(heads(w)).toHaveLength(2);
    await resizeTo(w, 970);
    expect(heads(w)).toHaveLength(2);
    await resizeTo(w, 975);
    expect(heads(w)).toHaveLength(4);
    await resizeTo(w, 959);
    expect(heads(w)).toHaveLength(2);
    await resizeTo(w, 0); // 分頁隱藏時寬度是 0，不換版面
    expect(heads(w)).toHaveLength(2);
  });

  it('平板寬度照欄數規則，不套最小寬度', async () => {
    window.innerWidth = 820;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 150));
    const w = mountAt(700);
    await nextTick();
    expect(heads(w)).toHaveLength(4);
    expect(w.html()).not.toContain('min-width');
  });
});
