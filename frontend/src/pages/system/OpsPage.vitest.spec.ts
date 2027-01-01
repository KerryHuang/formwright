import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, getActivePinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, type Router } from 'vue-router';
import type { HealthCheckConfig, IncidentSummary, OpsOverview } from 'src/domain/ops/ops-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import OpsPage from './OpsPage.vue';

let calls: Call[];
let mounted: ReturnType<typeof mount> | undefined;
/** 中途失敗的案例也要卸載，不然畫面會留給下一條。 */
afterEach(() => { try { mounted?.unmount(); } catch { /* 案例自己卸載過 */ } });
let qc: QueryClient;
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const overview = (o: Partial<OpsOverview> = {}): OpsOverview => ({
  overall: 'ok', memoryOnly: false, pendingIncidentWrites: 0, pendingDropped: 0, checks: [],
  openIncidents: { critical: 1, warning: 2, info: 0, byCategory: {} }, needsAttention: [], jobs: [],
  channel: { kind: 'smtp', configured: false, enabled: false, consecutiveFailures: 0 }, version: '1.0.0', commit: 'abc', edition: 'Cloud', database: 'Sqlite', ...o,
});
const incident = (o: Partial<IncidentSummary> = {}): IncidentSummary => ({
  id: 7, fingerprint: 'f', source: 'config', category: 'config', severity: 'warning', status: 'open', titleKey: 'ops.title.rulePaused',
  titleParams: { ruleKey: 'follow', failures: 5 }, code: 'taskRule.autoPaused', occurrenceCount: 1, firstSeenUtc: '2026-11-19T01:00:00Z',
  lastSeenUtc: '2026-11-19T01:00:00Z', firstVersion: '1.0.0', lastVersion: '1.0.0', regression: false, reopenCount: 0, handler: 'designer', manualResolvable: false, ...o,
});

interface Opts { incidentsFail?: HttpFail; overviewFails?: HttpFail; overview?: OpsOverview; pages?: { items: IncidentSummary[]; nextCursor?: string }[]; channel?: Record<string, unknown>; ackFails?: boolean; checks?: HealthCheckConfig[]; down?: string[]; writesDown?: boolean; denied?: string; incidentDetail?: HttpFail; backupRunning?: boolean }

function mountHost(router: Router, client: QueryClient) {
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(OpsPage))) };
  return mounted = mount(Host, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], getActivePinia()!, router, i18n, [VueQueryPlugin, { queryClient: client }]] },
  });
}

