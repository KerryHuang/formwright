import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { RecordBoard, RecordBoardCard, RecordBoardColumn } from 'src/domain/dynamic/record-board';
import type { ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import RecordBoardView from './RecordBoardView.vue';

const status: SchemaField = {
  id: 2, key: 'stage', type: 'enum', label: { 'zh-TW': '階段' }, config: { required: true, readOnly: false, showInList: true, isFilterable: true, isSortable: false },
  options: [{ value: 'a', label: { 'zh-TW': '需求確認' } }, { value: 'b', label: { 'zh-TW': '提案' } }, { value: 'c', label: { 'zh-TW': '議價' } }] as unknown as SchemaField['options'],
};
const amount: SchemaField = {
  id: 3, key: 'amount', type: 'integer', label: { 'zh-TW': '金額' }, options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false },
};
const schema: ModuleSchema = {
  key: 'deal', programCode: 'DYN_DEAL', name: { 'zh-TW': '商機' }, titleFieldKey: 'name', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [status, amount] }],
};
const card = (id: number, values: Record<string, unknown> = {}, canMove = true): RecordBoardCard => ({
  canMove,
  record: { id, moduleKey: 'deal', title: `商機${id}`, values, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'v1', references: {}, hostKey: null },
});
const col = (key: string, title: string, p: Partial<RecordBoardColumn> = {}): RecordBoardColumn => ({
  key, kind: 'value', title, inactive: false, total: p.cards?.length ?? 0, cards: [], droppable: true, value: key, ...p,
});
/** 依階段分欄：卡片 1 在「需求確認」；「議價」要簽核、「其他」只能看。 */
const board = (p: Partial<RecordBoard> = {}): RecordBoard => ({
  groupBy: 2, groupByKey: 'stage', cardFields: [3], colorBy: null, truncated: false, pageSize: 20, canEdit: true,
  columns: [
    col('opt_a', '需求確認', { cards: [card(1, { stage: 'a', amount: 1200 })], next: '2.3f9a1c0b7e2d4a65', total: 21 }),
    col('opt_b', '提案'),
    col('opt_c', '議價'),
    col('other', '', { kind: 'other', droppable: false, blockedReason: 'readOnly' }),
  ],
  transitions: [
    { from: 'opt_a', to: 'opt_b', droppable: true },
    { from: 'opt_a', to: 'opt_c', droppable: false, reason: 'needsApproval', message: '議價要送簽核，請開單據送簽' },
  ],
  ...p,
});

function mountBoard(opts: { phone?: boolean; board?: RecordBoard } = {}) {
  return mount(RecordBoardView, {
    attachTo: document.body,
    props: { schema, board: opts.board ?? board(), phone: !!opts.phone, loadingColumns: new Set<string>() },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } })] },
  });
}

describe('RecordBoardView', () => {
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { document.body.innerHTML = ''; });

  it('renders columns with totals, card fields, the other column hint and load more', async () => {
    const w = mountBoard();
    const labels = w.findAll('[data-testid="record-board-column-label"]').map((x) => x.text());
    expect(labels).toEqual(['需求確認', '提案', '議價', '其他']);
    expect(w.get('[data-testid="record-board-column-opt_a"] [data-testid="record-board-column-total"]').text()).toBe('21');
    expect(w.get('[data-testid="record-card-1"] [data-testid="record-card-fields"]').text()).toContain('金額');
    expect(w.get('[data-testid="record-board-column-other"]').text()).toContain('只能查看');
    expect(w.find('[data-testid="record-board-column-opt_b"] [data-testid="record-board-column-empty"]').exists()).toBe(true);
    await w.get('[data-testid="record-board-load-more-opt_a"]').trigger('click');
    expect(w.emitted('loadMore')).toEqual([['opt_a']]);
    await w.get('[data-testid="record-card-open-1"]').trigger('click');
    expect(w.emitted('open')).toEqual([[1]]);
    // 桌機可拖：顯示拖拉提示
    expect(w.get('[data-testid="record-board-hint"]').text()).toContain('階段');
    w.unmount();
  });

  it('T-V08: on a phone, 移到… greys out blocked columns with the reason and only moves to allowed ones', async () => {
    const w = mountBoard({ phone: true });
    // 手機不拖拉，也就不顯示拖拉提示
    expect(w.find('[data-testid="record-board-hint"]').exists()).toBe(false);
    await w.get('[data-testid="record-card-move-1"]').trigger('click');
    await flushPromises();
    expect(document.body.querySelector('[data-testid="record-move-sheet"]')).not.toBeNull();
    const item = (k: string) => document.body.querySelector<HTMLElement>(`[data-testid="move-item-${k}"]`)!;
    expect(item('opt_a').getAttribute('aria-current')).toBe('true');
    expect(item('opt_b').getAttribute('aria-disabled')).toBe('false');
    expect(item('opt_c').getAttribute('aria-disabled')).toBe('true');
    expect(item('opt_c').textContent).toContain('議價要送簽核，請開單據送簽');
    expect(item('other').getAttribute('aria-disabled')).toBe('true');
    expect(item('other').textContent).toContain('這一欄只能查看');
    item('opt_c').click();
    expect(w.emitted('move')).toBeUndefined();
    item('opt_b').click();
    await flushPromises();
    const [moved, from, to] = w.emitted('move')![0] as [RecordBoardCard, string, string];
    expect([moved.record.id, from, to]).toEqual([1, 'opt_a', 'opt_b']);
    w.unmount();
  });

  it('on a phone shows one column at a time with column tabs', async () => {
    const w = mountBoard({ phone: true });
    expect(w.findAll('[data-testid^="record-board-column-opt_"], [data-testid="record-board-column-other"]').map((x) => x.attributes('data-testid')))
      .toEqual(['record-board-column-opt_a']);
    expect(w.findAll('[data-testid^="record-board-tab-"]')).toHaveLength(4);
    w.findComponent(quasar.QTabs).vm.$emit('update:modelValue', 'opt_c');
    await flushPromises();
    expect(w.find('[data-testid="record-board-column-opt_c"]').exists()).toBe(true);
    expect(w.find('[data-testid="record-board-column-opt_a"]').exists()).toBe(false);
    w.unmount();
  });

  it('cards that cannot move, or a board the user cannot edit, have no 移到…', () => {
    const locked = board();
    locked.columns[0] = col('opt_a', '需求確認', { cards: [card(1, {}, false)] });
    expect(mountBoard({ board: locked }).find('[data-testid="record-card-move-1"]').exists()).toBe(false);
    const w = mountBoard({ board: board({ canEdit: false }) });
    expect(w.find('[data-testid="record-card-move-1"]').exists()).toBe(false);
    expect(w.find('[data-testid="record-board-hint"]').exists()).toBe(false);
  });

  it('shows the truncated message from the API', () => {
    const w = mountBoard({ board: board({ truncated: true, truncatedMessage: '欄數超過 30，其餘併入「其他」' }) });
    expect(w.get('[data-testid="record-board-truncated"]').text()).toBe('欄數超過 30，其餘併入「其他」');
  });
});
