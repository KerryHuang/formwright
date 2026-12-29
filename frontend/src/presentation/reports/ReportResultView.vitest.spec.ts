import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { ReportResult } from 'src/domain/dynamic/report-types';
import enUS from 'shared/i18n/en-US/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import ReportResultView from './ReportResultView.vue';
import { dayNumberToDate, formatValue } from './report-format';

vi.mock('./ReportChart.vue', () => ({
  default: { name: 'ReportChart', props: ['viz', 'groups', 'measures'], emits: ['pick'], template: '<i data-testid="chart-stub" />' },
}));

const COLS = [
  { key: 'main:1:', label: '客戶', role: 'group' as const, valueType: 'text' },
  { key: 'm1', label: '訂單金額', role: 'measure' as const, valueType: 'number' },
  { key: 'm2', label: '最晚交期', role: 'measure' as const, valueType: 'dayNumber' },
];
const OK: ReportResult = {
  state: 'ok', message: null, rowMeaning: '一張訂單', columns: COLS, dedupedNote: false, basisDate: '2026-11-05',
  appliedRange: { from: '2026-11-01', to: '2026-11-30', kind: 'thisMonth' },
  groups: [
    { groupKeys: ['a'], groupLabels: ['甲客戶'], values: { m1: 1234.5, m2: 739000 } },
    { groupKeys: ['b'], groupLabels: ['乙客戶'], values: { m1: null, m2: null } },
  ],
  total: { m1: 1234.5, m2: 739000 }, detailRows: null,
};

function mountView(result: ReportResult, viz = 'table', locale = 'zh-TW', drillable = false) {
  const i18n = createI18n({ legacy: false, locale, messages: { 'zh-TW': zhTW, 'en-US': enUS } });
  return mount(ReportResultView, { props: { result, viz, drillable }, global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] } });
}
const has = (w: ReturnType<typeof mount>, id: string) => w.find(`[data-testid="${id}"]`);

