import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount, RouterLinkStub } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import type { RecordHistoryEntry } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import RecordHistory from './RecordHistory.vue';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { recordHistory: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const entry = (p: Partial<RecordHistoryEntry>): RecordHistoryEntry => ({
  id: 1, operation: 'update', fieldKey: 'f_1', fieldLabel: { 'zh-TW': '狀態' }, oldText: '草稿', newText: '已送出',
  changedUserId: 'u1', changedUserName: '王小明', changedTime: '2026-03-04T05:06:00', ...p,
});
const paged = (items: RecordHistoryEntry[], totalCount = items.length) => ({ items, totalCount, currentPage: 1, pagesSize: 20 });

async function mountHistory() {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW, 'en-US': zhTW } });
  const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const w = mount(RecordHistory, {
    props: { recordId: 7 },
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n,
        [VueQueryPlugin, { queryClient: client }]],
      stubs: { RouterLink: RouterLinkStub },
    },
  });
  await flushPromises();
  return { w, i18n, client };
}

describe('RecordHistory', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('lists entries newest first with field label, old → new, user and time', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 2, changedTime: '2026-03-04T05:06:00' }),
      entry({ id: 1, fieldLabel: { 'zh-TW': '備註' }, oldText: 'a', newText: 'b', changedTime: '2026-03-01T00:00:00' }),
    ]));
    const { w } = await mountHistory();
    expect(api.recordHistory).toHaveBeenCalledWith(7, 1, 20, 'zh-TW');
    const rows = w.findAll('tbody tr');
    expect(rows).toHaveLength(2);
    const t = rows[0]!.text();
    expect(t).toContain('2026-03-04 05:06');
    expect(t).toContain('王小明');
    expect(t).toContain('狀態');
    expect(t).toContain('草稿');
    expect(t).toContain('已送出');
    expect(rows[1]!.text()).toContain('備註');
    expect(w.text()).toContain('歷程');
  });

  it('shows the system cause and the trigger document; a hidden trigger is not named (s2e §4.9)', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 3, cause: 'autoTransition', trigger: { readable: true, moduleKey: 'shipment', moduleName: { 'zh-TW': '出貨單' }, recordId: 9, title: 'SH-001' } }),
      entry({ id: 2, cause: 'autoTransition', trigger: { readable: false } }),
      entry({ id: 1, cause: 'appReopen', trigger: null }),
    ]));
    const { w } = await mountHistory();
    const causes = w.findAll('[data-testid="history-cause"]').map((x) => x.text());
    expect(causes).toEqual([
      '系統依數量自動轉移（觸發：出貨單 SH-001）',
      '系統依數量自動轉移（觸發：另一張你無權檢視的單據）',
      '積木包重開時重算',
    ]);
    // 可讀的觸發單據做成連結；無權檢視的只顯示遮蔽文字、不給連結（審查 8）
    const links = w.findAllComponents(RouterLinkStub);
    expect(links).toHaveLength(1);
    expect(links[0]!.props('to')).toBe('/dynamic/shipment/9');
    expect(links[0]!.text()).toBe('出貨單 SH-001');
  });

  it('names a reference cleared because its target was deleted (s4p5 §10.6)', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({ id: 1, cause: 'refCleared', trigger: null })]));
    const { w } = await mountHistory();
    expect(w.get('[data-testid="history-cause"]').text()).toBe('所指的記錄刪除，系統清空參照');
  });

  // 來源刪除時、還原後沒有權限都看不到（後端回 readable: false）；還原後看得到的人才有連結
  it.each([
    ['來源已刪除', { readable: false }, '所指的記錄刪除，系統清空參照（觸發：另一張你無權檢視的單據）', 0],
    ['來源還原後', { readable: true, moduleKey: 'order', moduleName: { 'zh-TW': '訂單' }, recordId: 7, title: 'SO-007' }, '所指的記錄刪除，系統清空參照（觸發：訂單 SO-007）', 1],
    ['來源還原後仍無權限', { readable: false }, '所指的記錄刪除，系統清空參照（觸發：另一張你無權檢視的單據）', 0],
  ] as const)('refCleared 的來源：%s', async (_, trigger, text, links) => {
    api.recordHistory.mockResolvedValue(paged([entry({ id: 1, cause: 'refCleared', trigger })]));
    const { w } = await mountHistory();
    expect(w.get('[data-testid="history-cause"]').text()).toBe(text);
    expect(w.findAllComponents(RouterLinkStub)).toHaveLength(links);
  });

  it('wraps a long cause in the desktop table instead of scrolling sideways (審查 8)', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 1, cause: 'autoTransition', trigger: { readable: true, moduleKey: 'shipment', moduleName: { 'zh-TW': '出貨單' }, recordId: 9, title: 'X'.repeat(200) } }),
    ]));
    const { w } = await mountHistory();
    const cause = w.find('[data-testid="history-cause"]');
    expect(cause.attributes('style') ?? '').toContain('overflow-wrap: anywhere');
    expect(cause.attributes('style') ?? '').toContain('white-space: normal');
  });

  it('補連動的註記列寫成「補連動：事件名稱」，不另標來由（s2e §4.14）', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 3, operation: 'note', fieldKey: undefined, fieldLabel: undefined, oldText: undefined, newText: '訂單確認建工令', cause: 'catchUp' }),
    ]));
    const { w } = await mountHistory();
    const row = w.findAll('tbody tr')[0]!;
    expect(row.text()).toContain('補連動：訂單確認建工令');
    expect(row.find('[data-testid="history-cause"]').exists()).toBe(false);
  });

  it('變更期間的列標「第 N 次變更」，調和的來由寫「訂單變更自動調整」（s2f §4.7、§6.3）', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 2, amendmentSeq: 2, cause: 'amend' }),
      entry({ id: 1 }),
    ]));
    const { w } = await mountHistory();
    const marks = w.findAll('[data-testid="history-amendment"]');
    expect(marks).toHaveLength(1);
    expect(marks[0]!.text()).toBe('第 2 次變更');
    expect(w.find('[data-testid="history-cause"]').text()).toBe('訂單變更自動調整');
  });

  it('人員調動帶動的部門更新，來由寫「依組織異動更新」（hr1a fromUser follow）', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({ id: 1, cause: 'orgSync' })]));
    const { w } = await mountHistory();
    expect(w.find('[data-testid="history-cause"]').text()).toBe('依組織異動更新');
  });

  it('shows create and delete as sentences, not as field rows', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 2, operation: 'delete', fieldKey: undefined, fieldLabel: undefined, oldText: undefined, newText: undefined }),
      entry({ id: 1, operation: 'create', fieldKey: undefined, fieldLabel: undefined, oldText: undefined, newText: undefined }),
    ]));
    const { w } = await mountHistory();
    const rows = w.findAll('tbody tr');
    expect(rows[0]!.text()).toContain('刪除了這筆記錄');
    expect(rows[1]!.text()).toContain('建立了這筆記錄');
  });

  it('prefixes detail-row entries with the detail module and row title', async () => {
    const detail = { moduleKey: 'line', moduleName: { 'zh-TW': '明細' }, recordId: 11, title: '品名 A' };
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 2, fieldLabel: { 'zh-TW': '數量' }, detail }),
      entry({ id: 1, fieldLabel: { 'zh-TW': '數量' }, detail: { ...detail, title: '' } }),
    ]));
    const { w } = await mountHistory();
    const rows = w.findAll('tbody tr');
    expect(rows[0]!.text()).toContain('明細 › 品名 A：數量');
    expect(rows[1]!.text()).toContain('明細：數量');
    expect(rows[1]!.text()).not.toContain('›');
  });

  it('prefixes detail-row create and delete with the detail module and row title', async () => {
    const detail = { moduleKey: 'line', moduleName: { 'zh-TW': '明細' }, recordId: 11, title: '品名 A' };
    const none = { fieldKey: undefined, fieldLabel: undefined, oldText: undefined, newText: undefined };
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 2, operation: 'delete', ...none, detail }),
      entry({ id: 1, operation: 'create', ...none, detail }),
    ]));
    const { w } = await mountHistory();
    const rows = w.findAll('tbody tr');
    expect(rows[0]!.text()).toContain('明細 › 品名 A：刪除了這筆記錄');
    expect(rows[1]!.text()).toContain('明細 › 品名 A：建立了這筆記錄');
  });

  it('marks AI (MCP) writes next to the user name; screen writes and old rows without a channel are not marked', async () => {
    api.recordHistory.mockResolvedValue(paged([
      entry({ id: 3, channel: 'mcp' }),
      entry({ id: 2, channel: 'ui' }),
      entry({ id: 1, channel: null }),
    ]));
    const { w } = await mountHistory();
    const rows = w.findAll('tbody tr');
    const mark = rows[0]!.get('[data-testid="history-via-ai"]');
    expect(mark.text()).toBe(zhTW.dynamic.history.viaAi);
    expect(mark.attributes('aria-label')).toBe(zhTW.dynamic.history.viaAiHint);
    expect(rows[0]!.findAll('td')[1]!.text()).toContain('王小明');
    expect(rows[1]!.find('[data-testid="history-via-ai"]').exists()).toBe(false);
    expect(rows[2]!.find('[data-testid="history-via-ai"]').exists()).toBe(false);
  });

  it('shows empty state', async () => {
    api.recordHistory.mockResolvedValue(paged([]));
    const { w } = await mountHistory();
    const empty = w.get('[data-testid="empty-state"]');
    expect(empty.text()).toContain('還沒有變更紀錄。');
    expect(empty.text()).toContain('這筆資料之後的新增、修改、刪除都會記在這裡。');
    expect(empty.find('button').exists()).toBe(false);
    expect(w.text()).not.toContain('warning');
  });

  it('does not claim there is no history while loading or after a failed load', async () => {
    api.recordHistory.mockReturnValue(new Promise(() => {}));
    const loading = await mountHistory();
    expect(loading.w.find('[data-testid="empty-state"]').exists()).toBe(false);
    expect(loading.w.text()).toContain(zhTW.designer.loading);
    api.recordHistory.mockRejectedValue({ status: 500 });
    const failed = await mountHistory();
    expect(failed.w.find('[data-testid="empty-state"]').exists()).toBe(false);
    expect(failed.w.text()).toContain(zhTW.dynamic.loadFailed);
  });

  it('switching locale on an empty history shows loading, not the empty state, until the new answer arrives', async () => {
    api.recordHistory.mockResolvedValue(paged([]));
    const { w, i18n } = await mountHistory();
    expect(w.find('[data-testid="empty-state"]').exists()).toBe(true);
    let answer!: (v: ReturnType<typeof paged>) => void;
    api.recordHistory.mockReturnValue(new Promise((r) => { answer = r; }));
    i18n.global.locale.value = 'en-US';
    await flushPromises();
    expect(w.find('[data-testid="empty-state"]').exists()).toBe(false);
    expect(w.text()).toContain(zhTW.designer.loading);
    answer(paged([]));
    await flushPromises();
    expect(w.find('[data-testid="empty-state"]').exists()).toBe(true);
  });

  it('a background refetch of the same empty history keeps the empty state (no loading flash)', async () => {
    api.recordHistory.mockResolvedValue(paged([]));
    const { w, client } = await mountHistory();
    expect(w.find('[data-testid="empty-state"]').exists()).toBe(true);
    let answer!: (v: ReturnType<typeof paged>) => void;
    api.recordHistory.mockReturnValue(new Promise((r) => { answer = r; }));
    void client.invalidateQueries();
    await flushPromises();
    expect(api.recordHistory).toHaveBeenCalledTimes(2);
    expect(w.find('[data-testid="empty-state"]').exists()).toBe(true);
    expect(w.text()).not.toContain(zhTW.designer.loading);
    answer(paged([]));
    await flushPromises();
  });

  it('pages with q-pagination when total exceeds the page size', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({})], 45));
    const { w } = await mountHistory();
    await w.findAll('.q-pagination button').find((b) => b.text() === '2')!.trigger('click');
    await flushPromises();
    expect(api.recordHistory).toHaveBeenCalledWith(7, 2, 20, 'zh-TW');
  });

  it('goes back to page 1 when the record changes', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({})], 45));
    const { w } = await mountHistory();
    await w.findAll('.q-pagination button').find((b) => b.text() === '2')!.trigger('click');
    await flushPromises();
    await w.setProps({ recordId: 8 });
    await flushPromises();
    expect(api.recordHistory).toHaveBeenLastCalledWith(8, 1, 20, 'zh-TW');
    expect(api.recordHistory).not.toHaveBeenCalledWith(8, 2, 20, 'zh-TW');
  });

  it('換頁時先墊這筆記錄的上一頁；換到另一筆記錄就不墊，列與頁數都不顯示', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({})], 45));
    const { w } = await mountHistory();
    api.recordHistory.mockReturnValue(new Promise(() => {}));
    await w.findAll('.q-pagination button').find((b) => b.text() === '2')!.trigger('click');
    await flushPromises();
    expect(w.findAll('[data-testid="history-row"]')).toHaveLength(1);
    await w.setProps({ recordId: 8 });
    await flushPromises();
    expect(w.findAll('[data-testid="history-row"]')).toHaveLength(0);
    expect(w.find('.q-pagination').exists()).toBe(false);
    expect(w.text()).toContain(zhTW.designer.loading);
  });

  it('重抓被拒就收掉歷程，之後 500 也不放回來；再次成功才恢復', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({})], 45));
    const { w, client } = await mountHistory();
    for (const status of [403, 500]) {
      api.recordHistory.mockRejectedValue({ status });
      await client.refetchQueries();
      await flushPromises();
      expect(w.findAll('[data-testid="history-row"]'), String(status)).toHaveLength(0);
      expect(w.find('.q-pagination').exists()).toBe(false);
      expect(w.text()).toContain(zhTW.dynamic.loadFailed);
    }
    api.recordHistory.mockResolvedValue(paged([entry({})], 45));
    await client.refetchQueries();
    await flushPromises();
    expect(w.findAll('[data-testid="history-row"]')).toHaveLength(1);
  });

  it('no pagination when everything fits one page', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({})], 5));
    const { w } = await mountHistory();
    expect(w.find('.q-pagination').exists()).toBe(false);
  });

  it('refetches when the locale changes', async () => {
    api.recordHistory.mockResolvedValue(paged([entry({})]));
    const { i18n } = await mountHistory();
    i18n.global.locale.value = 'en-US';
    await flushPromises();
    expect(api.recordHistory).toHaveBeenLastCalledWith(7, 1, 20, 'en-US');
  });

  describe('phone width', () => {
    // Quasar 第一次安裝時會依視窗寬度重設 Screen；先掛一次，之後的 lt.sm 才不會被蓋掉
    beforeEach(async () => {
      api.recordHistory.mockResolvedValue(paged([]));
      (await mountHistory()).w.unmount();
      quasar.Screen.lt.sm = true;
    });
    afterEach(() => { quasar.Screen.lt.sm = false; });

    it('shows each entry as a card with field, before, after, user and time, and no table rows', async () => {
      api.recordHistory.mockResolvedValue(paged([
        entry({ id: 2 }),
        entry({ id: 1, operation: 'create', fieldKey: undefined, fieldLabel: undefined, oldText: undefined, newText: undefined }),
      ]));
      const { w } = await mountHistory();
      expect(w.find('table').exists()).toBe(false);
      const cards = w.findAll('[data-testid="history-row"]');
      expect(cards).toHaveLength(2);
      const text = cards[0]!.text();
      for (const part of ['狀態', '修改前', '草稿', '修改後', '已送出', '王小明', '2026-03-04 05:06']) expect(text).toContain(part);
      expect(cards[1]!.text()).toContain('建立了這筆記錄');
      expect(cards[1]!.text()).not.toContain('修改前');
    });

    it('marks AI writes on the card next to the user and time', async () => {
      api.recordHistory.mockResolvedValue(paged([entry({ id: 2, channel: 'mcp' }), entry({ id: 1, channel: 'ui' })]));
      const { w } = await mountHistory();
      const cards = w.findAll('[data-testid="history-row"]');
      expect(cards[0]!.get('[data-testid="history-via-ai"]').text()).toBe(zhTW.dynamic.history.viaAi);
      expect(cards[1]!.find('[data-testid="history-via-ai"]').exists()).toBe(false);
    });

    it('keeps the empty state', async () => {
      api.recordHistory.mockResolvedValue(paged([]));
      const { w } = await mountHistory();
      expect(w.find('[data-testid="empty-state"]').exists()).toBe(true);
    });
  });
});
