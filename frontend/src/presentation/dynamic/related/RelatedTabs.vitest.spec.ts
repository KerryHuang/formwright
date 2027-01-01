import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { DynamicRecord, ModuleSchema, RelatedTab, SchemaField } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import RelatedTabs from './RelatedTabs.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { related: vi.fn(), relatedPaged: vi.fn(), getModuleSchema: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const tab = (fieldId: number, canAdd: boolean): RelatedTab => ({
  fieldId, fieldKey: `f_${fieldId}`, fieldLabel: { 'zh-TW': `客戶${fieldId}` }, moduleKey: `src${fieldId}`, moduleName: { 'zh-TW': `訂單${fieldId}` }, canAdd,
});
const rec = (id: number): DynamicRecord => ({ id, moduleKey: 'src1', title: `單${id}`, values: {}, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '2026-01-02T03:04:00', rowVersion: 'v', references: {}, hostKey: null });
const paged = (items: DynamicRecord[], totalCount = items.length) => ({ items, totalCount, currentPage: 1, pagesSize: 10 });

const field = (id: number, key: string, label: string, o: Partial<SchemaField> & { showInList?: boolean } = {}): SchemaField => {
  const { showInList = true, ...rest } = o;
  return {
    id, key, type: 'text', label: { 'zh-TW': label }, options: [],
    config: { required: false, readOnly: false, showInList, isFilterable: true, isSortable: true }, ...rest,
  };
};
/** 來源模組「拜訪」：標題 subject、指回目標的 f_1、備註、沒勾列表顯示的內部欄。 */
const visitFields = [field(10, 'subject', '主旨'), field(1, 'f_1', '客戶', { type: 'reference' }), field(11, 'note', '備註'), field(12, 'inner', '內部', { showInList: false })];
const schemaOf = (key: string, fields = visitFields, o: Partial<ModuleSchema> = {}): ModuleSchema => ({
  key, programCode: 'DYN', name: { 'zh-TW': '拜訪' }, titleFieldKey: 'subject', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields }], ...o,
});
const useSchema = (fields = visitFields, o: Partial<ModuleSchema> = {}) =>
  api.getModuleSchema.mockImplementation(async (key) => schemaOf(key, fields, o));

type Wrapper = Awaited<ReturnType<typeof mountTabs>>;
const headers = (w: Wrapper) => w.findAll('thead tr:first-child th').map((th) => th.text());
const cells = (w: Wrapper) => w.get('tr[data-testid="related-row"]').findAll('td').map((td) => td.text());

let router: ReturnType<typeof createRouter>;
async function mountTabs(queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } })) {
  router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
  await router.push('/');
  const w = mount(RelatedTabs, {
    props: { recordId: 7 },
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], router,
        createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient }]],
    },
  });
  await flushPromises();
  return w;
}

