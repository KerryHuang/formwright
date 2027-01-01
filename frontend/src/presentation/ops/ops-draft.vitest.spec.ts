import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { HealthCheckConfig } from 'src/domain/ops/ops-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import OpsChannelTab from './OpsChannelTab.vue';
import OpsHealthTab from './OpsHealthTab.vue';

// 兩個設定畫面共用一套草稿規則（#606 第二輪），套同一張情境表。
const notified = vi.hoisted(() => vi.fn());
vi.mock('quasar', async (orig) => {
  const actual = await orig<typeof import('quasar')>();
  return {
    ...actual,
    useQuasar: () => {
      const q = actual.useQuasar();
      return Object.create(q, { notify: { value: (o: unknown) => { notified(o); return (q.notify as (o: unknown) => unknown)(o); } } });
    },
  };
});

const q = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const press = async (id: string) => { q(id)!.click(); await flushPromises(); };
const ID = 'storage.diskFree';
const check = (minutes: number, version: string): HealthCheckConfig => ({
  version,
  code: ID, category: 'storage', runner: 'watchdog', unit: 'basisPoints', direction: 'lowerIsWorse', applicable: true, canDisable: true,
  enabled: { value: true, factory: true, isFactory: true }, intervalMinutes: { value: minutes, factory: 5, isFactory: false, min: 1, max: 60 },
  warn: { value: 1500, factory: 1500, isFactory: true, min: 100, max: 5000 }, critical: { value: 500, factory: 500, isFactory: true, min: 50, max: 5000 },
  state: { code: ID, category: 'storage', runner: 'watchdog', scope: 'instance', status: 'ok', value: 4200, unit: 'basisPoints', fromMemory: false },
});
const channel = (to: string[], version: string) => ({
  version,
  enabled: true, toAddresses: to, mailLocale: { value: 'en-US', factory: 'en-US', isFactory: true }, consecutiveFailures: 0, editable: true, mailConfigured: true,
});

let w: ReturnType<typeof mount>;
let client: QueryClient;
const inputOf = (id: string) => { const el = q(id)!; return (el.tagName === 'INPUT' ? el : el.querySelector('input')) as HTMLInputElement; };
const toSelect = () => w.findAllComponents({ name: 'QSelect' })[0]!;

interface Screen {
  name: string; component: typeof OpsHealthTab | typeof OpsChannelTab; key: string; get: (url: string) => boolean;
  /** 值 n 在這個畫面的樣子：健康檢查是間隔分鐘，告警通道是收件信箱 n@test.invalid。messy：伺服器會整理的寫法（010、大寫）。 */
  config: (n: number, version: string) => unknown; type: (n: number, messy?: boolean) => Promise<void>; shown: () => number; sent: (c: Call) => number;
  open?: () => Promise<void>; save: string; conflict: string;
}
const SCREENS: Screen[] = [
  {
    name: '健康檢查', component: OpsHealthTab, key: 'ops-health-checks', get: (url) => url.endsWith('/health-checks'),
    config: (n, v) => [check(n, v)],
    open: async () => { q(`health-expand-${ID}`)!.querySelector<HTMLElement>('.q-item')!.click(); await flushPromises(); await press(`health-settings-tab-${ID}`); },
    type: async (n, messy) => { const el = inputOf(`health-interval-${ID}`); el.value = messy ? `0${n}` : String(n); el.dispatchEvent(new Event('input')); await flushPromises(); },
    shown: () => Number(inputOf(`health-interval-${ID}`).value), sent: (c) => (bodyOf(c) as { intervalMinutes: number }).intervalMinutes,
    save: `health-save-${ID}`, conflict: `health-conflict-${ID}`,
  },
  {
    name: '告警通道', component: OpsChannelTab, key: 'ops-channel', get: (url) => url.endsWith('/channels/smtp'),
    config: (n, v) => channel([`${n}@test.invalid`], v),
    type: async (n, messy) => { toSelect().vm.$emit('update:modelValue', [messy ? `${n}@TEST.INVALID` : `${n}@test.invalid`]); await flushPromises(); },
    shown: () => parseInt((toSelect().props('modelValue') as string[])[0]!, 10), sent: (c) => parseInt((bodyOf(c) as { toAddresses: string[] }).toAddresses[0]!, 10),
    save: 'channel-save', conflict: 'channel-conflict',
  },
];