describe('ReportResultView', () => {
  it('shows dedupe note when dedupedNote', () => {
    const w = mountView({ ...OK, dedupedNote: true });
    expect(has(w, 'deduped-note').text()).toBe('總計每筆記錄只算一次；同一筆可能出現在多列或多個分組，所以各列相加不一定等於總計');
    expect(has(mountView(OK), 'deduped-note').exists()).toBe(false);
  });

  it('shows applied range and row meaning above the table, with formatted values and total', () => {
    const w = mountView(OK);
    expect(has(w, 'applied-range').text()).toContain('2026-11-01');
    expect(has(w, 'applied-range').text()).toContain('2026-11-30');
    expect(has(w, 'row-meaning').text()).toContain('一張訂單');
    const row = has(w, 'group-row-0').text();
    expect(row).toContain('甲客戶');
    expect(row).toContain('1,234.5');
    expect(row).toContain('2024-');
    expect(has(w, 'group-row-1').text()).toContain('—');
    expect(has(w, 'total-row').text()).toContain('1,234.5');
  });

  it('shows the basis date only when the backend says it differs from today', () => {
    const frozen = mountView({ ...OK, basisDate: '2026-10-01', basisIsFrozen: true });
    expect(has(frozen, 'basis-date').text()).toBe('資料基準日 2026-10-01');
    expect(has(mountView({ ...OK, basisIsFrozen: true }, 'table', 'en-US'), 'basis-date').text()).toBe('Data as of 2026-11-05');
    expect(has(mountView({ ...OK, basisIsFrozen: false }), 'basis-date').exists()).toBe(false);
    expect(has(mountView(OK), 'basis-date').exists()).toBe(false);
  });

  it('shows the basis date on an empty result too', () => {
    const w = mountView({ ...OK, state: 'empty', groups: [], basisIsFrozen: true });
    expect(has(w, 'basis-date').exists()).toBe(true);
  });

  it('clicking a group row emits drill with its group keys', async () => {
    const w = mountView(OK, 'table', 'zh-TW', true);
    expect(has(w, 'group-row-1').classes()).toContain('row-clickable');
    await has(w, 'group-row-1').trigger('click');
    expect(w.emitted('drill')).toEqual([[['b']]]);
  });

  it('without drillable the group rows have no clickable style and do not emit', async () => {
    const w = mountView(OK);
    expect(has(w, 'group-row-1').classes()).not.toContain('row-clickable');
    await has(w, 'group-row-1').trigger('click');
    expect(w.emitted('drill')).toBeUndefined();
  });

  it.each([
    ['restricted', '後端說明', '後端說明'],
    ['restricted', null, '無權限檢視'],
    ['fieldMissing', '欄位已不存在：金額', '欄位已不存在：金額'],
    ['moduleDisabled', null, '模組已停用'],
    ['tooMany', null, '資料太多，請縮小條件'],
    ['tooMany', '來源資料超過系統的載入上限', '來源資料超過系統的載入上限'],
  ] as const)('state %s shows its message and no numbers', (state, message, text) => {
    const w = mountView({ ...OK, state, message, groups: null, total: null });
    expect(has(w, `state-${state}`).text()).toBe(text);
    expect(has(w, 'group-row-0').exists()).toBe(false);
    expect(has(w, 'total-row').exists()).toBe(false);
  });

  it('empty state shows the empty text with the applied range', () => {
    const w = mountView({ ...OK, state: 'empty', groups: [], total: null });
    expect(has(w, 'state-empty').text()).toBe('這個區間沒有資料');
    expect(has(w, 'applied-range').exists()).toBe(true);
  });

  it('indicator viz shows totals as cards', () => {
    const w = mountView(OK, 'indicator');
    expect(has(w, 'report-indicator').text()).toContain('1,234.5');
    expect(has(w, 'report-indicator').classes()).toContain('stat-tiles');
    expect(has(w, 'group-row-0').exists()).toBe(false);
  });

  it('chart mode still shows the totals so the dedupe note has a number to point at', () => {
    const w = mountView({ ...OK, dedupedNote: true }, 'bar');
    expect(has(w, 'chart-stub').exists()).toBe(true);
    expect(has(w, 'chart-total').text()).toContain('訂單金額');
    expect(has(w, 'chart-total').text()).toContain('1,234.5');
    expect(has(w, 'deduped-note').exists()).toBe(true);
  });

  it('bar viz with groups renders the chart; without groups falls back to totals', () => {
    expect(has(mountView(OK, 'bar'), 'chart-stub').exists()).toBe(true);
    const w = mountView({ ...OK, groups: [] }, 'bar');
    expect(has(w, 'chart-stub').exists()).toBe(false);
    expect(has(w, 'report-indicator').exists()).toBe(true);
  });

  it('detail rows follow the field columns and entity title (id 0) is translated', () => {
    const w = mountView({
      ...OK, groups: null, total: null,
      columns: [
        { key: 'main:5:', label: '單號', role: 'field', valueType: 'text' },
        { key: 'main:0:7', label: '客戶．標題', role: 'field', valueType: 'text' },
        { key: 'child:9:', label: '折扣', role: 'field', valueType: 'ratio' },
      ],
      detailRows: [['SO-1', '甲', 0.125]],
    });
    const t = has(w, 'report-detail-table');
    expect(t.text()).toContain('客戶．標題');
    expect(t.text()).toContain('SO-1');
    expect(t.text()).toContain('12.5%');
  });

  it('tells the viewer only the first rows are shown and that export has them all', () => {
    const fields = [{ key: 'main:1:', label: '客戶', role: 'field' as const, valueType: 'text' }];
    const rows = { ...OK, columns: fields, groups: null, detailRows: [['甲']], detailTotal: 1234567 };
    const w = mountView({ ...rows, detailTruncated: true }, 'table', 'en-US');
    expect(has(w, 'detail-truncated').text()).toBe('Showing the first 1 of 1,234,567 rows. Use Export Excel to get them all');
    expect(has(mountView({ ...rows, detailTruncated: false }), 'detail-truncated').exists()).toBe(false);
  });

  it('a detail report with measures also shows the totals, which cover every row', () => {
    const columns = [{ key: 'main:1:', label: '客戶', role: 'field' as const, valueType: 'text' }, COLS[1]!];
    const w = mountView({ ...OK, columns, groups: null, detailRows: [['甲']], detailTotal: 1001, detailTruncated: true, total: { m1: 2002 } }, 'table', 'en-US');
    expect(has(w, 'detail-total').text()).toBe('Total 訂單金額: 2,002');
    expect(has(w, 'report-detail-table').exists()).toBe(true);
    expect(has(mountView({ ...OK, columns: [columns[0]!], groups: null, detailRows: [['甲']], total: {} }), 'detail-total').exists()).toBe(false);
  });

  it('shows the column label as the backend sent it; the backend translates by locale', () => {
    const result = { ...OK, groups: null, total: null, columns: [{ key: 'main:0:7', label: 'Customer.Title', role: 'field' as const, valueType: 'text' }], detailRows: [['甲']] };
    expect(has(mountView(result, 'table', 'en-US'), 'report-detail-table').text()).toContain('Customer.Title');
  });
});