describe('RelatedTabs', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.relatedPaged.mockResolvedValue(paged([rec(1)]));
    useSchema();
  });

  it('renders one tab per related field with module and field label', async () => {
    api.related.mockResolvedValue([tab(1, true), tab(2, true)]);
    const w = await mountTabs();
    expect(w.find('[data-testid="related-tab-1"]').text()).toContain('訂單1 · 客戶1');
    expect(w.find('[data-testid="related-tab-2"]').text()).toContain('訂單2 · 客戶2');
  });

  // #175：分頁多時在窄畫面左右滑動，兩側要有箭頭讓人看得出來（手機也要）
  it('shows scroll arrows outside the tab row, also on mobile', async () => {
    api.related.mockResolvedValue([tab(1, true), tab(2, true)]);
    const w = await mountTabs();
    expect(w.find('.q-tabs').classes()).toEqual(expect.arrayContaining(['q-tabs__arrows--outside', 'q-tabs--mobile-with-arrows']));
  });

  it('tab lists source records with paging', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    api.relatedPaged.mockResolvedValue(paged([rec(1), rec(2)], 25));
    const w = await mountTabs();
    expect(api.relatedPaged).toHaveBeenCalledWith(7, 1, 1, 10);
    const rows = w.findAll('[data-testid="related-row"]');
    expect(rows).toHaveLength(2);
    expect(rows[0]!.text()).toContain('單1');
    await w.findAll('.q-pagination button').find((b) => b.text() === '2')!.trigger('click');
    await flushPromises();
    expect(api.relatedPaged).toHaveBeenCalledWith(7, 1, 2, 10);
  });

  it('row with hidden title shows the record id', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(3), title: '' }]));
    const w = await mountTabs();
    expect(w.find('[data-testid="related-row"]').text()).toContain('#3');
  });

  it('add button navigates with prefill when canAdd', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    const w = await mountTabs();
    expect(w.find('[data-testid="related-add"]').attributes('href')).toBe('/dynamic/src1/new?prefill=f_1:7');
  });

  it('no add button when canAdd false', async () => {
    api.related.mockResolvedValue([tab(1, false)]);
    const w = await mountTabs();
    expect(w.find('[data-testid="related-add"]').exists()).toBe(false);
  });

  it.each([['click', {}], ['keydown', { key: 'Enter' }]])('a table row opens the source record on %s', async (event, options) => {
    api.related.mockResolvedValue([tab(1, true)]);
    const w = await mountTabs();
    const row = w.get('tr[data-testid="related-row"]');
    expect(row.attributes('tabindex')).toBe('0');
    expect(row.classes()).toContain('row-clickable');
    await row.trigger(event, options);
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/dynamic/src1/1');
  });

  // 標題是真正的連結：可以中鍵、Ctrl 點開新分頁
  it('the title cell is a real link that does not also trigger the row', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), title: '' }]));
    const w = await mountTabs();
    const link = w.get('tr[data-testid="related-row"] td a');
    expect(link.attributes('href')).toBe('/dynamic/src1/1');
    expect(link.text()).toBe('#1');
    const push = vi.spyOn(router, 'push');
    // Ctrl 點：交給瀏覽器開新分頁，這一頁不能跟著換
    await link.trigger('click', { ctrlKey: true });
    await flushPromises();
    expect(push).not.toHaveBeenCalled();
    expect(router.currentRoute.value.fullPath).toBe('/');
    await link.trigger('click');
    await flushPromises();
    expect(push).toHaveBeenCalledTimes(1);
    expect(router.currentRoute.value.fullPath).toBe('/dynamic/src1/1');
  });

  // #180 RTC-01：欄是「標題、列表顯示的欄、修改時間」，扣掉標題欄位與指回目標的參照欄位
  it('shows the show-in-list fields without the title field and the field pointing back', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), values: { subject: '單1', f_1: 7, note: '初訪', inner: '不列' } }]));
    const w = await mountTabs();
    expect(api.getModuleSchema).toHaveBeenCalledWith('src1');
    expect(headers(w)).toEqual(['主旨', '備註', '修改時間']);
    expect(cells(w)).toEqual(['單1', '初訪', '2026-01-02 03:04']);
    expect(w.find('thead th.sortable').exists()).toBe(false);
  });

  it('another reference field of the same source module stays listed', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([...visitFields, field(13, 'other', '轉介客戶', { type: 'reference' })]);
    const w = await mountTabs();
    expect(headers(w)).toEqual(['主旨', '備註', '轉介客戶', '修改時間']);
  });

  it('switching tabs uses the other source module columns and never mixes in the previous rows', async () => {
    api.related.mockResolvedValue([tab(1, false), tab(2, false)]);
    api.getModuleSchema.mockImplementation(async (key) =>
      schemaOf(key, key === 'src1' ? visitFields : [field(20, 'subject', '單號'), field(21, 'qty', '數量', { type: 'integer' })]));
    const w = await mountTabs();
    api.relatedPaged.mockReturnValue(new Promise(() => {}));
    await w.get('[data-testid="related-tab-2"]').trigger('click');
    await flushPromises();
    expect(headers(w)).toEqual(['單號', '數量', '修改時間']);
    expect(w.find('[data-testid="related-row"]').exists()).toBe(false);
  });

  // 同一來源模組兩個參照欄位都指向這筆（例如品質異常的品項、往來對象）：換分頁就是換關聯
  it('switching to another field of the same source module shows neither the previous rows nor their total', async () => {
    api.related.mockResolvedValue([tab(1, false), { ...tab(2, false), moduleKey: 'src1' }]);
    api.relatedPaged.mockResolvedValue(paged([rec(1)], 25));
    const w = await mountTabs();
    expect(w.find('[data-testid="related-pagination"]').exists()).toBe(true);
    api.relatedPaged.mockReturnValue(new Promise(() => {}));
    await w.get('[data-testid="related-tab-2"]').trigger('click');
    await flushPromises();
    expect(api.relatedPaged).toHaveBeenLastCalledWith(7, 2, 1, 10);
    expect(w.find('[data-testid="related-row"]').exists()).toBe(false);
    expect(w.find('[data-testid="related-pagination"]').exists()).toBe(false);
  });

  it('another record shows neither the previous rows nor their total', async () => {
    api.related.mockResolvedValue([tab(1, false)]);
    api.relatedPaged.mockResolvedValue(paged([rec(1)], 25));
    const w = await mountTabs();
    api.relatedPaged.mockReturnValue(new Promise(() => {}));
    await w.setProps({ recordId: 8 });
    await flushPromises();
    expect(w.find('[data-testid="related-row"]').exists()).toBe(false);
    expect(w.find('[data-testid="related-pagination"]').exists()).toBe(false);
  });

  it('paging inside one relation keeps the previous rows and total until the next page arrives', async () => {
    api.related.mockResolvedValue([tab(1, false)]);
    api.relatedPaged.mockResolvedValue(paged([rec(1)], 25));
    const w = await mountTabs();
    api.relatedPaged.mockReturnValue(new Promise(() => {}));
    await w.findAll('.q-pagination button').find((b) => b.text() === '2')!.trigger('click');
    await flushPromises();
    expect(w.findAll('[data-testid="related-row"]')).toHaveLength(1);
    expect(w.find('[data-testid="related-pagination"]').exists()).toBe(true);
  });

  it('重抓被拒就收掉關聯的列與頁數，之後 500 也不放回來；再次成功才恢復', async () => {
    api.related.mockResolvedValue([tab(1, false)]);
    api.relatedPaged.mockResolvedValue(paged([rec(1)], 25));
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    const w = await mountTabs(client);
    for (const status of [403, 500]) {
      api.relatedPaged.mockRejectedValue({ status });
      await client.refetchQueries();
      await flushPromises();
      expect(w.findAll('[data-testid="related-row"]'), String(status)).toHaveLength(0);
      expect(w.find('[data-testid="related-pagination"]').exists()).toBe(false);
      expect(w.text()).toContain(zhTW.dynamic.loadFailed);
    }
    api.relatedPaged.mockResolvedValue(paged([rec(1)], 25));
    await client.refetchQueries();
    await flushPromises();
    expect(w.findAll('[data-testid="related-row"]')).toHaveLength(1);
  });

  // 複審必修：換頁還沒回來就換關聯，TanStack 會直接沿用前一個 placeholder，不再比對關聯
  it.each([
    ['another field of the same source module', async (w: Awaited<ReturnType<typeof mountTabs>>) => w.get('[data-testid="related-tab-2"]').trigger('click')],
    ['another record', async (w: Awaited<ReturnType<typeof mountTabs>>) => w.setProps({ recordId: 8 })],
  ])('paging then switching to %s before the page arrives shows neither the previous rows nor their total', async (_label, switchTo) => {
    api.related.mockResolvedValue([tab(1, false), { ...tab(2, false), moduleKey: 'src1' }]);
    api.relatedPaged.mockResolvedValue(paged([rec(1)], 25));
    const w = await mountTabs();
    api.relatedPaged.mockReturnValue(new Promise(() => {}));
    await w.findAll('.q-pagination button').find((b) => b.text() === '2')!.trigger('click');
    await flushPromises();
    expect(w.findAll('[data-testid="related-row"]')).toHaveLength(1);
    await switchTo(w);
    await flushPromises();
    expect(w.find('[data-testid="related-row"]').exists()).toBe(false);
    expect(w.find('[data-testid="related-pagination"]').exists()).toBe(false);
  });

  it('numbers are right aligned and the autonumber title uses the code font', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(10, 'subject', '單號', { type: 'autonumber' }), field(21, 'qty', '數量', { type: 'integer' })]);
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), values: { qty: 3 } }]));
    const w = await mountTabs();
    const tds = w.get('tr[data-testid="related-row"]').findAll('td');
    expect(tds[0]!.classes()).toContain('code');
    expect(tds[1]!.classes()).toEqual(expect.arrayContaining(['text-right', 'cell-code']));
  });

  // RTC-04（畫面）：表單結構沒有看不到的欄位，就不出欄
  it('only draws columns the schema returns', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(10, 'subject', '主旨'), field(11, 'note', '備註')]);
    const w = await mountTabs();
    expect(headers(w)).toEqual(['主旨', '備註', '修改時間']);
  });

  // RTC-05（畫面）
  it('a hidden title shows the record id and the other columns still work', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(11, 'note', '備註')], { titleFieldKey: null });
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(3), title: '', values: { note: '初訪' } }]));
    const w = await mountTabs();
    expect(headers(w)).toEqual([zhTW.dynamic.titleColumn, '備註', '修改時間']);
    expect(cells(w).slice(0, 2)).toEqual(['#3', '初訪']);
  });

  // RTC-06（畫面）
  it.each([
    ['restricted', zhTW.dynamic.reference.restricted],
    ['missing', zhTW.dynamic.reference.missing],
  ] as const)('a %s reference shows its text, not a link', async (state, text) => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(10, 'subject', '主旨'), field(13, 'owner', '負責人', { type: 'reference', reference: { kind: 'module', key: 'emp' } as never })]);
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), values: { owner: 5 }, references: { owner: { key: '5', title: null, state } } }]));
    const w = await mountTabs();
    expect(cells(w)[1]).toBe(text);
    expect(w.findAll('tr[data-testid="related-row"] td')[1]!.find('a').exists()).toBe(false);
  });

  it('a visible reference shows its title as plain text', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(10, 'subject', '主旨'), field(13, 'owner', '負責人', { type: 'reference', reference: { kind: 'module', key: 'emp' } as never })]);
    api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), values: { owner: 5 }, references: { owner: { key: '5', title: '王小明', state: 'ok' } } }]));
    const w = await mountTabs();
    expect(cells(w)[1]).toBe('王小明');
    expect(w.findAll('tr[data-testid="related-row"] td')[1]!.find('a').exists()).toBe(false);
  });

  const statusSchema = () => useSchema(
    [field(10, 'subject', '主旨'), field(14, 'status', '狀態', { type: 'enum', options: [{ value: 'draft', label: { 'zh-TW': '草稿' }, sequence: 1, active: true }] as never }),
      field(15, 'site', '網址', { type: 'url' })],
    { workflow: { statusFieldKey: 'status', initialState: 'draft', states: [] } as never },
  );
  const statusRow = { ...rec(1), values: { status: 'draft', site: 'https://example.com' } };

  it('the workflow status and url cells look like the list page', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    statusSchema();
    api.relatedPaged.mockResolvedValue(paged([statusRow]));
    const w = await mountTabs();
    const row = w.get('tr[data-testid="related-row"]');
    expect(row.get('[data-testid="status-chip"]').text()).toBe('草稿');
    expect(row.get('a[target="_blank"]').attributes('href')).toBe('https://example.com');
  });

  // RTC-10 與 D-08
  it('with nothing else to list only the title and modified time columns are left', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(10, 'subject', '主旨'), field(1, 'f_1', '客戶', { type: 'reference', showInList: false })]);
    const w = await mountTabs();
    expect(headers(w)).toEqual(['主旨', '修改時間']);
    expect(w.find('[data-testid="related-add"]').exists()).toBe(true);
  });

  it.each([[403], [500]])('a schema request failing with %s falls back to title and modified time without a banner', async (status) => {
    api.related.mockResolvedValue([tab(1, true)]);
    api.getModuleSchema.mockRejectedValue({ status });
    // 5xx 會重試：測試的 QueryClient 預設不重試，但這個查詢自帶 retry
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const w = await mountTabs();
    await vi.advanceTimersByTimeAsync(10_000);
    await flushPromises();
    vi.useRealTimers();
    expect(headers(w)).toEqual([zhTW.dynamic.titleColumn, '修改時間']);
    expect(cells(w)).toEqual(['單1', '2026-01-02 03:04']);
    expect(w.find('.q-banner').exists()).toBe(false);
    expect(w.find('.text-negative').exists()).toBe(false);
  });

  it('long text can wrap inside its cell; numbers and times are not broken apart', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    useSchema([field(10, 'subject', '主旨'), field(11, 'note', '備註'), field(21, 'qty', '數量', { type: 'integer' })]);
    const w = await mountTabs();
    const wraps = w.get('tr[data-testid="related-row"]').findAll('td').map((td) => (td.element as HTMLElement).style.overflowWrap);
    expect(wraps).toEqual(['anywhere', 'anywhere', '', '']);
  });

  // D-08：曾經載入成功、重抓失敗時查詢還留著舊資料，不能拿來畫欄（權限可能已收回）
  it.each([['403', { status: 403 }], ['a network error', new Error('offline')]])(
    'a schema refetch failing with %s drops the cached columns', async (_name, error) => {
      api.related.mockResolvedValue([tab(1, true)]);
      api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), values: { note: '初訪' } }]));
      const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
      const w = await mountTabs(queryClient);
      expect(headers(w)).toEqual(['主旨', '備註', '修改時間']);
      api.getModuleSchema.mockRejectedValue(error);
      vi.useFakeTimers({ shouldAdvanceTime: true });
      void queryClient.invalidateQueries({ queryKey: ['schema'] });
      // 網路錯誤會重試三次才算失敗
      await vi.advanceTimersByTimeAsync(10_000);
      await flushPromises();
      vi.useRealTimers();
      expect(headers(w)).toEqual([zhTW.dynamic.titleColumn, '修改時間']);
      expect(cells(w)).toEqual(['單1', '2026-01-02 03:04']);
      expect(w.find('.text-negative').exists()).toBe(false);

      useSchema();
      await queryClient.invalidateQueries({ queryKey: ['schema'] });
      await flushPromises();
      expect(headers(w)).toEqual(['主旨', '備註', '修改時間']);
    });

  it('shows the empty text when no record refers here', async () => {
    api.related.mockResolvedValue([tab(1, true)]);
    api.relatedPaged.mockResolvedValue(paged([]));
    const w = await mountTabs();
    expect(w.get('[data-testid="related-tabs"]').text()).toContain(zhTW.dynamic.related.empty);
  });

  describe('on a phone', () => {
    const resize = async (width: number) => {
      window.innerWidth = width;
      window.dispatchEvent(new Event('resize'));
      await new Promise((r) => setTimeout(r, 150));
      await flushPromises();
    };
    afterEach(() => resize(1366));

    // RTC-07
    it('each record is a card: title and status in the header, labelled values below, empty ones left out', async () => {
      api.related.mockResolvedValue([tab(1, true)]);
      useSchema(
        [field(10, 'subject', '主旨'), field(1, 'f_1', '客戶', { type: 'reference' }), field(11, 'note', '備註'), field(16, 'empty', '空欄'),
          field(14, 'status', '狀態', { type: 'enum', options: [{ value: 'draft', label: { 'zh-TW': '草稿' }, sequence: 1, active: true }] as never })],
        { workflow: { statusFieldKey: 'status', initialState: 'draft', states: [] } as never },
      );
      api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), values: { note: '初訪', empty: '', status: 'draft', f_1: 7 } }]));
      const w = await mountTabs();
      await resize(390);
      expect(w.find('table').exists()).toBe(false);
      const card = w.get('[data-testid="related-card-1"]');
      const header = card.get('[data-testid="related-card-header"]');
      expect(header.text()).toContain('單1');
      expect(header.get('[data-testid="status-chip"]').text()).toBe('草稿');
      const body = card.get('[data-testid="related-card-fields"]').text();
      expect(body).toContain('備註');
      expect(body).toContain('初訪');
      expect(body).toContain('修改時間');
      for (const absent of ['主旨', '客戶', '空欄', '狀態']) expect(body).not.toContain(absent);
    });

    it.each([['click', {}], ['keydown', { key: 'Enter' }], ['keydown', { key: ' ' }]])('a card opens the record on %s', async (event, options) => {
      api.related.mockResolvedValue([tab(1, true)]);
      api.relatedPaged.mockResolvedValue(paged([{ ...rec(1), title: '' }]));
      const w = await mountTabs();
      await resize(390);
      const card = w.get('[data-testid="related-row"]');
      expect(card.attributes('role')).toBe('link');
      expect(card.attributes('tabindex')).toBe('0');
      expect(card.attributes('aria-label')).toBe('#1');
      await card.trigger(event, options);
      await flushPromises();
      expect(router.currentRoute.value.fullPath).toBe('/dynamic/src1/1');
    });
  });

  it('renders nothing when no tabs', async () => {
    api.related.mockResolvedValue([]);
    const w = await mountTabs();
    expect(w.find('[data-testid="related-tabs"]').exists()).toBe(false);
  });
});
