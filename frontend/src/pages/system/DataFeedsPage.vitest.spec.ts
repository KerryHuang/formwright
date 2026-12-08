import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import type { DataFeed } from 'src/domain/dynamic/data-feed-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { mockHttp, type Call } from 'src/test-utils/mock-http';
import DataFeedsPage from './DataFeedsPage.vue';

let calls: Call[];
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const feed = (o: Partial<DataFeed> = {}): DataFeed => ({
  key: 'test-fx.test-rates', appKey: 'test-fx', code: 'test-rates', provider: 'bot-fx', moduleKey: 'fx-rate', moduleName: '匯率',
  enabled: true, runHour: 10, pick: 'previousClose', lastStartedUtc: '2026-12-05T02:05:00Z', lastFinishedUtc: '2026-12-05T02:05:03Z',
  result: 'succeeded', written: 2, skipped: 1, skipReasons: ['「USD／spot-buy／2026-12-04」是人工輸入或改過的，不覆蓋'], error: null,
  consecutiveFailures: 0, canRun: true, ...o,
});

async function mountPage(list: DataFeed[], ran?: DataFeed) {
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('admin');
  calls = mockHttp((c) => {
    if (c.url === '/ops/data-feeds' && c.method === 'get') return list;
    if (c.url.endsWith('/run') && c.method === 'post') return ran ?? list[0];
    return {};
  });
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(DataFeedsPage))) };
  const w = mount(Host, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], pinia, i18n, [VueQueryPlugin, { queryClient: qc }]] },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const K = 'test-fx.test-rates';

describe('DataFeedsPage', () => {
  it('shows status, last result, counts and skip reasons; terms reminder always on top', async () => {
    const w = await mountPage([feed()]);
    expect(q('data-feeds-terms')?.textContent).toContain('使用條款');
    expect(q(`data-feed-enabled-${K}`)?.textContent).toContain('已啟用');
    expect(q(`data-feed-${K}`)?.textContent).toContain('臺灣銀行牌告匯率');
    expect(q(`data-feed-${K}`)?.textContent).toContain('每天 10 點後執行');
    expect(q(`data-feed-${K}`)?.textContent).toContain('前一營業日收盤');
    expect(q(`data-feed-result-${K}`)?.textContent).toContain('成功');
    expect(q(`data-feed-counts-${K}`)?.textContent).toBe('寫入 2 筆，略過 1 筆');
    expect(q(`data-feed-reasons-${K}`)?.textContent).toContain('不覆蓋');
    w.unmount();
  });

  it('run button only for editors; running posts and swaps in the new state', async () => {
    const w = await mountPage([feed({ result: null })], feed({ result: 'failed', error: '抓取或解析失敗，未寫入：timeout', written: 0, skipped: 0, skipReasons: [] }));
    expect(q(`data-feed-never-${K}`)?.textContent).toContain('還沒執行過');
    q(`data-feed-run-${K}`)!.click();
    await flushPromises();
    expect(calls.some((c) => c.method === 'post' && c.url === `/ops/data-feeds/${encodeURIComponent(K)}/run`)).toBe(true);
    expect(q(`data-feed-result-${K}`)?.textContent).toContain('失敗');
    expect(q(`data-feed-error-${K}`)?.textContent).toContain('timeout');
    w.unmount();

    const reader = await mountPage([feed({ canRun: false, enabled: false })]);
    expect(q(`data-feed-run-${K}`)).toBeNull();
    expect(q(`data-feed-enabled-${K}`)?.textContent).toContain('未啟用');
    reader.unmount();
  });

  it('empty list explains where feeds come from', async () => {
    const w = await mountPage([]);
    expect(q('data-feeds-empty')?.textContent).toContain('開啟帶有自動更新的積木包');
    w.unmount();
  });
});