describe('report-format', () => {
  it('converts DayNumber (0001-01-01 = 0) to a date', () => {
    expect(dayNumberToDate(0)).toBe('0001-01-01');
    expect(dayNumberToDate(719162)).toBe('1970-01-01');
    expect(formatValue(739000, 'dayNumber', 'zh-TW')).toBe(dayNumberToDate(739000));
  });

  it('formats ratio as percent and keeps sum of percent fields as a plain number', () => {
    expect(formatValue(0.5, 'ratio', 'zh-TW')).toBe('50%');
    expect(formatValue(12.5, 'number', 'zh-TW')).toBe('12.5');
    expect(formatValue(null, 'number', 'zh-TW')).toBe('—');
  });

  describe('任務明細列', () => {
    const TASKS: ReportResult = {
      state: 'ok', rowMeaning: '一個任務', dedupedNote: false, basisDate: '2026-11-05', total: {},
      columns: [{ key: 'main:-1:', label: '標題', role: 'field', valueType: 'text' }],
      detailRows: [['寫報告'], ['訂機票']], taskIds: [41, 42],
    };
    const mountTasks = (openable: boolean, result = TASKS) => {
      const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
      return mount(ReportResultView, { props: { result, viz: 'table', openableTasks: openable }, global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] } });
    };

    it('clicking or pressing Enter on a row emits that row task id', async () => {
      const w = mountTasks(true);
      await w.find('[data-testid="detail-row-1"]').trigger('click');
      await w.find('[data-testid="detail-row-0"]').trigger('keydown', { key: 'Enter' });
      expect(w.emitted('openTask')).toEqual([[42], [41]]);
      expect(w.find('[data-testid="detail-row-0"]').classes()).toContain('row-clickable');
    });

    it('openable rows end with a chevron, inert rows and results without task ids do not', () => {
      const chevrons = (w: ReturnType<typeof mount>) => w.findAll('[data-testid="task-chevron"]').length;
      expect(chevrons(mountTasks(true))).toBe(2);
      expect(chevrons(mountTasks(false))).toBe(0);
      expect(chevrons(mountTasks(true, { ...TASKS, taskIds: null }))).toBe(0);
    });

    it('rows are inert without openableTasks, without taskIds (module reports, dashboard cards)', async () => {
      const off = mountTasks(false);
      await off.find('[data-testid="detail-row-0"]').trigger('click');
      expect(off.emitted('openTask')).toBeUndefined();
      expect(off.find('[data-testid="detail-row-0"]').classes()).not.toContain('row-clickable');
      const none = mountTasks(true, { ...TASKS, taskIds: null });
      await none.find('[data-testid="detail-row-0"]').trigger('click');
      expect(none.emitted('openTask')).toBeUndefined();
    });
  });
});

