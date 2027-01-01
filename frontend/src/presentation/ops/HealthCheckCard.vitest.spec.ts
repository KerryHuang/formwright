import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import { useHealthChecks } from 'src/application/dynamic/queries/ops-queries';
import type { HealthCheckConfig } from 'src/domain/ops/ops-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import HealthCheckCard from './HealthCheckCard.vue';
import OpsHealthTab from './OpsHealthTab.vue';

vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
let calls: Call[];
let server: HealthCheckConfig;
let w: ReturnType<typeof mount> | undefined;
let client: QueryClient;
/** 同正式畫面：卡片的資料來自清單查詢，存檔前後都靠它重抓。 */
const Host = defineComponent(() => {
  const checks = useHealthChecks();
  return () => checks.data.value?.map((c) => h(HealthCheckCard, { check: c }));
});

const check = (o: Partial<HealthCheckConfig> = {}): HealthCheckConfig => ({
  version: 'v1', code: 'storage.diskFree', category: 'storage', runner: 'watchdog', unit: 'basisPoints', direction: 'lowerIsWorse', applicable: true, canDisable: true,
  enabled: { value: true, factory: true, isFactory: true },
  intervalMinutes: { value: 5, factory: 5, isFactory: true, min: 1, max: 60 },
  warn: { value: 1500, factory: 1500, isFactory: true, min: 100, max: 5000 },
  critical: { value: 500, factory: 500, isFactory: true, min: 50, max: 5000 },
  state: { code: 'storage.diskFree', category: 'storage', runner: 'watchdog', scope: 'instance', status: 'ok', value: 4200, unit: 'basisPoints', fromMemory: false },
  ...o,
});

/** 假伺服器照 PUT 的內容改設定：null＝回出廠值，省略＝不變（版本比對在 ops-draft 的測試）。 */
function stored(c: HealthCheckConfig, { version: _, ...body }: Record<string, unknown>): HealthCheckConfig {
  const next = { ...c } as unknown as Record<string, { value: unknown; factory: unknown; isFactory: boolean }>;
  for (const [k, v] of Object.entries(body)) next[k] = { ...next[k]!, value: v ?? next[k]!.factory, isFactory: v === null };
  return next as unknown as HealthCheckConfig;
}

async function make(c: HealthCheckConfig, resultsFail?: HttpFail) {
  server = c;
  calls = mockHttp((call) => (call.method === 'put' ? (server = stored(server, bodyOf(call) as Record<string, unknown>)) : call.url.endsWith('health-checks') ? [server] : resultsFail ?? { items: [] }));
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  w = mount(Host, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] }), [VueQueryPlugin, { queryClient: client }]] },
  });
  await flushPromises();
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
afterEach(() => { w?.unmount(); document.body.innerHTML = ''; });

async function openSettings() {
  (q('health-expand-storage.diskFree')!.querySelector('.q-item') as HTMLElement).click();
  await flushPromises();
  q('health-settings-tab-storage.diskFree')!.click();
  await flushPromises();
}