/** 假伺服器：GET 進來的當下就讀值（之後才改的不算），可以延後回；PUT 比對版本（值改一次就換一版，#625），符合才存。 */
describe.each(SCREENS)('$name：存檔的草稿規則 (#606 第二輪)', (screen) => {
  let value: number;
  /** 別人存過幾次：值沒變、只有版本變。 */
  let resaved: number;
  const version = () => `v${value}-${resaved}`;
  let calls: Call[];
  let holdGet: ((release: () => void) => void) | undefined;
  let holdPut: ((release: () => void) => void) | undefined;
  let getFails: HttpFail | undefined;
  const puts = () => calls.filter((c) => c.method === 'put');
  const gets = () => calls.filter((c) => c.method === 'get' && screen.get(c.url));
  const held = () => { const all: (() => void)[] = []; return { add: (r: () => void) => { all.push(r); }, all }; };

  beforeEach(async () => {
    notified.mockClear();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    value = 5; resaved = 0; holdGet = undefined; holdPut = undefined; getFails = undefined;
    calls = mockHttp(async (call) => {
      if (call.method === 'put') {
        const next = screen.sent(call);
        if (holdPut) await new Promise<void>((r) => holdPut!(r));
        if ((bodyOf(call) as { version?: string }).version !== version()) return new HttpFail(409, { code: 'stale', message: '內容已被別人改過' });
        value = next;
        return null;
      }
      if (!screen.get(call.url)) return { items: [] };
      const reply = getFails ?? screen.config(value, version());
      if (holdGet) await new Promise<void>((r) => holdGet!(r));
      return reply;
    });
    client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } } });
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('amy');
    w = mount(screen.component as typeof OpsHealthTab, {
      attachTo: document.body,
      global: { plugins: [pinia, [quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
        createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] }), [VueQueryPlugin, { queryClient: client }]] },
    });
    await flushPromises();
    await screen.open?.();
  });
  afterEach(() => { w.unmount(); document.body.innerHTML = ''; });

  it('必修 1：按下儲存前就在跑的重抓不能拿來比對，要重新抓', async () => {
    await screen.type(10);
    const early = held();
    holdGet = early.add;
    void client.invalidateQueries({ queryKey: [screen.key] });
    await flushPromises();
    value = 30;            // 舊的 GET 已經讀過 5，之後別人才改成 30
    holdGet = undefined;
    const before = gets().length;
    await press(screen.save);
    early.all.forEach((r) => r());
    await flushPromises();
    expect(gets().length).toBeGreaterThan(before);
    expect(puts()).toEqual([]);
    expect(q(screen.conflict)).not.toBeNull();
    expect(screen.shown()).toBe(10);
  });

  it('必修 2：送出的是按下當時的內容；比對時又打的字留在畫面上，下次再送', async () => {
    await screen.type(10);
    const late = held();
    holdGet = late.add;
    await press(screen.save);
    await screen.type(20);
    holdGet = undefined;
    late.all.forEach((r) => r());
    await flushPromises();
    expect(puts().map(screen.sent)).toEqual([10]);
    expect(screen.shown()).toBe(20);
  });

  it('必修 3：存檔期間續打，下一次儲存不會誤判別人改過', async () => {
    await screen.type(10, true);
    const slow = held();
    holdPut = slow.add;
    await press(screen.save);
    await screen.type(20);
    holdPut = undefined;
    slow.all.forEach((r) => r());
    await flushPromises();
    expect(screen.shown()).toBe(20);
    expect(q(screen.conflict)).toBeNull();
    await press(screen.save);
    expect(puts().map(screen.sent)).toEqual([10, 20]);
    expect(q(screen.conflict)).toBeNull();
  });

  it('必修 3：存檔成功但重抓失敗，以送出的內容當基準，再存不誤判', async () => {
    await screen.type(10);
    const slow = held();
    holdPut = slow.add;
    await press(screen.save);
    getFails = new HttpFail(500, { message: 'x' });
    slow.all.forEach((r) => r());
    await flushPromises();
    expect(screen.shown()).toBe(10);
    getFails = undefined;
    holdPut = undefined;
    await screen.type(20);
    await press(screen.save);
    expect(puts().map(screen.sent)).toEqual([10, 20]);
    expect(q(screen.conflict)).toBeNull();
  });

  it.each([[403, true], [500, false]])('必修 4：重抓收到 %s：顯示無權限 %s；其他錯誤才留著舊資料與草稿', async (status, forbidden) => {
    await screen.type(10);
    getFails = new HttpFail(status, { message: 'x' });
    await client.invalidateQueries({ queryKey: [screen.key] });
    await flushPromises();
    expect(q('forbidden') !== null).toBe(forbidden);
    expect(q(screen.save) === null).toBe(forbidden);
    if (!forbidden) expect(screen.shown()).toBe(10);
  });

  it.each([['登出', false], ['換人登入', true]])('必修 5：比對途中%s、快取被清掉：不送 PUT，也不跳訊息', async (_, again) => {
    await screen.type(10);
    const late = held();
    holdGet = late.add;
    await press(screen.save);
    useIdentityStore().clear();
    client.clear();
    if (again) useIdentityStore().setSession('bob');
    late.all.forEach((r) => r());
    await flushPromises();
    expect(puts()).toEqual([]);
    expect(notified).not.toHaveBeenCalled();
  });

  it('必修 5：比對的重抓沒有真的完成（離線暫停）：不送 PUT，草稿留著', async () => {
    const { onlineManager } = await import('@tanstack/vue-query');
    await screen.type(10);
    onlineManager.setOnline(false);
    try {
      await press(screen.save);
      expect(puts()).toEqual([]);
      expect(screen.shown()).toBe(10);
    } finally { onlineManager.setOnline(true); }
  });

  /** 按下儲存、比對已經通過，PUT 送達前別人先存了。 */
  async function overtaken(change: () => void) {
    await screen.type(10);
    const slow = held();
    holdPut = slow.add;
    await press(screen.save);
    expect(puts()).toHaveLength(1);
    change();
    holdPut = undefined;
    return async () => { slow.all.forEach((r) => r()); await flushPromises(); };
  }

  it('#625：比對之後才被別人搶先存，伺服器回 409：提示並留著草稿，再存一次才覆寫', async () => {
    await (await overtaken(() => { value = 30; }))();
    expect(value).toBe(30);
    expect(q(screen.conflict)).not.toBeNull();
    expect(screen.shown()).toBe(10);
    expect(notified).not.toHaveBeenCalled();
    await press(screen.save);
    expect(value).toBe(10);
    expect(q(screen.conflict)).toBeNull();
  });

  it('#625：409 之後改用最新內容，拿到的是別人剛存的', async () => {
    await (await overtaken(() => { value = 30; }))();
    await press(screen.conflict.replace('conflict', 'use-latest'));
    expect(screen.shown()).toBe(30);
    expect(q(screen.conflict)).toBeNull();
  });

  it('#625：409 後重抓失敗：說明沒存成；下次儲存照樣先提示，不覆寫', async () => {
    const release = await overtaken(() => { value = 30; });
    getFails = new HttpFail(500, { message: 'x' });
    await release();
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ type: 'negative', message: expect.stringContaining('內容已被別人改過') })]);
    expect(screen.shown()).toBe(10);
    getFails = undefined;
    await press(screen.save);
    expect(value).toBe(30);
    expect(q(screen.conflict)).not.toBeNull();
  });

  it('#625：409 回來前登入已結束：不提示也不再抓', async () => {
    const release = await overtaken(() => { value = 30; });
    useIdentityStore().clear();
    const before = gets().length;
    await release();
    expect(gets()).toHaveLength(before);
    expect(notified).not.toHaveBeenCalled();
  });

  it('#625：別人存過但值一樣，按儲存前重抓拿到新版本，直接存得進去', async () => {
    await screen.type(10);
    resaved = 1;
    await press(screen.save);
    expect(value).toBe(10);
    expect(q(screen.conflict)).toBeNull();
  });

  it('建議 2：一次儲存只抓兩次設定（按下後比對、存好後重抓）', async () => {
    await screen.type(10);
    const before = gets().length;
    await press(screen.save);
    expect(gets().length - before).toBe(2);
    expect(notified.mock.calls.map((c) => c[0])).toEqual([expect.objectContaining({ type: 'positive' })]);
  });
});