// 走查 W1（kr3 r2）：390 寬時欄位多的報表撐出整頁橫捲。表格要在自己的容器內橫捲，上方說明行可換行，元件本身不撐寬父層
describe('ReportResultView 窄螢幕不撐寬整頁', () => {
  const SOURCE = readFileSync(resolve(process.cwd(), 'src/presentation/reports/ReportResultView.vue'), 'utf8');
  const style = SOURCE.slice(SOURCE.indexOf('<style'));
  const rule = (selector: string) => style.match(new RegExp(`\\${selector}\\s*\\{([^}]*)\\}`))?.[1] ?? '';

  it('wraps the group table and the detail table in their own horizontal scroll container', () => {
    const grouped = mountView(OK);
    expect(has(grouped, 'report-group-table').element.parentElement?.classList.contains('report-table-scroll')).toBe(true);
    const detail = mountView({ ...OK, groups: null, total: null, detailRows: [['甲']], columns: [{ key: 'main:1:', label: '客戶', role: 'field', valueType: 'text' }] });
    expect(has(detail, 'report-detail-table').element.parentElement?.classList.contains('report-table-scroll')).toBe(true);
  });

  it('marks the root and the meta line so they cannot widen the page', () => {
    const w = mountView(OK);
    expect(has(w, 'report-result').classes()).toContain('report-result');
    expect(has(w, 'applied-range').element.parentElement?.classList.contains('report-result-meta')).toBe(true);
  });

  it('styles: table container scrolls inside, root may shrink, meta line wraps', () => {
    expect(rule('.report-table-scroll')).toMatch(/overflow-x:\s*auto/);
    expect(rule('.report-table-scroll')).toMatch(/max-width:\s*100%/);
    expect(rule('.report-result')).toMatch(/min-width:\s*0/);
    expect(rule('.report-result-meta')).toMatch(/overflow-wrap:\s*anywhere/);
  });
});

// #183：儀表板卡片（給 chartHeight 的緊湊版）窄，表格要能縮；報表頁與下鑽維持不換行、在容器內橫捲
describe('ReportResultView 卡片內表格', () => {
  const DETAIL: ReportResult = {
    ...OK, groups: null, total: null, detailRows: [['甲客戶', 1234.5]],
    columns: [{ key: 'f1', label: '客戶', role: 'field', valueType: 'text' }, { key: 'f2', label: '金額', role: 'field', valueType: 'number' }],
  };
  const mountCompact = (result: ReportResult) => {
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    return mount(ReportResultView, { props: { result, viz: 'table', chartHeight: '200px' }, global: { plugins: [[quasar.Quasar, { components: quasar }], i18n] } });
  };
  const classesOf = (w: ReturnType<typeof mount>, row: string) => has(w, row).findAll('td').map((c) => c.classes());

  it('lets cells wrap in a card: text may break anywhere, numbers and dates stay on one line', () => {
    const grouped = mountCompact(OK);
    expect(has(grouped, 'report-group-table').find('.q-table--no-wrap').exists() || has(grouped, 'report-group-table').classes().includes('q-table--no-wrap')).toBe(false);
    expect(classesOf(grouped, 'group-row-0')).toEqual([['report-cell-text'], ['report-cell-value'], ['report-cell-value']]);
    expect(has(grouped, 'report-result').classes()).toContain('report-result--compact');
    const detail = mountCompact(DETAIL);
    expect(has(detail, 'report-detail-table').classes()).not.toContain('q-table--no-wrap');
    expect(classesOf(detail, 'detail-row-0')).toEqual([['report-cell-text'], ['report-cell-value']]);
  });

  it('keeps the full-page tables on one line per cell', () => {
    const w = mountView(OK);
    expect(has(w, 'report-group-table').classes()).toContain('q-table--no-wrap');
    expect(has(w, 'report-result').classes()).not.toContain('report-result--compact');
    expect(has(mountView(DETAIL), 'report-detail-table').classes()).toContain('q-table--no-wrap');
  });

  it('styles apply only to the compact variant', () => {
    const source = readFileSync(resolve(process.cwd(), 'src/presentation/reports/ReportResultView.vue'), 'utf8');
    expect(source).toMatch(/\.report-result--compact \.report-cell-text\s*\{[^}]*overflow-wrap:\s*anywhere/);
    expect(source).toMatch(/\.report-result--compact \.report-cell-value\s*\{[^}]*white-space:\s*nowrap/);
  });
});

