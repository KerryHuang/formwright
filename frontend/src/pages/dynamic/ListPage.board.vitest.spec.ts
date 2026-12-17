import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { RecordBoard, RecordBoardCard, RecordBoardColumn } from 'src/domain/dynamic/record-board';
import type { DynamicRecord, ListView, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import RecordBoardSettingsDialog from 'src/presentation/dynamic/board/RecordBoardSettingsDialog.vue';
import RecordBoardView from 'src/presentation/dynamic/board/RecordBoardView.vue';
import ExportMenu from 'src/presentation/dynamic/list/ExportMenu.vue';
import ViewMenu from 'src/presentation/dynamic/list/ViewMenu.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { TEST_LIMITS } from 'src/stores/test-limits';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ListPage from './ListPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getModuleSchema: vi.fn(), getViews: vi.fn(), getPagedRecords: vi.fn(), getMe: vi.fn(), createView: vi.fn(), updateView: vi.fn(), deleteView: vi.fn(),
    exportRecords: vi.fn(), getRecordBoard: vi.fn(), getRecordBoardPage: vi.fn(), updateRecord: vi.fn(), getRecord: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

/** 商機：階段（狀態欄，開了篩選）、輸單原因、金額。 */
const field = (id: number, key: string, type: SchemaField['type'], filterable = false): SchemaField => ({
  id, key, type, label: { 'zh-TW': key }, options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: filterable, isSortable: false },
});
const schema: ModuleSchema = {
  key: 'deal', programCode: 'DYN_DEAL', name: { 'zh-TW': '商機' }, titleFieldKey: 'name', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    field(1, 'name', 'text'), field(2, 'stage', 'enum', true), field(3, 'lostReason', 'text'), field(4, 'amount', 'integer'),
  ] }],
  workflow: { statusFieldKey: 'stage' } as ModuleSchema['workflow'],
};
const textOnly: ModuleSchema = { ...schema, workflow: undefined, blocks: [{ ...schema.blocks[0]!, fields: [field(1, 'name', 'text'), field(3, 'lostReason', 'text')] }] };

const rec = (id: number, values: Record<string, unknown>): DynamicRecord => ({
  id, moduleKey: 'deal', title: `商機${id}`, values, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: `rv${id}`, references: {}, hostKey: null,
});
const card = (id: number, stage: string): RecordBoardCard => ({ canMove: true, record: rec(id, { stage }) });
const col = (key: string, value: string, p: Partial<RecordBoardColumn> = {}): RecordBoardColumn => ({
  key, kind: 'value', title: value, value, inactive: false, total: p.cards?.length ?? 0, cards: [], droppable: true, ...p,
});
const boardData = (): RecordBoard => ({
  groupBy: 2, groupByKey: 'stage', cardFields: [], truncated: false, pageSize: 20, canEdit: true,
  columns: [col('opt_need', 'need', { cards: [card(1, 'need')], next: '2.3f9a1c0b7e2d4a65', total: 2 }), col('opt_proposal', 'proposal'), col('opt_lost', 'lost'), col('opt_nego', 'nego')],
  transitions: [
    { from: 'opt_need', to: 'opt_proposal', droppable: true }, { from: 'opt_need', to: 'opt_lost', droppable: true },
    { from: 'opt_need', to: 'opt_nego', droppable: false, reason: 'needsApproval', message: '議價要送簽核' },
  ],
});
const view = (p: Partial<ListView>): ListView => ({
  id: 9, name: { 'zh-TW': '商機依階段' }, shared: false, isOwner: true, columns: [], sort: [], isDefault: true, staleFieldIds: [], ...p,
});

/** 動態表單換成替身：只看對話框餵進去的記錄、預填的變更與錯誤，送出由測試觸發。 */
const FormStub = defineComponent({
  name: 'DynamicForm',
  props: ['schema', 'mode', 'record', 'changes', 'serverErrors', 'saving'],
  emits: ['submit', 'rowVersion'],
  setup: (props) => () => h('div', {
    'data-testid': 'form-stub', 'data-stored-stage': String(props.record?.values.stage), 'data-stage': String(props.changes?.stage),
    'data-errors': JSON.stringify(props.serverErrors ?? null),
  }),
});