async function mountPage(url: string, opts: Opts = {}) {
  window.innerWidth = 1366;
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('admin');
  const pages = opts.pages ?? [{ items: [incident()] }];
  calls = mockHttp((c) => {
    if (opts.denied === c.url) return new HttpFail(403);
    if (opts.down?.some((u) => c.url.startsWith(u))) return new HttpFail(503, { code: 'databaseUnavailable' });
    if (opts.writesDown && c.method !== 'get') return new HttpFail(503, { code: 'databaseUnavailable' });
    if (c.url === '/system/ops/incidents/7') return opts.incidentDetail ?? { ...incident(), samples: [], history: [] };
    if (c.url === '/system/ops/health-checks') return opts.checks ?? [];
    if (c.url === '/system/ops/overview') return opts.overviewFails ?? opts.overview ?? overview();
    if (c.url === '/system/ops/incidents') return opts.incidentsFail ?? pages[c.params?.cursor ? Number(c.params.cursor) : 0];
    if (c.url === '/system/ops/incidents/7/acknowledge') return opts.ackFails ? new HttpFail(409, { code: 'incidentStateChanged' }) : incident({ status: 'acknowledged' });
    if (c.url === '/system/ops/backups') return { configured: false, locationValid: false, locationStatus: 'notConfigured', isolated: false, edition: 'OnPrem', canDelete: false, includesKeys: false, schedule: { hour: 2, offsetMinutes: 480 }, retentionCount: 7, manualRetentionDays: 7, runs: [], manualAllowed: !!opts.backupRunning, manualDisabledReason: 'notConfigured', ...(opts.backupRunning && { current: { id: 3, runKey: 'k', trigger: 'manual', locationId: 'a', status: 'running', queuedUtc: '2026-11-22T00:00:00Z' } }) };
    if (c.url === '/system/ops/channels/smtp') return opts.channel ?? { version: 'v1', enabled: false, toAddresses: [], mailLocale: { value: null, factory: 'zh-TW', options: ['zh-TW', 'en-US'] }, consecutiveFailures: 0, editable: true, mailConfigured: true };
    return [];
  });
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/system/ops', component: OpsPage }, { path: '/:p(.*)*', component: { render: () => null } }] });
  await router.push(url);
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const w = mountHost(router, qc);
  window.dispatchEvent(new Event('resize'));
  await settled();
  return { w, router };
}
/** 這一頁的請求都回來了，而且畫面已經是三種之一：分頁、中斷提示、沒有權限。 */
async function settled() {
  await vi.waitFor(() => {
    expect(qc.isFetching()).toBe(0);
    expect(q('ops-tabs') ?? q('ops-unavailable') ?? q('forbidden')).not.toBeNull();
  });
  await flushPromises();
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
/** 看得到：存在，而且上層沒有用 v-show 藏起來。 */
const shown = (id: string) => { for (let el = q(id); el; el = el.parentElement) if (el.style.display === 'none') return false; return !!q(id); };

describe('OpsPage', () => {
  it('審查 S2：總覽有新版本時，版本卡附 Release 說明與手冊升級章節連結；排程器的 ops.telemetry 顯示在地化名稱', async () => {
    const { w } = await mountPage('/system/ops', { overview: overview({
      edition: 'OnPrem',
      latestRelease: { version: '1.4.0', publishedUtc: '2026-12-08T02:00:00Z', notesUrl: 'https://example.invalid/releases/v1.4.0', security: true, checkedUtc: '2026-12-08T03:00:00Z' },
      jobs: [{ jobKey: 'ops.telemetry', consecutiveFailures: 0 } as unknown as OpsOverview['jobs'][number]],
    }) });
    expect(q('ops-new-version')!.textContent).toContain('1.4.0');
    expect(q('ops-new-version-notes')!.getAttribute('href')).toBe('https://example.invalid/releases/v1.4.0');
    expect(q('ops-new-version-guide')!.getAttribute('href')).toContain('docs/manual.md#');
    expect(q('ops-new-version-guide')!.getAttribute('target')).toBe('_blank');
    expect(document.body.textContent).toContain('匿名回報與新版本查詢');
    w.unmount();
  });

  it('備份分頁：?tab=backup 直接開，分頁列有「備份」', async () => {
    const { w } = await mountPage('/system/ops?tab=backup');
    expect(q('ops-tab-backup')!.textContent).toContain('備份');
    expect(q('backup-notice')!.textContent).toContain('Backup:Root');
    w.unmount();
  });

  it('資料庫連不上（503 databaseUnavailable）整頁改成提示、不顯示分頁', async () => {
    const { w } = await mountPage('/system/ops', { overviewFails: new HttpFail(503, { code: 'databaseUnavailable' }) });
    expect(q('ops-unavailable')?.textContent).toContain('資料庫目前無法連線');
    expect(shown('ops-tabs')).toBe(false);
    w.unmount();
  });

  it('審查修正 3：overview 失敗（500）總覽分頁顯示載入失敗，不是空白', async () => {
    const { w } = await mountPage('/system/ops', { overviewFails: new HttpFail(500, { message: 'boom' }) });
    expect(q('ops-overview-failed')).not.toBeNull();
    w.unmount();
  });

  it('審查修正 3：overview 成功、事件查詢失敗（500）顯示載入失敗，不顯示「沒有符合的事件」', async () => {
    const { w } = await mountPage('/system/ops?tab=incidents', { incidentsFail: new HttpFail(500, { message: 'boom' }) });
    expect(q('ops-tabs')).not.toBeNull();
    expect(q('incident-table')!.textContent).toContain('載入失敗');
    expect(q('incident-table')!.textContent).not.toContain('沒有符合的事件');
    expect(q('incident-load-failed')).toBeNull();
    w.unmount();
  });

  it('審查修正 3：已有事件時「載入更多」失敗，清單保留並另出載入失敗橫幅', async () => {
    const opts: Opts = { pages: [{ items: [incident()], nextCursor: '1' }] };
    const { w } = await mountPage('/system/ops?tab=incidents', opts);
    opts.incidentsFail = new HttpFail(500, { message: 'boom' });
    q('incident-more')!.click();
    await flushPromises();
    expect(q('incident-row-7')).not.toBeNull();
    expect(q('incident-load-failed')).not.toBeNull();
    w.unmount();
  });

  it('審查修正 3：overview 成功、事件查詢回 503 databaseUnavailable，立即改成整頁提示', async () => {
    const { w } = await mountPage('/system/ops?tab=incidents', { incidentsFail: new HttpFail(503, { code: 'databaseUnavailable' }) });
    expect(q('ops-unavailable')?.textContent).toContain('資料庫目前無法連線');
    expect(shown('ops-tabs')).toBe(false);
    w.unmount();
  });

  it('審查修正 3：總覽成功與子查詢 503 落在同一毫秒時，整頁提示照樣出現', async () => {
    const now = vi.spyOn(Date, 'now').mockReturnValue(Date.UTC(2026, 10, 19, 3, 0, 0));
    try {
      const { w } = await mountPage('/system/ops?tab=incidents', { incidentsFail: new HttpFail(503, { code: 'databaseUnavailable' }) });
      expect(q('ops-unavailable')).not.toBeNull();
      w.unmount();
    } finally {
      now.mockRestore();
    }
  });

  it('審查修正 3：子查詢 503 觸發的整頁提示，在總覽下一次讀取成功後解除', async () => {
    const opts: Opts = { incidentsFail: new HttpFail(503, { code: 'databaseUnavailable' }) };
    const { w } = await mountPage('/system/ops?tab=incidents', opts);
    expect(q('ops-unavailable')).not.toBeNull();
    opts.incidentsFail = undefined; // 資料庫恢復
    await qc.refetchQueries({ queryKey: ['ops-overview'] });
    await flushPromises();
    expect(q('ops-unavailable')).toBeNull();
    expect(q('ops-tabs')).not.toBeNull();
    expect(q('incident-row-7')).not.toBeNull();
    w.unmount();
  });

  describe('#624：資料庫暫時中斷時保留沒存的內容', () => {
    const ID = 'storage.diskFree';
    const check: HealthCheckConfig = {
      version: 'v1', code: ID, category: 'storage', runner: 'watchdog', unit: 'basisPoints', direction: 'lowerIsWorse', applicable: true, canDisable: true,
      enabled: { value: true, factory: true, isFactory: true }, intervalMinutes: { value: 5, factory: 5, isFactory: false, min: 1, max: 60 },
      warn: { value: 1500, factory: 1500, isFactory: true, min: 100, max: 5000 }, critical: { value: 500, factory: 500, isFactory: true, min: 50, max: 5000 },
      state: { code: ID, category: 'storage', runner: 'watchdog', scope: 'instance', status: 'ok', value: 4200, unit: 'basisPoints', fromMemory: false },
    };
    const inputOf = (id: string) => { const el = q(id)!; return (el.tagName === 'INPUT' ? el : el.querySelector('input')) as HTMLInputElement; };
    type Page = Awaited<ReturnType<typeof mountPage>>['w'];
    const select = (w: Page) => w.findAllComponents({ name: 'QSelect' })[0]!;
    /** [分頁, 網址, 設定的查詢, 填到一半, 讀目前填的, 儲存鈕, 送出的值] */
    const TABS = [
      ['健康檢查', 'health', '/system/ops/health-checks', async () => {
        q(`health-expand-${ID}`)!.querySelector<HTMLElement>('.q-item')!.click();
        await flushPromises();
        q(`health-settings-tab-${ID}`)!.click();
        await flushPromises();
        const el = inputOf(`health-interval-${ID}`);
        el.value = '20';
        el.dispatchEvent(new Event('input'));
        await flushPromises();
      }, () => inputOf(`health-interval-${ID}`)?.value, '20', `health-save-${ID}`, { intervalMinutes: 20 }],
      ['告警通道', 'channel', '/system/ops/channels/smtp', async (w: Page) => {
        select(w).vm.$emit('update:modelValue', ['half@test.invalid']);
        await flushPromises();
      }, (w: Page) => select(w)?.props('modelValue'), ['half@test.invalid'], 'channel-save', { toAddresses: ['half@test.invalid'] }],
    ] as const;
    const recover = async (opts: Opts) => {
      opts.down = undefined;
      await qc.refetchQueries({ queryKey: ['ops-overview'] });
      await flushPromises();
    };

    it.each(TABS.flatMap((tab) => [['總覽先讀到', '/system/ops/overview', ...tab], ['分頁先讀到', tab[2], ...tab], ['全部', '/system/ops', ...tab]] as const))(
      '%s 503（%s）：%s分頁整頁提示，恢復後草稿還在、存得進去', async (_who, down, _name, tab, _query, type, read, typed, saveId, body) => {
        const opts: Opts = { checks: [check] };
        const { w } = await mountPage(`/system/ops?tab=${tab}`, opts);
        await type(w);
        opts.down = [down];
        await qc.invalidateQueries();
        await flushPromises();
        expect(shown('ops-unavailable')).toBe(true);
        expect(shown('ops-tabs')).toBe(false);
        expect(shown(saveId)).toBe(false);
        await recover(opts);
        expect(q('ops-unavailable')).toBeNull();
        expect(shown('ops-tabs')).toBe(true);
        expect(shown(saveId)).toBe(true);
        expect(read(w)).toEqual(typed);
        q(saveId)!.click();
        await flushPromises();
        expect(bodyOf(calls.find((c) => c.method === 'put'))).toMatchObject(body);
        w.unmount();
      });

    it.each(TABS)('%s分頁：存檔前的讀取成功、寫入才遇到 503，馬上整頁提示；恢復後草稿還在、存得進去', async (_name, tab, _query, type, read, typed, saveId, body) => {
      const opts: Opts = { checks: [check] };
      const { w } = await mountPage(`/system/ops?tab=${tab}`, opts);
      await type(w);
      opts.writesDown = true;
      q(saveId)!.click();
      await flushPromises();
      const puts = () => calls.filter((c) => c.method === 'put');
      expect(puts()).toHaveLength(1);
      expect(shown('ops-unavailable')).toBe(true);
      expect(shown(saveId)).toBe(false);
      opts.writesDown = false;
      await recover(opts);
      expect(q('ops-unavailable')).toBeNull();
      expect(read(w)).toEqual(typed);
      q(saveId)!.click();
      await flushPromises();
      expect(puts()).toHaveLength(2);
      expect(bodyOf(puts()[1])).toMatchObject(body);
      w.unmount();
    });

    it('收件人打到一半、還沒按 Enter 就中斷：恢復後字還在輸入框裡，不會自己變成收件人', async () => {
      const opts: Opts = {};
      const { w } = await mountPage('/system/ops?tab=channel', opts);
      await TABS[1][3](w);
      const box = () => select(w).element.querySelector('input') ?? inputOf('channel-to');
      box().focus();
      box().value = 'not-yet@test';
      box().dispatchEvent(new Event('input'));
      await flushPromises();
      opts.down = ['/system/ops/overview'];
      await qc.refetchQueries({ queryKey: ['ops-overview'] });
      await flushPromises();
      expect(shown('channel-to')).toBe(false);
      const elsewhere = document.body.appendChild(document.createElement('button'));
      elsewhere.focus(); // 瀏覽器藏起有焦點的欄位時會讓它失焦，QSelect 接著清掉還沒加入的字
      await vi.waitFor(() => expect(box().value).toBe(''));
      elsewhere.remove();
      await recover(opts);
      await vi.waitFor(() => expect(box().value).toBe('not-yet@test'));
      expect(select(w).props('modelValue')).toEqual(['half@test.invalid']);
      w.unmount();
    });

    it('按儲存時才遇到 503：沒送出，恢復後草稿還在', async () => {
      const opts: Opts = {};
      const { w } = await mountPage('/system/ops?tab=channel', opts);
      await TABS[1][3](w);
      opts.down = ['/system/ops'];
      q('channel-save')!.click();
      await flushPromises();
      expect(shown('ops-unavailable')).toBe(true);
      expect(calls.some((c) => c.method === 'put')).toBe(false);
      await recover(opts);
      expect(TABS[1][4](w)).toEqual(['half@test.invalid']);
      w.unmount();
    });

    it('一打開就中斷：恢復後分頁自己重抓，不停在載入失敗', async () => {
      const opts: Opts = { down: ['/system/ops'] };
      const { w } = await mountPage('/system/ops?tab=channel', opts);
      expect(shown('ops-unavailable')).toBe(true);
      await recover(opts);
      expect(shown('channel-save')).toBe(true);
      w.unmount();
    });

    it('中斷期間別人改了設定：恢復後草稿還在，提示有衝突', async () => {
      const opts: Opts = {};
      const { w } = await mountPage('/system/ops?tab=channel', opts);
      await TABS[1][3](w);
      opts.down = ['/system/ops'];
      await qc.invalidateQueries();
      await flushPromises();
      opts.channel = { version: 'v1', enabled: false, toAddresses: ['other@test.invalid'], mailLocale: { value: null, factory: 'zh-TW', options: ['zh-TW', 'en-US'] }, consecutiveFailures: 0, editable: true, mailConfigured: true };
      await recover(opts);
      expect(TABS[1][4](w)).toEqual(['half@test.invalid']);
      expect(shown('channel-conflict')).toBe(true);
      w.unmount();
    });

    it('中斷期間收到 403：改顯示無權限，不留內容', async () => {
      const opts: Opts = {};
      const { w } = await mountPage('/system/ops?tab=channel', opts);
      opts.overviewFails = new HttpFail(403);
      await qc.refetchQueries({ queryKey: ['ops-overview'] });
      await flushPromises();
      expect(q('ops-tabs')).toBeNull();
      expect(q('ops-unavailable')).toBeNull();
      w.unmount();
    });

    const overviewGets = async (opts: Opts, fails: HttpFail | undefined) => {
      opts.overviewFails = fails;
      await qc.refetchQueries({ queryKey: ['ops-overview'] });
      await flushPromises();
    };
    const DOWN = new HttpFail(503, { code: 'databaseUnavailable' });
    const expectForbidden = () => {
      expect(document.body.textContent).toContain(zhTW.dynamic.forbidden);
      for (const id of ['ops-tabs', 'ops-unavailable', 'incident-detail']) expect(q(id)).toBeNull();
      expect(document.body.textContent).not.toContain('任務規則「follow」');
    };

    it('中斷期間才收到 403：中斷提示換成無權限，分頁與內容都收掉', async () => {
      const opts: Opts = {};
      const { w } = await mountPage('/system/ops?tab=incidents', opts);
      await overviewGets(opts, DOWN);
      expect(shown('ops-unavailable')).toBe(true);
      await overviewGets(opts, new HttpFail(403));
      expectForbidden();
      w.unmount();
    });

    it.each([['503', DOWN], ['500', new HttpFail(500, { message: 'boom' })], ['斷線', new HttpFail(502)]])('看過事件詳細後先 403、再 %s：維持無權限，不重新打開事件；總覽成功一次才恢復', async (_n, next) => {
      const opts: Opts = {};
      const { w } = await mountPage('/system/ops?tab=incidents&incident=7', opts);
      expect(q('incident-detail')!.textContent).toContain('任務規則「follow」');
      await overviewGets(opts, new HttpFail(403));
      await vi.waitFor(expectForbidden);
      await overviewGets(opts, next);
      expectForbidden();
      await overviewGets(opts, undefined);
      await settled();
      expect(shown('ops-tabs')).toBe(true);
      expect(document.body.textContent).not.toContain(zhTW.dynamic.forbidden);
      w.unmount();
    });

    it('先 403、再 503 之後離開又回到這一頁：還是無權限', async () => {
      const opts: Opts = {};
      const { w, router } = await mountPage('/system/ops?tab=incidents&incident=7', opts);
      await overviewGets(opts, new HttpFail(403));
      await overviewGets(opts, DOWN);
      const first = qc;
      w.unmount();
      const again = mountHost(router, first);
      await flushPromises();
      expectForbidden();
      again.unmount();
    });

    it('被拒後停在這一頁超過快取保留時間、輪詢一直失敗，離開又回來：還是無權限', async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'setInterval', 'clearTimeout', 'clearInterval'] });
      try {
        const opts: Opts = {};
        const { w, router } = await mountPage('/system/ops?tab=incidents&incident=7', opts);
        await overviewGets(opts, new HttpFail(403));
        opts.overviewFails = DOWN;
        await vi.advanceTimersByTimeAsync(6 * 60_000);
        expectForbidden();
        const first = qc;
        w.unmount();
        const again = mountHost(router, first);
        await flushPromises();
        expectForbidden();
        again.unmount();
      } finally { vi.useRealTimers(); }
    });

    it('被拒後離開，快取回收後才回來、總覽還是失敗：仍是無權限', async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'setInterval', 'clearTimeout', 'clearInterval'] });
      try {
        const opts: Opts = {};
        const { w, router } = await mountPage('/system/ops', opts);
        await overviewGets(opts, new HttpFail(403));
        const first = qc;
        w.unmount();
        await vi.advanceTimersByTimeAsync(6 * 60_000);
        expect(first.getQueryCache().find({ queryKey: ['ops-overview'] })).toBeUndefined();
        opts.overviewFails = DOWN;
        const again = mountHost(router, first);
        expectForbidden();
        await vi.advanceTimersByTimeAsync(100);
        await flushPromises();
        expectForbidden();
        again.unmount();
      } finally { vi.useRealTimers(); }
    });

    it.each([
      ['incidents', '/system/ops/incidents', 'incident-table'], ['backup', '/system/ops/backups', 'backup-table'], ['health', '/system/ops/health-checks', 'health-cards'],
      ['channel', '/system/ops/channels/smtp', 'channel-enabled'],
    ])('只有 %s 分頁的查詢被拒：只收掉那個分頁，分頁列與其他分頁照常', async (tab, url, content) => {
      const opts: Opts = {};
      const { w } = await mountPage(`/system/ops?tab=${tab}`, opts);
      expect(shown(content)).toBe(true);
      opts.denied = url;
      await qc.refetchQueries({ type: 'active' });
      await flushPromises();
      expect(q(content)).toBeNull();
      expect(q('forbidden')).not.toBeNull();
      expect(shown('ops-tabs')).toBe(true);
      q('ops-tab-overview')!.click();
      await vi.waitFor(() => expect(document.body.textContent).toContain('1.0.0'));
      w.unmount();
    });

    it('備份進行中每 5 秒讀一次；中斷期間停下來，恢復後再開始', async () => {
      vi.useFakeTimers({ toFake: ['setTimeout', 'setInterval', 'clearTimeout', 'clearInterval'] });
      try {
        const opts: Opts = { backupRunning: true };
        const { w } = await mountPage('/system/ops?tab=backup', opts);
        const reads = () => calls.filter((c) => c.url === '/system/ops/backups').length;
        const wait = async (ms: number) => { const before = reads(); await vi.advanceTimersByTimeAsync(ms); await flushPromises(); return reads() - before; };
        expect(await wait(10_500)).toBe(2);
        opts.down = ['/system/ops'];
        await qc.refetchQueries({ queryKey: ['ops-overview'] });
        await flushPromises();
        expect(shown('ops-unavailable')).toBe(true);
        expect(await wait(30_000)).toBe(0);
        await recover(opts);
        expect(await wait(10_500)).toBe(2);
        w.unmount();
      } finally { vi.useRealTimers(); }
    });
  });

  it('沒有系統管理權限（403）顯示無權限', async () => {
    const { w } = await mountPage('/system/ops', { overviewFails: new HttpFail(403) });
    expect(q('ops-tabs')).toBeNull();
    expect(q('ops-unavailable')).toBeNull();
    w.unmount();
  });

  it('只存在記憶體時顯示提示與遺失筆數', async () => {
    const { w } = await mountPage('/system/ops', { overview: overview({ memoryOnly: true, pendingDropped: 3 }) });
    expect(q('ops-memory-only')?.textContent).toContain('尚未寫入資料庫');
    expect(q('ops-pending-dropped')?.textContent).toContain('遺失 3 筆');
    w.unmount();
  });

  it('事件分頁：預設篩開啟與已確認、標題依語系組字；不能手動結案的不出結案鈕', async () => {
    const { w } = await mountPage('/system/ops?tab=incidents');
    const list = calls.find((c) => c.url === '/system/ops/incidents')!;
    expect(list.params?.status).toBe('open,acknowledged');
    expect(q('incident-row-7')?.textContent).toContain('任務規則「follow」連續失敗 5 次，已自動暫停');
    expect(q('incident-ack-7')).not.toBeNull();
    expect(q('incident-resolve-7')).toBeNull();
    w.unmount();
  });

  it('事件分頁：有 nextCursor 才有載入更多，按了帶 cursor 取下一頁', async () => {
    const { w } = await mountPage('/system/ops?tab=incidents', { pages: [{ items: [incident()], nextCursor: '1' }, { items: [incident({ id: 8, manualResolvable: true })] }] });
    q('incident-more')!.click();
    await flushPromises();
    expect(calls.filter((c) => c.url === '/system/ops/incidents').map((c) => c.params?.cursor)).toEqual([undefined, '1']);
    expect(q('incident-row-8')).not.toBeNull();
    expect(q('incident-resolve-8')).not.toBeNull();
    expect(q('incident-more')).toBeNull();
    w.unmount();
  });

  it('確認時事件已被別人改過（409）提示並重新整理，送出時帶目前狀態', async () => {
    const { w } = await mountPage('/system/ops?tab=incidents', { ackFails: true });
    q('incident-ack-7')!.click();
    await flushPromises();
    const ack = calls.find((c) => c.url === '/system/ops/incidents/7/acknowledge')!;
    expect(bodyOf(ack)).toEqual({ expectedStatus: 'open' });
    expect(document.body.textContent).toContain('事件狀態已被別人改過');
    expect(calls.filter((c) => c.url === '/system/ops/incidents').length).toBeGreaterThan(1);
    w.unmount();
  });

  it('告警通道分頁：Demo 唯讀、寄信設定未完成時連到寄信設定', async () => {
    const { w } = await mountPage('/system/ops?tab=channel', {
      channel: { version: 'v1', enabled: false, toAddresses: [], mailLocale: { value: null, factory: 'zh-TW', options: ['zh-TW'] }, consecutiveFailures: 0, editable: false, mailConfigured: false },
    });
    expect(q('channel-readonly')).not.toBeNull();
    expect(q('channel-to-mail')?.getAttribute('href')).toBe('/system/mail');
    expect(q('channel-save')?.hasAttribute('disabled') || q('channel-save')?.getAttribute('aria-disabled') === 'true').toBe(true);
    w.unmount();
  });
});
