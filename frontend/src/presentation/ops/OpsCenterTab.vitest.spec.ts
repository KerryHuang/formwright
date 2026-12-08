import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { OpsCenterStatus, SentLogItem, TelemetryStatus, UpdateStatus } from 'src/domain/ops/ops-types';
import { HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import OpsCenterTab from './OpsCenterTab.vue';

const notify = vi.hoisted(() => vi.fn());
vi.mock('quasar', async (orig) => ({ ...(await orig<typeof import('quasar')>()), Notify: { create: notify, install: (o: { $q: { notify: unknown } }) => { o.$q.notify = notify; } } }));
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
let calls: Call[];
let w: ReturnType<typeof mount> | undefined;

const item = (o: Partial<SentLogItem> = {}): SentLogItem => ({
  id: 5, sentUtc: '2026-12-01T02:00:00Z', kind: 'telemetry', endpoint: 'https://ops.example.invalid/v1/reports', itemCount: 3, httpStatus: 202, resultCode: 'accepted', durationMs: 120, ...o,
});
const tel = (o: Partial<TelemetryStatus> = {}): TelemetryStatus => ({ enabled: true, intervalMinutes: 360, consent: 'wizard', installationId: 'a1b2c3d4-0000-4000-8000-000000000000', lastSent: item(), ...o });
const upd = (o: Partial<UpdateStatus> = {}): UpdateStatus => ({ enabled: true, currentVersion: '1.3.0', isDev: false, checkCooldownSeconds: 60, ...o });
const status = (o: Partial<OpsCenterStatus> = {}): OpsCenterStatus => ({ edition: 'OnPrem', configured: true, telemetry: tel(), update: upd(), ...o });

async function make(st: OpsCenterStatus, extra?: (c: Call) => unknown) {
  calls = mockHttp((c) => {
    const x = extra?.(c);
    if (x !== undefined) return x;
    if (c.url === '/system/ops/center' && c.method === 'get') return st;
    if (c.url === '/system/ops/center/sent' && c.method === 'get') return { items: [item()] };
    if (c.url === '/system/ops/center/sent/5') return { item: item(), payloadJson: '{"items":[{"fp":"abc"}]}' };
    return {};
  });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  w = mount(OpsCenterTab, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
  await flushPromises();
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const text = (id: string) => q(id)?.textContent?.replace(/\s+/g, ' ').trim() ?? '';
afterEach(() => { notify.mockClear(); w?.unmount(); document.body.innerHTML = ''; vi.restoreAllMocks(); });

describe('OpsCenterTab 匿名回報狀態句', () => {
  it('未設定網址', async () => {
    await make(status({ configured: false }));
    expect(text('center-telemetry-status')).toBe('未設定廠商維運中心網址，不會送出');
  });
  it('關閉', async () => {
    await make(status({ telemetry: tel({ enabled: false }) }));
    expect(text('center-telemetry-status')).toBe('關閉');
  });
  it('等待期：顯示開始時間', async () => {
    await make(status({ telemetry: tel({ consent: 'waiting', startsAtUtc: '2026-12-02T00:00:00Z' }) }));
    expect(text('center-telemetry-status')).toMatch(/^開啟，2026-12-02 \d\d:00 [+-]\d\d:\d\d 後開始送出$/);
  });
  it('審查 S1：等待期已過（noticed）照常顯示檢查間隔，不再顯示開始時間', async () => {
    await make(status({ telemetry: tel({ consent: 'noticed', startsAtUtc: '2026-12-02T00:00:00Z' }) }));
    expect(text('center-telemetry-status')).toBe('開啟，每 6 小時檢查一次');
  });
  it('尚未詢問：先通知管理員', async () => {
    await make(status({ telemetry: tel({ consent: 'notAsked' }) }));
    expect(text('center-telemetry-status')).toBe('開啟，第一次檢查時會先通知系統管理員');
  });
  it('開啟：間隔整除 60 顯示小時，否則顯示分鐘（間隔取自 API）', async () => {
    await make(status({ telemetry: tel({ intervalMinutes: 360 }) }));
    expect(text('center-telemetry-status')).toBe('開啟，每 6 小時檢查一次');
    w!.unmount();
    await make(status({ telemetry: tel({ intervalMinutes: 90 }) }));
    expect(text('center-telemetry-status')).toBe('開啟，每 90 分鐘檢查一次');
  });
  it('識別碼有值才顯示；retryAfter 加一行；可展開白名單', async () => {
    await make(status({ telemetry: tel({ installationId: undefined, retryAfterUtc: '2026-12-02T00:00:00Z' }) }));
    expect(q('center-installation')).toBeNull();
    expect(text('center-retry-after')).toContain('維運中心要求稍後再送');
    expect(text('telemetry-whitelist')).toContain('會送出哪些內容');
  });
  it('開關寫政策 ops.telemetryEnabled', async () => {
    await make(status(), (c) => (c.method === 'put' ? {} : undefined));
    await q('center-telemetry-toggle')!.click();
    await flushPromises();
    const put = calls.find((c) => c.method === 'put')!;
    expect(put.url).toBe('/system/policies/ops.telemetryEnabled');
    expect(JSON.parse(put.data as string)).toEqual({ value: false });
  });
});

describe('OpsCenterTab 新版本通知', () => {
  it('開發版：只顯示說明，不比對', async () => {
    await make(status({ update: upd({ isDev: true }) }));
    expect(text('center-update-dev')).toBe('開發版，不比對新版本');
    expect(q('center-update-latest')).toBeNull();
    expect(q('center-update-latest-none')).toBeNull();
  });
  it('有新版含安全修正：紅標與說明連結（新分頁、noopener）', async () => {
    await make(status({ update: upd({ latest: { version: '1.4.0', publishedUtc: '2026-12-01T00:00:00Z', notesUrl: 'https://example.invalid/notes', security: true, checkedUtc: '2026-12-02T00:00:00Z' } }) }));
    expect(text('center-update-latest')).toContain('有新版本 1.4.0');
    const badge = q('center-update-security')!;
    expect(badge.textContent).toContain('含安全修正');
    expect(badge.className).toContain('bg-negative');
    const a = q('center-update-notes') as HTMLAnchorElement;
    expect(a.target).toBe('_blank');
    expect(a.rel).toBe('noopener');
  });
  it('沒有新版：已是最新版本', async () => {
    await make(status());
    expect(text('center-update-latest-none')).toBe('已是最新版本');
    expect(q('center-update-security')).toBeNull();
  });
  it('立即檢查成功：刷新狀態與送出紀錄', async () => {
    await make(status(), (c) => (c.method === 'post' ? status() : undefined));
    const before = calls.filter((c) => c.url === '/system/ops/center' && c.method === 'get').length;
    q('center-check-now')!.click();
    await flushPromises();
    expect(calls.some((c) => c.method === 'post' && c.url === '/system/ops/center/check-update')).toBe(true);
    expect(calls.filter((c) => c.url === '/system/ops/center' && c.method === 'get').length).toBeGreaterThan(before);
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'positive' }));
  });
  it('立即檢查 409：依代碼顯示在地化訊息', async () => {
    await make(status(), (c) => (c.method === 'post' ? new HttpFail(409, { code: 'opsCenterNotConfigured', message: 'raw' }) : undefined));
    q('center-check-now')!.click();
    await flushPromises();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '未設定廠商維運中心網址' }));
  });
  it('立即檢查 429：顯示後端訊息（已帶秒數）', async () => {
    await make(status(), (c) => (c.method === 'post' ? new HttpFail(429, { code: 'opsCenterCheckTooSoon', message: '請 42 秒後再試' }) : undefined));
    q('center-check-now')!.click();
    await flushPromises();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '請 42 秒後再試' }));
  });
});