describe('ReportResultView 小計與前 N 名（s3b3）', () => {
  const COLS2 = [
    { key: 'g1', label: '業務', role: 'group' as const, valueType: 'text' },
    { key: 'g2', label: '客戶', role: 'group' as const, valueType: 'text' },
    { key: 'm1', label: '金額', role: 'measure' as const, valueType: 'number' },
  ];
  const RES: ReportResult = {
    ...OK, columns: COLS2,
    groups: [
      { groupKeys: ['a', 'x'], groupLabels: ['甲', 'X'], values: { m1: 10 }, rank: 1 },
      { groupKeys: ['a', 'y'], groupLabels: ['甲', 'Y'], values: { m1: 5 }, rank: 2 },
      { groupKeys: ['b', 'z'], groupLabels: ['乙', 'Z'], values: { m1: 7 }, rank: 1 },
    ],
    subtotals: [
      { level: 1, keys: ['a'], labels: ['甲'], values: { m1: 20 } },
      { level: 1, keys: ['b'], labels: ['乙'], values: { m1: 9 } },
    ],
    others: [{ parentKeys: ['a'], parentLabels: ['甲'], values: { m1: 5 } }],
    total: { m1: 29 },
  };

  it('shows a rank column, bold subtotal rows after each parent, and others before the subtotal', () => {
    const w = mountView(RES);
    expect(has(w, 'rank-header').exists()).toBe(true);
    expect(has(w, 'group-rank-1').text()).toBe('2');
    const rows = w.findAll('tbody tr').map((r) => r.text());
    expect(rows[2]).toBe('其他5');
    expect(rows[3]).toBe('甲 小計20');
    expect(rows[5]).toBe('乙 小計9');
    expect(w.find('[data-testid^="subtotal-row-1"]').classes()).toContain('text-weight-bold');
  });

  it('without the new fields the table is unchanged', () => {
    const w = mountView(OK);
    expect(has(w, 'rank-header').exists()).toBe(false);
    expect(w.findAll('tbody tr')).toHaveLength(3);
  });
  it('chart gets every parent others row as a labelled slice, not just the unscoped one', () => {
    const w = mountView({ ...RES, others: [
      { parentKeys: ['a'], parentLabels: ['甲'], values: { m1: 5 } },
      { parentKeys: ['b'], parentLabels: ['乙'], values: { m1: 2 } },
    ] }, 'bar');
    const groups = w.findComponent({ name: 'ReportChart' }).props('groups') as { groupLabels: string[]; values: Record<string, number> }[];
    expect(groups).toHaveLength(5);
    expect(groups.slice(3).map((g) => g.groupLabels.join('/'))).toEqual(['甲/其他', '乙/其他']);
    expect(groups.slice(3).map((g) => g.values.m1)).toEqual([5, 2]);
  });

  it('renders a statement result as an indented table, percent as percentage, drill only on data cells (s3b4)', async () => {
    const result: ReportResult = {
      ...OK, groups: [], total: null,
      statement: {
        columns: [
          { key: '2026-10', label: '2026-10', measureId: 'm1', valueType: 'number' }, { key: '2026-11', label: '2026-11', measureId: 'm1', valueType: 'number' },
          { key: '__total', label: '合計', measureId: 'm1', valueType: 'number' }, { key: 'x4', label: 'x4', measureId: 'm1', valueType: 'number' },
        ],
        lines: [
          { id: 'h', type: 'heading', label: '標題', indent: 0, bold: true, format: 'number', values: [] },
          { id: 'a', type: 'data', label: '良品', indent: 1, bold: false, format: 'number', values: [90, 80, 170, null], children: [
            { id: 'a1', type: 'data', label: '外觀', indent: 2, bold: false, format: 'number', values: [1, 2, 3, null], expandKey: 'opt_x' }] },
          { id: 'r', type: 'formula', label: '良率', indent: 0, bold: true, format: 'percent', decimals: 1, values: [0.9, 0.8, 0.85, null] },
        ],
      },
    };
    const w = mountView(result, 'table', 'zh-TW', true);
    expect(has(w, 'report-statement-table').exists()).toBe(true);
    expect(has(w, 'report-group-table').exists()).toBe(false);
    expect(has(w, 'statement-scroll-hint').exists()).toBe(true);
    expect(has(w, 'statement-cell-1-0').text()).toBe('90');
    expect(has(w, 'statement-cell-3-0').text()).toBe('90.0%');
    expect(has(w, 'statement-cell-1-3').text()).toBe('');
    await has(w, 'statement-cell-2-1').trigger('click');
    await has(w, 'statement-cell-3-1').trigger('click');
    expect(w.emitted('drillCell')).toEqual([[{ lineId: 'a', columnKey: '2026-11', expandKey: 'opt_x', measureId: 'm1' }]]);
  });
});


