import { flushPromises } from '@vue/test-utils';
import type { Component } from 'vue';
import type { RouteRecordRaw, Router } from 'vue-router';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import { routes } from 'src/router/routes';

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { previewAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn() } }));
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
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.previewAppUpgrade.mockImplementation((key: string) => Promise.resolve(preview(key, key === 'crm' ? '客戶等級' : '工時')) as never);
    api.getAdminGroups.mockResolvedValue([]);
    api.getApps.mockResolvedValue([{ key: 'crm', name: { 'zh-TW': '客戶關係' }, modules: [] }, { key: 'wo', name: { 'zh-TW': '工令' }, modules: [] }] as never);
  });
  afterEach(() => { mounted?.unmount(); mounted = undefined; document.body.innerHTML = ''; });

  it('停在更新頁、網址換成另一個應用程式：清單與勾選都換成新的', async () => {
    // 用路由表登記的那個元件：同一條路由換參數時 vue-router 會沿用元件，不會自己重建
    const record = (function find(rows: readonly RouteRecordRaw[]): RouteRecordRaw | undefined {
      return rows.flatMap((x) => (x.path === 'system/apps/:key/upgrade' ? [x] : [find(x.children ?? [])])).find(Boolean);
    })(routes)!;
    const Page = (await (record.component as () => Promise<{ default: Component }>)()).default;
    mounted = await mountUpgradePage(Page, 'crm');
    const page = () => document.body.textContent ?? '';
    for (const b of document.body.querySelectorAll<HTMLElement>('[data-testid="upgrade-expand"]')) b.click();
    await flushPromises();
    expect(page()).toContain('客戶等級');

    await (mounted.findComponent(Page).vm as unknown as { $router: Router }).$router.push('/system/apps/wo/upgrade');
    await flushPromises();
    for (const b of document.body.querySelectorAll<HTMLElement>('[data-testid="upgrade-expand"]')) b.click();
    await flushPromises();

    expect(api.previewAppUpgrade).toHaveBeenLastCalledWith('wo', {});
    expect(page()).toContain('工時');
    expect(page()).not.toContain('客戶等級');
  });
});
