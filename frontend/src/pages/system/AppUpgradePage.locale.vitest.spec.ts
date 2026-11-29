import { flushPromises, type mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi, type UpgradePreview } from 'src/services/api/dynamic-api';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import AppUpgradePage from './AppUpgradePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { previewAppUpgrade: vi.fn(), applyAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(), exportApp: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const PREVIEW: UpgradePreview = {
  app: 'crm', name: { 'zh-TW': '客戶' }, fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, token: 't1', canApply: true,
  blockers: [], groups: [], keyConflicts: [], counts: {}, masters: [], warnings: [],
  items: [{
    id: 'permission:ord:1', section: 'permissions', module: 'ord', label: { 'zh-TW': '訂單：業務', 'en-US': 'Orders: Sales' },
    category: 'newOnly', defaultSelected: true, applicable: true, reason: null, dependsOn: [], properties: [], attachedPermissions: [], inCurrent: true,
  }],
};

let mounted: ReturnType<typeof mount> | undefined;

describe('AppUpgradePage 切換語系', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('項目標題照目前語系從多語 label 挑字，不用重新預覽', async () => {
    api.previewAppUpgrade.mockResolvedValue(PREVIEW);
    api.getAdminGroups.mockResolvedValue([] as never);
    api.getApps.mockResolvedValue([] as never);
    mounted = await mountUpgradePage(AppUpgradePage, 'crm');
    const title = () => document.body.querySelector('[data-testid="upgrade-item"]')!.textContent;
    expect(title()).toContain('訂單：業務');

    (mounted.findComponent(AppUpgradePage).vm.$i18n as { locale: string }).locale = 'en-US';
    await flushPromises();

    expect(title()).toContain('Orders: Sales');
    expect(api.previewAppUpgrade).toHaveBeenCalledTimes(1);
  });
});