describe('ReportResultView 金額位數（#532）', () => {
  const AMOUNT = { key: 'm1', label: '金額', role: 'measure' as const, valueType: 'number', amountDecimals: 2 };

  it('#532 加總欄照 amountDecimals 補零（分組列與總計），不捨掉多的位數', () => {
    const w = mountView({
      ...OK, columns: [COLS[0]!, AMOUNT], total: { m1: 2234.5 },
      groups: [{ groupKeys: ['a'], groupLabels: ['甲客戶'], values: { m1: 1000 } }, { groupKeys: ['b'], groupLabels: ['乙客戶'], values: { m1: 1234.567 } }],
    });
    expect(has(w, 'group-row-0').text()).toContain('1,000.00');
    expect(has(w, 'group-row-1').text()).toContain('1,234.567');
    expect(has(w, 'total-row').text()).toContain('2,234.50');
  });

  it('#532 明細逐格照 detailDecimals 補零，null 的格子維持原樣', () => {
    const w = mountView({
      ...OK, groups: null, total: null,
      columns: [{ key: 'main:2:', label: '金額', role: 'field', valueType: 'number' }, { key: 'main:3:', label: '數量', role: 'field', valueType: 'number' }],
      detailRows: [[1000, 5], [1000, 5]], detailDecimals: [[2, null], [0, null]],
    });
    expect(has(w, 'detail-row-0').findAll('td').map((td) => td.text())).toEqual(['1,000.00', '5']);
    expect(has(w, 'detail-row-1').findAll('td').map((td) => td.text())).toEqual(['1,000', '5']);
  });

  it('#532 列結構報表的數字列照欄的 amountDecimals 補零；列設了固定位數以列為準', () => {
    const w = mountView({
      ...OK, columns: [], groups: null, total: null,
      statement: {
        columns: [{ key: '__total', label: '金額', measureId: 'm1', valueType: 'number', amountDecimals: 2 }],
        lines: [
          { id: 'l1', type: 'data', label: '收入', indent: 0, bold: false, format: 'number', values: [1000] },
          { id: 'l2', type: 'data', label: '整數列', indent: 0, bold: false, format: 'number', decimals: 0, values: [1000] },
        ],
      },
    });
    expect([has(w, 'statement-cell-0-0').text(), has(w, 'statement-cell-1-0').text()]).toEqual(['1,000.00', '1,000']);
  });
});