describe('HealthCheckCard', () => {
  it('狀態與萬分比數值照語系顯示', async () => {
    await make(check());
    expect(q('health-status-storage.diskFree')!.textContent).toContain('正常：42%');
  });

  it('設定顯示 API 給的預設值與允許範圍；全部留空儲存＝送 null 回到預設值', async () => {
    await make(check());
    await openSettings();
    expect(q('health-warn-storage.diskFree')!.closest('.q-field')!.textContent).toContain('預設 15%，允許 1% 到 50%');
    q('health-save-storage.diskFree')!.click();
    await flushPromises();
    expect(bodyOf(calls.find((c) => c.method === 'put'))).toEqual({ version: 'v1', intervalMinutes: null, enabled: null, warn: null, critical: null });
  });

  it('改過的值帶入欄位並原樣送出', async () => {
    await make(check({ warn: { value: 2000, factory: 1500, isFactory: false, min: 100, max: 5000 } }));
    await openSettings();
    const warn = q('health-warn-storage.diskFree')!;
    expect(((warn.tagName === 'INPUT' ? warn : warn.querySelector('input')) as HTMLInputElement).value).toBe('2000');
    q('health-save-storage.diskFree')!.click();
    await flushPromises();
    expect(bodyOf(calls.find((c) => c.method === 'put'))).toMatchObject({ warn: 2000 });
  });

  it('審查修正 3：趨勢查詢失敗顯示載入失敗，不當成「沒有資料」', async () => {
    await make(check(), new HttpFail(500, { message: 'boom' }));
    (q('health-expand-storage.diskFree')!.querySelector('.q-item') as HTMLElement).click();
    await flushPromises();
    expect(q('health-trend-failed-storage.diskFree')).not.toBeNull();
    expect(q('health-expand-storage.diskFree')!.textContent).not.toContain('這段期間沒有資料');
  });

  it('審查修正 5：明確設成和預設相同的「啟用」，只改間隔時照樣送 true（不清成跟隨預設）', async () => {
    await make(check({ enabled: { value: true, factory: true, isFactory: false } }));
    await openSettings();
    const iv = q('health-interval-storage.diskFree')!;
    const el = (iv.tagName === 'INPUT' ? iv : iv.querySelector('input')) as HTMLInputElement;
    el.value = '10';
    el.dispatchEvent(new Event('input'));
    await flushPromises();
    q('health-save-storage.diskFree')!.click();
    await flushPromises();
    expect(bodyOf(calls.find((c) => c.method === 'put'))).toMatchObject({ intervalMinutes: 10, enabled: true });
    expect(q('health-enabled-source-storage.diskFree')!.textContent).toContain('自訂');
  });

  it('審查修正 5：切換開關後送明確值；按「改回預設值」才送 null', async () => {
    await make(check());
    await openSettings();
    expect(q('health-enabled-source-storage.diskFree')!.textContent).toContain('跟隨預設值');
    expect(q('health-follow-factory-storage.diskFree')).toBeNull();
    q('health-enabled-storage.diskFree')!.click();
    await flushPromises();
    q('health-enabled-storage.diskFree')!.click();
    await flushPromises();
    q('health-save-storage.diskFree')!.click();
    await flushPromises();
    expect(bodyOf(calls.filter((c) => c.method === 'put').at(-1))).toMatchObject({ enabled: true });

    q('health-follow-factory-storage.diskFree')!.click();
    await flushPromises();
    expect(q('health-enabled-source-storage.diskFree')!.textContent).toContain('跟隨預設值');
    q('health-save-storage.diskFree')!.click();
    await flushPromises();
    expect(bodyOf(calls.filter((c) => c.method === 'put').at(-1))).toMatchObject({ enabled: null });
  });

  it('Demo 站的磁碟檢查顯示「不適用（Demo 站）」，沒有立即檢查與設定', async () => {
    await make(check({
      applicable: false, enabled: { value: false, factory: false, isFactory: true },
      state: { code: 'storage.diskFree', category: 'storage', runner: 'watchdog', scope: 'instance', status: 'notApplicable', messageCode: 'demoSite', unit: 'basisPoints', fromMemory: false },
    }));
    expect(q('health-status-storage.diskFree')!.textContent).toContain('不適用（Demo 站）');
    expect(q('health-run-storage.diskFree')).toBeNull();
    expect(q('health-expand-storage.diskFree')).toBeNull();
  });

  it('備份新鮮度卡有「看備份」連到備份分頁；別的卡沒有', async () => {
    await make(check({ code: 'backup.freshness', state: { ...check().state, code: 'backup.freshness', unit: 'hours', value: 3 } }));
    const a = q('health-to-backup-backup.freshness') as HTMLAnchorElement;
    expect(a.textContent).toBe('看備份');
    expect(a.getAttribute('href')).toBe('/system/ops?tab=backup');
    w?.unmount();
    await make(check());
    expect(document.querySelector('[data-testid^="health-to-backup"]')).toBeNull();
  });
});