let qc: QueryClient;
let notify: { mock: { calls: unknown[][] } } = { mock: { calls: [] } };
async function mountPage(views: ListView[] = [], s: ModuleSchema = schema) {
  setActivePinia(createPinia());
  useIdentityStore().setNameLimits(TEST_LIMITS);
  api.getModuleSchema.mockResolvedValue(s);
  api.getViews.mockResolvedValue(views);
  api.getPagedRecords.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
  api.getRecordBoard.mockImplementation(async () => boardData());
  api.getRecord.mockResolvedValue(rec(1, { stage: 'need', name: '商機1' }));
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey', component: ListPage }, { path: '/dynamic/:moduleKey/:id', component: { render: () => null } }] });
  await router.push('/dynamic/deal');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(ListPage))) };
  const w = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify, Dialog: quasar.Dialog } }], router, i18n, [VueQueryPlugin, { queryClient: qc }]],
      stubs: { DynamicForm: FormStub },
    },
  });
  // Notify.create 在裝上 Quasar 外掛後才有
  notify = vi.spyOn(quasar.Notify, 'create').mockImplementation(() => () => {});
  await flushPromises();
  return w;
}
type Wrapper = Awaited<ReturnType<typeof mountPage>>;
async function toBoard(w: Wrapper) {
  w.findAllComponents(quasar.QBtnToggle).find((c) => c.attributes('data-testid') === 'display-toggle')!.vm.$emit('update:modelValue', 'board');
  await flushPromises();
}
/** 看板元件 emit move（拖拉放下與「移到…」走同一條）。 */
async function move(w: Wrapper, to: string) {
  w.findComponent(RecordBoardView).vm.$emit('move', card(1, 'need'), 'opt_need', to);
  await flushPromises();
}
const stale = () => Object.assign(new Error('stale'), { status: 409, code: 'stale', message: '已被修改' });

