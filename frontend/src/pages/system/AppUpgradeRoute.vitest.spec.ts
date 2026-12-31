import { flushPromises } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import type { Component } from 'vue';
import type { RouteRecordRaw, Router } from 'vue-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import { routes } from 'src/router/routes';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { previewAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(), applyAppUpgrade: vi.fn() } }));
const api = vi.mocked(dynamicApi);
const preview = (app: string, item: string) => ({
  app, name: { 'zh-TW': app }, counts: {}, fromVersion: '1.0.0', toVersion: '1.1.0', token: `t-${app}`, canApply: true, hasBaseline: true, masters: [], groups: [], keyConflicts: [], warnings: [], blockers: [],
  masterNotApplied: [], items: [{
    id: `field:${app}.x`, section: 'fields', module: 'm', inCurrent: true, category: 'newOnly', label: { 'zh-TW': item }, applicable: true, defaultSelected: true, reason: null, detail: null,
    affectedRecords: null, dependsOn: [], properties: [], impacts: [], attachedPermissions: [],
  }],
});

describe('AppUpgradeRoute 更新頁的路由外層 (#598)', () => {
  let mounted: Awaited<ReturnType<typeof mountUpgradePage>> | undefined;
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.previewAppUpgrade.mockImplementation((key: string) => Promise.resolve(preview(key, key === 'crm' ? '客戶等級' : '工時')) as never);
    api.getAdminGroups.mockResolvedValue([]);
    api.getApps.mockResolvedValue([{ key: 'crm', name: { 'zh-TW': '客戶關係' }, modules: [] }, { key: 'wo', name: { 'zh-TW': '工令' }, modules: [] }] as never);
  });
  afterEach(() => { mounted?.unmount(); mounted = undefined; document.body.innerHTML = ''; });

  // 用路由表登記的那個元件：同一條路由換參數時 vue-router 會沿用元件，不會自己重建
  async function mountRoute() {
    const record = (function find(rows: readonly RouteRecordRaw[]): RouteRecordRaw | undefined {
      return rows.flatMap((x) => (x.path === 'system/apps/:key/upgrade' ? [x] : [find(x.children ?? [])])).find(Boolean);
    })(routes)!;
    const Page = (await (record.component as () => Promise<{ default: Component }>)()).default;
    mounted = await mountUpgradePage(Page, 'crm');
    return { Page, router: (mounted.findComponent(Page).vm as unknown as { $router: Router }).$router };
  }

  it('停在更新頁、網址換成另一個應用程式：清單與勾選都換成新的', async () => {
    const { router } = await mountRoute();
    const page = () => document.body.textContent ?? '';
    for (const b of document.body.querySelectorAll<HTMLElement>('[data-testid="upgrade-expand"]')) b.click();
    await flushPromises();
    expect(page()).toContain('客戶等級');

    await router.push('/system/apps/wo/upgrade');
    await flushPromises();
    for (const b of document.body.querySelectorAll<HTMLElement>('[data-testid="upgrade-expand"]')) b.click();
    await flushPromises();

    expect(api.previewAppUpgrade).toHaveBeenLastCalledWith('wo', {});
    expect(page()).toContain('工時');
    expect(page()).not.toContain('客戶等級');
  });

  // 套用中離開（換代號、回清單）：不擋離開，過期的請求不能動目前的頁面，結果改用通知說完整
  const MOVED = { code: 'fieldMoved', count: 3, detail: '交付單 · 備註 (甲 → 乙)' };
  const NOT_APPLIED = { groupId: 1, groupName: { 'zh-TW': '生管' }, item: { kind: 'field', moduleKey: 'p', moduleName: { 'zh-TW': '往來對象' }, name: { 'zh-TW': '電話' }, wanted: 'hidden', reason: 'wouldTighten' } };
  type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
  const OK = { warnings: ['整合「來源單據」已暫停'], masterNotApplied: [], fieldMoves: [] };
  const leaveWhileApplying = async (to: string) => {
    let done!: Pending;
    api.applyAppUpgrade.mockImplementation(() => new Promise((resolve, reject) => { done = { resolve: resolve as never, reject }; }) as never);
    const { Page, router } = await mountRoute();
    const notify = vi.spyOn(mounted!.findComponent(Page).vm.$q, 'notify');
    for (const id of ['upgrade-apply', 'upgrade-confirm-ok']) {
      document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`)!.click();
      await flushPromises();
    }
    await router.push(to);
    await flushPromises();
    return { done, router, notify };
  };
  const gone = async (to: string, settle: (done: Pending) => void) => {
    const { done, router, notify } = await leaveWhileApplying(to);
    const previews = api.previewAppUpgrade.mock.calls.length;
    settle(done);
    await flushPromises();
    expect(router.currentRoute.value.path).toBe(to);
    expect(document.body.querySelector('[data-testid="upgrade-done"]')).toBeNull();
    expect(notify).toHaveBeenCalledTimes(1);
    expect(api.previewAppUpgrade.mock.calls.slice(previews).filter(([k]) => k === 'crm')).toEqual([]);
    return notify.mock.calls[0]![0] as { type: string; message: string; caption?: string; timeout: number };
  };

  it.each(['/system/apps/wo/upgrade', '/system/apps'])('#598 套用中離開到 %s，成功：停在目前頁面，通知說是哪個積木包、欄位搬移與沒套用的權限', async (to) => {
    const note = await gone(to, (d) => d.resolve({ warnings: ['整合「來源單據」已暫停'], masterNotApplied: [NOT_APPLIED], fieldMoves: [MOVED] }));
    expect(note).toMatchObject({ type: 'warning', timeout: 0 });
    for (const s of ['crm', '1.1.0']) expect(note.message).toContain(s);
    for (const s of ['整合「來源單據」已暫停', '交付單 · 備註 (甲 → 乙)', '生管', '往來對象', '電話']) expect(note.caption).toContain(s);
  });

  it('#598 套用中換到另一個積木包，成功而且沒有要說明的：只通知完成，不把新的頁面導走', async () => {
    const note = await gone('/system/apps/wo/upgrade', (d) => d.resolve({ warnings: [], masterNotApplied: [], fieldMoves: [] }));
    expect(note.type).toBe('positive');
    expect(note.message).toContain('crm');
    expect(note.caption).toBeUndefined();
  });

  it.each([[409, 'upgradeStale'], [409, 'upgradeUnavailable'], [400, undefined], [500, undefined]])('#598 套用中換到另一個積木包，失敗 %s %s：通知說是哪個積木包沒更新，不重抓舊的預覽', async (status, code) => {
    const note = await gone('/system/apps/wo/upgrade', (d) => d.reject(Object.assign(new Error('欄位被引用'), { status, code, errors: status === 400 ? { x: ['欄位被引用'] } : undefined })));
    expect(note.type).toBe('negative');
    expect(note.message).toContain('crm');
  });

  // 通知綁定當次登入：內容是上一位管理者看得到的積木包、群組與欄位
  it.each([
    ['登出或 session 過期後成功', (d: Pending) => d.resolve(OK), false],
    ['登出或 session 過期後失敗', (d: Pending) => d.reject(Object.assign(new Error('欄位被引用'), { status: 400, errors: { x: ['欄位被引用'] } })), false],
    ['同一個帳號重新登入後成功', (d: Pending) => d.resolve(OK), true],
    ['同一個帳號重新登入後失敗', (d: Pending) => d.reject(Object.assign(new Error('欄位被引用'), { status: 500 })), true],
  ] as const)('#598 套用中離開，%s：不再顯示', async (_, settle, again) => {
    const identity = useIdentityStore();
    identity.setSession('admin');
    const { done, notify } = await leaveWhileApplying('/system/apps');
    identity.clear();
    if (again) identity.setSession('admin');
    settle(done);
    await flushPromises();
    expect(notify).not.toHaveBeenCalled();
  });

  it('#598 通知已經顯示才登出：收掉', async () => {
    useIdentityStore().setSession('admin');
    const { done, notify } = await leaveWhileApplying('/system/apps');
    const dismiss = vi.fn();
    notify.mockReturnValue(dismiss);
    done.resolve(OK);
    await flushPromises();
    expect(notify).toHaveBeenCalledTimes(1);
    expect(dismiss).not.toHaveBeenCalled();
    useIdentityStore().clear();
    expect(dismiss).toHaveBeenCalledTimes(1);
  });
});