describe('HealthCheckCard 資料重抓與草稿 (#606)', () => {
  const ID = 'storage.diskFree';
  const input = () => q(`health-interval-${ID}`) as HTMLInputElement;
  const interval = () => (input().tagName === 'INPUT' ? input() : input().querySelector('input')!);
  const type = async (v: string) => { const el = interval(); el.value = v; el.dispatchEvent(new Event('input')); await flushPromises(); };
  const press = async (id: string) => { q(id)!.click(); await flushPromises(); };
  const puts = () => calls.filter((c) => c.method === 'put');
  const checkedAgain = (o: Partial<HealthCheckConfig> = {}) => check({ state: { ...check().state, checkedUtc: '2027-01-01T01:00:00Z', value: 4100 }, ...o });
  const minutes = (v: number) => ({ intervalMinutes: { value: v, factory: 5, isFactory: false, min: 1, max: 60 } });
  const refetched = async (c: HealthCheckConfig) => { server = c; await client.invalidateQueries({ queryKey: ['ops-health-checks'] }); await flushPromises(); };

  it('檢查跑完、狀態重抓：沒存的草稿留著，數值更新', async () => {
    await make(check());
    await openSettings();
    await type('10');
    await refetched(checkedAgain());
    expect(q(`health-status-${ID}`)!.textContent).toContain('41%');
    expect(interval().value).toBe('10');
    expect(q(`health-conflict-${ID}`)).toBeNull();
  });

  it('沒改過的卡片跟著別處改的設定', async () => {
    await make(check());
    await openSettings();
    await refetched(checkedAgain(minutes(20)));
    expect(interval().value).toBe('20');
    expect(q(`health-conflict-${ID}`)).toBeNull();
  });

  it('存檔成功後換成伺服器的新資料', async () => {
    await make(check());
    await openSettings();
    await type('010');
    await press(`health-save-${ID}`);
    expect(puts()).toHaveLength(1);
    expect(interval().value).toBe('10');
    expect(q(`health-conflict-${ID}`)).toBeNull();
  });

  it('別人先改過：按儲存不送出，草稿留著並提示；再按一次才覆寫', async () => {
    await make(check());
    await openSettings();
    await type('10');
    server = check(minutes(30));
    await press(`health-save-${ID}`);
    expect(puts()).toHaveLength(0);
    expect(q(`health-conflict-${ID}`)).not.toBeNull();
    expect(interval().value).toBe('10');
    await press(`health-save-${ID}`);
    expect(puts()).toHaveLength(1);
    expect(bodyOf(puts()[0])).toMatchObject({ intervalMinutes: 10 });
  });

  it('別人改過又重抓到：提示，可改用最新內容', async () => {
    await make(check());
    await openSettings();
    await type('10');
    await refetched(checkedAgain(minutes(30)));
    expect(interval().value).toBe('10');
    await press(`health-use-latest-${ID}`);
    expect(interval().value).toBe('30');
    expect(q(`health-conflict-${ID}`)).toBeNull();
  });
});

describe('OpsHealthTab 重抓失敗 (#606)', () => {
  it('存檔前抓不到最新內容：卡片與草稿留著，不送出', async () => {
    let down = false;
    calls = mockHttp((call) => (call.url.endsWith('health-checks') ? (down ? new HttpFail(500) : [check()]) : { items: [] }));
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    w = mount(OpsHealthTab, {
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] }), [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
    });
    await flushPromises();
    await openSettings();
    const input = () => { const el = q('health-interval-storage.diskFree')!; return (el.tagName === 'INPUT' ? el : el.querySelector('input')) as HTMLInputElement; };
    input().value = '10';
    input().dispatchEvent(new Event('input'));
    await flushPromises();
    down = true;
    q('health-save-storage.diskFree')!.click();
    await flushPromises();
    expect(calls.filter((c) => c.method === 'put')).toHaveLength(0);
    expect(q('health-card-storage.diskFree')).not.toBeNull();
    expect(input().value).toBe('10');
  });
});