describe('ListPage board', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  const messages = () => notify.mock.calls.map((c) => (c[0] as { message?: string }).message);

  it('offers 清單｜看板 only when the module has a groupable field', async () => {
    expect((await mountPage([], textOnly)).find('[data-testid="display-toggle"]').exists()).toBe(false);
    const w = await mountPage();
    expect(w.get('[data-testid="display-toggle"]').text()).toContain('看板');
  });

  it('switching to board queries the board with the status field, hides the table and columns, keeps the approval switch', async () => {
    const w = await mountPage([], { ...schema, approvalEnabled: true });
    expect(w.find('[data-testid="approval-filter"]').exists()).toBe(true);
    await toBoard(w);
    expect(api.getRecordBoard).toHaveBeenCalledWith('deal', expect.objectContaining({ config: { version: 1, groupBy: 2, cardFields: [] }, filter: null, sort: [] }));
    expect(w.find('[data-testid="record-board"]').exists()).toBe(true);
    expect(w.find('.q-table').exists()).toBe(false);
    expect(w.find('[data-testid="toolbar-columns"]').exists()).toBe(false);
    expect(w.find('[data-testid="toolbar-board-settings"]').exists()).toBe(true);
    expect(w.find('[data-testid="approval-filter"]').exists()).toBe(true);
  });

  it('a saved board view opens as a board; saving as a view sends display, config and no columns', async () => {
    api.createView.mockResolvedValue(view({ id: 10, isDefault: false }));
    const saved = view({ display: 'board', config: { version: 1, groupBy: 2, cardFields: [4] } });
    const w = await mountPage([saved]);
    expect(api.getRecordBoard).toHaveBeenCalledWith('deal', expect.objectContaining({ viewId: 9 }));
    expect(w.find('[data-testid="view-modified"]').exists()).toBe(false);
    // 改看板設定 → 檢視標為已修改；另存帶 display 與 config
    w.findComponent(RecordBoardSettingsDialog).vm.$emit('apply', { version: 1, groupBy: 2, cardFields: [3, 4] });
    await flushPromises();
    expect(w.find('[data-testid="view-modified"]').exists()).toBe(true);
    w.findComponent(ViewMenu).vm.$emit('saveAs', { name: { 'zh-TW': '新看板' }, shared: false, isDefault: false });
    await flushPromises();
    expect(api.createView).toHaveBeenCalledWith('deal', expect.objectContaining({
      display: 'board', columns: [], config: { version: 1, groupBy: 2, cardFields: [3, 4] },
    }));
  });

  it('a successful move sends only the group-by field with the card rowVersion', async () => {
    api.updateRecord.mockResolvedValue(rec(1, { stage: 'proposal' }));
    const w = await mountPage();
    await toBoard(w);
    await move(w, 'opt_proposal');
    expect(api.updateRecord).toHaveBeenCalledWith(1, { stage: 'proposal' }, 'rv1', undefined, undefined);
    expect(messages()).toContain('已移到「proposal」');
  });

  it('a blocked column never reaches the API and says why', async () => {
    const w = await mountPage();
    await toBoard(w);
    await move(w, 'opt_nego');
    expect(api.updateRecord).not.toHaveBeenCalled();
    expect(messages()).toContain('議價要送簽核');
  });

  it('a 400 only on the group-by field rolls back with the message (no form)', async () => {
    api.updateRecord.mockRejectedValue({ status: 400, errors: { stage: ['不能移到這一步'] } });
    const w = await mountPage();
    await toBoard(w);
    await move(w, 'opt_proposal');
    expect(messages()).toContain('不能移到這一步');
    expect(document.body.querySelector('[data-testid="board-move-form"]')).toBeNull();
  });

  it('T-V07: a 400 on other fields opens the form with the target column prefilled; cancel keeps the card where it was', async () => {
    api.updateRecord.mockRejectedValueOnce({ status: 400, errors: { lostReason: ['輸單時要填輸單原因'] } });
    const w = await mountPage();
    await toBoard(w);
    await move(w, 'opt_lost');
    const form = document.body.querySelector<HTMLElement>('[data-testid="form-stub"]')!;
    expect(form).not.toBeNull();
    expect(document.body.querySelector('[data-testid="board-move-form"]')!.textContent).toContain('補齊資料後移到「lost」');
    expect(form.dataset.stage).toBe('lost');
    expect(form.dataset.storedStage).toBe('need'); // 唯讀判斷與變更比對看原記錄（審查 r1 必修 1）
    expect(JSON.parse(form.dataset.errors!)).toEqual({ lostReason: ['輸單時要填輸單原因'] });
    // 取消：不再送出，卡片留在原欄
    document.body.querySelector<HTMLElement>('[data-testid="board-move-form-close"]')!.click();
    await flushPromises();
    expect(api.updateRecord).toHaveBeenCalledTimes(1);
    expect(w.findComponent(RecordBoardView).props('board').columns[0]!.cards.map((c) => c.record.id)).toEqual([1]);
  });

  it('T-V07: submitting the form saves the filled fields together with the target column', async () => {
    api.updateRecord.mockRejectedValueOnce({ status: 400, errors: { lostReason: ['輸單時要填輸單原因'] } }).mockResolvedValueOnce(rec(1, { stage: 'lost' }));
    const w = await mountPage();
    await toBoard(w);
    await move(w, 'opt_lost');
    w.findComponent(FormStub).vm.$emit('submit', { lostReason: '預算刪減' }, {});
    await flushPromises();
    expect(api.updateRecord).toHaveBeenLastCalledWith(1, { lostReason: '預算刪減', stage: 'lost' }, 'rv1', undefined, expect.any(String));
    expect(document.body.querySelector('[data-testid="board-move-form"]')).toBeNull();
  });

  it('a stale version reloads the board and says so', async () => {
    api.updateRecord.mockRejectedValue(stale());
    const w = await mountPage();
    await toBoard(w);
    const before = api.getRecordBoard.mock.calls.length;
    await move(w, 'opt_proposal');
    expect(messages()).toContain('已被別人改過，已重新整理');
    expect(api.getRecordBoard.mock.calls.length).toBeGreaterThan(before);
  });

  it('load more appends the next page of that column', async () => {
    api.getRecordBoardPage.mockResolvedValue({ key: 'opt_need', total: 2, cards: [card(1, 'need'), card(5, 'need')] });
    const w = await mountPage();
    await toBoard(w);
    w.findComponent(RecordBoardView).vm.$emit('loadMore', 'opt_need');
    await flushPromises();
    expect(api.getRecordBoardPage).toHaveBeenCalledWith('deal', 'opt_need', expect.objectContaining({ after: '2.3f9a1c0b7e2d4a65' }));
    expect(w.findComponent(RecordBoardView).props('board').columns[0]!.cards.map((c) => c.record.id)).toEqual([1, 5]);
  });

  // ---- 審查 r1 必修 2：後端略過不可寫的輸入仍回 200 ----
  it('a 200 whose group-by value did not change is a failed move: says so and reloads the board', async () => {
    api.updateRecord.mockResolvedValue(rec(1, { stage: 'need' }));
    const w = await mountPage();
    await toBoard(w);
    const before = api.getRecordBoard.mock.calls.length;
    await move(w, 'opt_proposal');
    expect(messages()).not.toContain('已移到「proposal」');
    expect(messages()).toContain(zhTW.recordBoard.moveIgnored);
    expect(api.getRecordBoard.mock.calls.length).toBeGreaterThan(before);
  });

  // ---- 審查 r1 必修 3：晚回來的分頁不能混進另一份看板 ----
  const deferred = <T,>() => {
    let resolve!: (v: T) => void;
    const promise = new Promise<T>((r) => { resolve = r; });
    return { promise, resolve };
  };
  const cardIds = (w: Wrapper) => w.findComponent(RecordBoardView).props('board').columns[0]!.cards.map((c) => c.record.id);

  it('a page that comes back after the board settings changed is dropped', async () => {
    const late = deferred<{ key: string; total: number; cards: RecordBoardCard[] }>();
    api.getRecordBoardPage.mockReturnValue(late.promise);
    const w = await mountPage();
    await toBoard(w);
    w.findComponent(RecordBoardView).vm.$emit('loadMore', 'opt_need');
    await flushPromises();
    w.findComponent(RecordBoardSettingsDialog).vm.$emit('apply', { version: 1, groupBy: 2, cardFields: [4] });
    await flushPromises();
    late.resolve({ key: 'opt_need', total: 2, cards: [card(5, 'need')] });
    await flushPromises();
    expect(cardIds(w)).toEqual([1]);
    // 新看板的這一欄照常能載入更多
    api.getRecordBoardPage.mockResolvedValue({ key: 'opt_need', total: 2, cards: [card(6, 'need')] });
    w.findComponent(RecordBoardView).vm.$emit('loadMore', 'opt_need');
    await flushPromises();
    expect(cardIds(w)).toEqual([1, 6]);
  });

  it('a page that comes back after the board reloaded (same settings) is dropped', async () => {
    const late = deferred<{ key: string; total: number; cards: RecordBoardCard[] }>();
    api.getRecordBoardPage.mockReturnValue(late.promise);
    api.updateRecord.mockResolvedValue(rec(1, { stage: 'proposal' }));
    const w = await mountPage();
    await toBoard(w);
    w.findComponent(RecordBoardView).vm.$emit('loadMore', 'opt_need');
    await flushPromises();
    await move(w, 'opt_proposal'); // 存檔成功後看板重抓
    late.resolve({ key: 'opt_need', total: 2, cards: [card(5, 'need')] });
    await flushPromises();
    expect(cardIds(w)).toEqual([1]);
  });

  // ---- 審查 r1 必修 4：該欄在第一頁之後變過，後端改回第一頁 ----
  it('a reset page replaces the whole column instead of appending', async () => {
    api.getRecordBoardPage.mockResolvedValue({ key: 'opt_need', total: 3, cards: [card(7, 'need'), card(8, 'need')], next: '2.ab12', reset: true });
    const w = await mountPage();
    await toBoard(w);
    w.findComponent(RecordBoardView).vm.$emit('loadMore', 'opt_need');
    await flushPromises();
    const column = w.findComponent(RecordBoardView).props('board').columns[0]!;
    expect(column.cards.map((c) => c.record.id)).toEqual([7, 8]);
    expect(column.next).toBe('2.ab12');
    expect(column.total).toBe(3);
  });

  it('a saved mineOnly board view queries by viewId (no config/filter/sort); modifying it sends config+filter+mineOnly', async () => {
    const saved = view({ display: 'board', mineOnly: true, config: { version: 1, groupBy: 2, cardFields: [] } });
    const w = await mountPage([saved]);
    const first = api.getRecordBoard.mock.calls[0]![1] as Record<string, unknown>;
    expect(first.viewId).toBe(9);
    expect(first).not.toHaveProperty('config');
    expect(first).not.toHaveProperty('filter');
    expect(first).not.toHaveProperty('sort');
    api.getRecordBoard.mockClear();
    w.findComponent(RecordBoardSettingsDialog).vm.$emit('apply', { version: 1, groupBy: 2, cardFields: [4] });
    await flushPromises();
    const next = api.getRecordBoard.mock.calls.at(-1)![1] as Record<string, unknown>;
    expect(next).not.toHaveProperty('viewId');
    expect(next).toMatchObject({ config: { version: 1, groupBy: 2, cardFields: [4] }, filter: null, sort: [], mineOnly: true });
  });

  it('column paging of an unmodified saved board view also goes by viewId', async () => {
    const saved = view({ display: 'board', mineOnly: true, config: { version: 1, groupBy: 2, cardFields: [] } });
    api.getRecordBoardPage.mockResolvedValue({ key: 'opt_need', total: 2, cards: [card(2, 'need')], next: null });
    const w = await mountPage([saved]);
    w.findComponent(RecordBoardView).vm.$emit('loadMore', 'opt_need');
    await flushPromises();
    const body = api.getRecordBoardPage.mock.calls[0]![2] as Record<string, unknown>;
    expect(body).toMatchObject({ viewId: 9, after: '2.3f9a1c0b7e2d4a65' });
    expect(body).not.toHaveProperty('config');
  });

  it('board without a view does not send mineOnly or viewId', async () => {
    const w = await mountPage();
    await toBoard(w);
    const body = api.getRecordBoard.mock.calls.at(-1)![1] as Record<string, unknown>;
    expect(body).not.toHaveProperty('viewId');
    expect(body.mineOnly).toBeUndefined();
  });

  // ---- #503：簽核切換在看板照常可用，兩種來源（已存檢視、臨時設定）都帶進看板查詢 ----
  const approvalToggle = (w: Awaited<ReturnType<typeof mountPage>>) =>
    w.findAllComponents(quasar.QBtnToggle).find((c) => c.attributes('data-testid') === 'approval-toggle')!;

  it('keeps the approval switch across list and board, sends it to the board query, and reloads when it changes', async () => {
    const list = view({ id: 8, name: { 'zh-TW': '全部' }, isDefault: true });
    const boardView = view({ id: 9, isDefault: false, display: 'board', config: { version: 1, groupBy: 2, cardFields: [] } });
    const w = await mountPage([list, boardView], { ...schema, approvalEnabled: true });
    approvalToggle(w).vm.$emit('update:modelValue', 'pending');
    await flushPromises();
    expect(w.findComponent(ExportMenu).props('query')).toMatchObject({ approval: 'pending' });
    // 從檢視選單進已存的看板：切換不被清掉，viewId 查詢帶 approval
    w.findComponent(ViewMenu).vm.$emit('select', 9);
    await flushPromises();
    expect(w.find('[data-testid="record-board"]').exists()).toBe(true);
    expect(approvalToggle(w).props('modelValue')).toBe('pending');
    expect(api.getRecordBoard).toHaveBeenLastCalledWith('deal', expect.objectContaining({ viewId: 9, approval: 'pending' }));
    expect(w.findComponent(ExportMenu).props('query')).toMatchObject({ approval: 'pending' });
    // 在看板改切換：重新載入看板
    const before = api.getRecordBoard.mock.calls.length;
    approvalToggle(w).vm.$emit('update:modelValue', 'none');
    await flushPromises();
    expect(api.getRecordBoard.mock.calls.length).toBeGreaterThan(before);
    expect(api.getRecordBoard).toHaveBeenLastCalledWith('deal', expect.objectContaining({ viewId: 9, approval: 'none' }));
    approvalToggle(w).vm.$emit('update:modelValue', 'all');
    await flushPromises();
    expect((api.getRecordBoard.mock.calls.at(-1)![1] as Record<string, unknown>).approval).toBeUndefined();
    // 回到清單：切換仍是目前的值
    approvalToggle(w).vm.$emit('update:modelValue', 'pending');
    w.findComponent(ViewMenu).vm.$emit('select', 8);
    await flushPromises();
    expect(approvalToggle(w).props('modelValue')).toBe('pending');
  });

  it('a temporary (unsaved) board config also carries the approval switch', async () => {
    const w = await mountPage([], { ...schema, approvalEnabled: true });
    approvalToggle(w).vm.$emit('update:modelValue', 'pending');
    await flushPromises();
    await toBoard(w);
    expect(api.getRecordBoard).toHaveBeenLastCalledWith('deal', expect.objectContaining({ config: expect.anything(), approval: 'pending' }));
    expect(approvalToggle(w).props('modelValue')).toBe('pending');
  });
});