describe('OpsCenterTab 送出紀錄與雲端版', () => {
  it('點一列開詳細：原文縮排顯示、含 HTTP 狀態與結果', async () => {
    await make(status());
    q('center-sent-5')!.click();
    await flushPromises();
    expect(text('sent-detail-payload')).toContain('"fp": "abc"');
    expect(text('sent-detail')).toContain('202');
    expect(text('sent-detail')).toContain('已收下');
  });
  it('版本查詢沒有原文：顯示說明', async () => {
    await make(status(), (c) => (c.url === '/system/ops/center/sent/5' ? { item: item({ kind: 'updateCheck', itemCount: 0 }) } : undefined));
    q('center-sent-5')!.click();
    await flushPromises();
    expect(text('sent-detail-no-payload')).toBe('無原文（版本查詢不送資料）');
  });
  it('有 nextBeforeId 才顯示載入更多，載入後接在後面', async () => {
    await make(status(), (c) => {
      if (c.url === '/system/ops/center/sent' && c.method === 'get') return c.params?.beforeId ? { items: [item({ id: 3 })] } : { items: [item()], nextBeforeId: 5 };
      return undefined;
    });
    q('center-sent-more')!.click();
    await flushPromises();
    expect(calls.some((c) => c.params?.beforeId === 5)).toBe(true);
    expect(q('center-sent-3')).not.toBeNull();
    expect(q('center-sent-more')).toBeNull();
  });
  it('部署標籤 chip；雲端版只有一句說明', async () => {
    await make({ edition: 'Cloud', configured: false, label: 'demo' });
    expect(text('center-label')).toContain('demo');
    expect(text('center-cloud')).toContain('下一版提供');
    expect(q('center-telemetry')).toBeNull();
  });
});
