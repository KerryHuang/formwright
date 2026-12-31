import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { DeletedBatch } from 'src/domain/dynamic/deleted-records';
import type { ModuleSchema } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DeletedRecordsPage from './DeletedRecordsPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getModuleSchema: vi.fn(), deletedBatches: vi.fn(), deletedBatch: vi.fn(), restoreBatch: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const batch = (p: Partial<DeletedBatch> = {}): DeletedBatch => ({
  id: 5, recordId: 71, title: '報價 A', alsoDeleted: 3, deletedBy: '王小明', deletedUtc: '2026-12-01T01:00:00Z', daysLeft: 12, rowVersion: 'v1', ...p,
});
const schema = {
  key: 'quote', name: { 'zh-TW': '報價單' }, titleFieldKey: 'f_1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config: { required: false, readOnly: false } }] }],
} as unknown as ModuleSchema;

async function mountPage(rows: DeletedBatch[], failure?: object) {
  api.getModuleSchema.mockResolvedValue(schema);
  api.deletedBatches.mockResolvedValue({ items: rows, totalCount: rows.length, currentPage: 1, pagesSize: 20 });
  if (failure) api.deletedBatches.mockRejectedValue(failure);
  const router = createRouter({ history: createMemoryHistory(), routes: [
    { path: '/dynamic/:moduleKey/deleted', component: DeletedRecordsPage }, { path: '/:all(.*)*', component: { render: () => null } }] });
  await router.push('/dynamic/quote/deleted');
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(DeletedRecordsPage))) };
  const w = mount(Host, {
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router,
        createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return w;
}

describe('DeletedRecordsPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('列出標題、一併刪除筆數、刪除者與剩餘天數；沒有標題的顯示記錄編號', async () => {
    const w = await mountPage([batch(), batch({ id: 6, recordId: 72, title: null, alsoDeleted: 0 })]);
    expect(api.deletedBatches).toHaveBeenCalledWith('quote', 1, 20);
    const text = w.text();
    for (const part of ['報價單：已刪除的記錄', '報價 A', '一併刪除 3 筆', '王小明', '12 天', '記錄 #72']) expect(text).toContain(part);
    expect(text).not.toContain('一併刪除 0 筆');
  });

  it('還原成功：帶版本送出，列出沒接回的參照與看不到的筆數，並重抓清單', async () => {
    const w = await mountPage([batch()]);
    api.restoreBatch.mockResolvedValue({
      recordId: 71, moduleKey: 'quote', hiddenSkipped: 2,
      skippedRelinks: [{ recordId: 9, moduleKey: 'task-x', title: '拜訪', fieldLabel: '報價', reason: '這個欄位已經改成別的值' }],
    });
    await w.get('[data-testid="restore-5"]').trigger('click');
    await flushPromises();
    expect(api.restoreBatch).toHaveBeenCalledWith(5, 'v1');
    expect(w.get('[data-testid="restore-done"]').text()).toContain('已還原「報價 A」');
    expect(w.get('[data-testid="restore-skipped"]').text()).toContain('這個欄位已經改成別的值');
    expect(w.get('[data-testid="restore-hidden"]').text()).toContain('另有 2 筆');
    expect(w.get('[data-testid="restore-open"]').attributes('href')).toBe('/dynamic/quote/71');
    expect(api.deletedBatches).toHaveBeenCalledTimes(2);
  });

  it('還原被擋：原因與缺少的參照目標留在畫面上', async () => {
    const w = await mountPage([batch()]);
    const missing = (targetId: number, targetTitle: string) => ({ moduleKey: 'quote', recordId: 71, fieldLabel: '客戶', targetModuleKey: 'c', targetId, targetTitle });
    api.restoreBatch.mockRejectedValue({
      status: 409, message: '「客戶」指向的「甲」已刪除，請先還原它', restoreMissing: { missing: [missing(1, '甲'), missing(2, '乙')], missingTotal: 2, hiddenMissing: 0 },
    });
    await w.get('[data-testid="restore-5"]').trigger('click');
    await flushPromises();
    const text = w.get('[data-testid="restore-blocked"]').text();
    expect(text).toContain('「報價 A」不能還原');
    expect(text).toContain('請先還原它');
    expect(w.get('[data-testid="restore-missing"]').text()).toContain('乙');
    expect(w.find('[data-testid="restore-done"]').exists()).toBe(false);
  });

  it('#597 目標已清除、來源模組認不出來（API 省略 targetModuleKey）：只有一筆也列出來並說明無法判斷', async () => {
    const w = await mountPage([batch()]);
    api.restoreBatch.mockRejectedValue({ status: 409, message: '「來源明細」指向的記錄已永久清除', restoreMissing: {
      missing: [{ moduleKey: 'line', recordId: 71, fieldLabel: '來源明細', targetId: 9 }], missingTotal: 1, hiddenMissing: 0,
    } });
    await w.get('[data-testid="restore-5"]').trigger('click');
    await flushPromises();
    expect(w.get('[data-testid="restore-missing"]').text()).toBe('「來源明細」指向的「記錄 #9」（無法判斷來自哪個模組）');
  });

  it.each([
    { name: '清單超過上限、又有看不到的', listed: 2, total: 7, hidden: 3, more: '另有 2 筆', masked: '另有 3 筆你沒有權限查看' },
    { name: '看得到的只有一筆、另有看不到的', listed: 1, total: 2, hidden: 1, more: undefined, masked: '另有 1 筆你沒有權限查看' },
    { name: '全都看不到：訊息已經講了一筆', listed: 0, total: 3, hidden: 3, more: undefined, masked: '另有 2 筆你沒有權限查看' },
    { name: '只有一筆而且看不到', listed: 0, total: 1, hidden: 1, more: undefined, masked: undefined },
    { name: '只有一筆', listed: 1, total: 1, hidden: 0, more: undefined, masked: undefined },
  ])('還原被擋的筆數：$name', async ({ listed, total, hidden, more, masked }) => {
    const w = await mountPage([batch()]);
    const missing = Array.from({ length: listed }, (_, i) => (
      { moduleKey: 'quote', recordId: 71, fieldLabel: '客戶', targetModuleKey: 'c', targetId: i + 1, targetTitle: `客戶${i + 1}` }));
    api.restoreBatch.mockRejectedValue({ status: 409, message: '已刪除', restoreMissing: { missing, missingTotal: total, hiddenMissing: hidden } });
    await w.get('[data-testid="restore-5"]').trigger('click');
    await flushPromises();
    const text = (id: string) => { const el = w.find(`[data-testid="${id}"]`); return el.exists() ? el.text() : undefined; };
    expect(text('restore-missing-more')).toBe(more);
    expect(text('restore-missing-hidden')).toBe(masked);
    expect(w.find('[data-testid="restore-missing"]').exists()).toBe(!!more || !!masked);
  });

  it('唯一值被佔（400）：顯示欄位錯誤的文字', async () => {
    const w = await mountPage([batch()]);
    api.restoreBatch.mockRejectedValue({ status: 400, errors: { 'chk-1': ['統一編號不可重複'] } });
    await w.get('[data-testid="restore-5"]').trigger('click');
    await flushPromises();
    expect(w.get('[data-testid="restore-blocked"]').text()).toContain('統一編號不可重複');
  });

  it('沒有刪除權限（403）：顯示無權限說明，不顯示表格', async () => {
    const w = await mountPage([], { status: 403 });
    expect(w.find('[data-testid="deleted-table"]').exists()).toBe(false);
    expect(w.text()).not.toContain('沒有已刪除的記錄');
  });
});