describe('ListPage 清單 → 看板 → 清單 的寬度觀察', () => {
  const dims = { avail: 784, content: 1016 };
  const observed = new Set<Element>();
  const callbacks: (() => void)[] = [];
  const proto = HTMLElement.prototype as unknown as Record<string, unknown>;
  const saved = { c: Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'clientWidth'), s: Object.getOwnPropertyDescriptor(HTMLElement.prototype, 'scrollWidth') };
  const isGrid = (e: HTMLElement) => e.classList.contains('q-table--grid');
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    observed.clear(); callbacks.length = 0;
    // 表格模式容器有左右各 1px 邊框（clientWidth 少 2），grid 沒有
    Object.defineProperty(HTMLElement.prototype, 'clientWidth', {
      configurable: true,
      get() {
        if (this.classList.contains('q-table__container')) return isGrid(this) ? dims.avail : dims.avail - 2;
        return this.classList.contains('q-table__middle') ? dims.avail - 2 : 0;
      },
    });
    Object.defineProperty(HTMLElement.prototype, 'scrollWidth', {
      configurable: true, get() { return this.classList.contains('q-table__middle') ? Math.max(dims.content, dims.avail - 2) : 0; },
    });
    vi.stubGlobal('ResizeObserver', class {
      constructor(cb: () => void) { callbacks.push(cb); }
      observe(e: Element) { observed.add(e); }
      unobserve(e: Element) { observed.delete(e); }
      disconnect() { observed.clear(); }
    });
  });
  afterEach(() => {
    if (saved.c) Object.defineProperty(HTMLElement.prototype, 'clientWidth', saved.c); else delete proto.clientWidth;
    if (saved.s) Object.defineProperty(HTMLElement.prototype, 'scrollWidth', saved.s); else delete proto.scrollWidth;
  });
  /** 只通知仍被觀察、且還在文件裡的元素（跟真的 ResizeObserver 一樣，卸載的元素不會再通知）。 */
  const resizeTo = async (avail: number) => {
    dims.avail = avail;
    if ([...observed].some((e) => e.isConnected)) callbacks.forEach((cb) => cb());
    await new Promise((r) => setTimeout(r, 60));
    await flushPromises();
  };
  const settle = async () => { await new Promise((r) => setTimeout(r, 60)); await flushPromises(); };
  const cards = (w: Wrapper) => w.find('.q-table--grid').exists();

  it('資料沒變、清單 → 看板 → 清單後，縮放視窗仍會切卡片、放寬仍會切回表格', async () => {
    Object.assign(dims, { avail: 1400, content: 1016 });
    const w = await mountPage();
    await settle();
    expect(cards(w)).toBe(false);
    await toBoard(w);
    expect(observed.size).toBe(0); // 表格卸載後不再觀察
    w.findAllComponents(quasar.QBtnToggle).find((c) => c.attributes('data-testid') === 'display-toggle')!.vm.$emit('update:modelValue', 'list');
    await settle();
    expect(w.find('.q-table').exists()).toBe(true);
    expect([...observed].every((e) => e.isConnected) && observed.size === 1).toBe(true);
    await resizeTo(784);
    expect(cards(w)).toBe(true);
    await resizeTo(1400);
    expect(cards(w)).toBe(false);
  });
});
