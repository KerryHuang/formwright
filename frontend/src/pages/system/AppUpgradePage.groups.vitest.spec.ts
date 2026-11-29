import { type mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi, type UpgradeGroup, type UpgradePreview } from 'src/services/api/dynamic-api';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import AppUpgradePage from './AppUpgradePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { previewAppUpgrade: vi.fn(), applyAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(), exportApp: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const zh = (s: string) => ({ 'zh-TW': s });
const group: UpgradeGroup = { code: 'audit', name: zh('稽核專員'), reason: 'new', choice: { mode: 'create' } };
const PREVIEW: UpgradePreview = {
  app: 'crm', name: zh('客戶'), fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, token: 't1', canApply: true,
  blockers: [], groups: [group], keyConflicts: [], items: [], counts: {}, warnings: [],
  masters: [{ id: 'partner', name: zh('往來對象'), fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, groups: [group], items: [], counts: {} }],
};

let mounted: ReturnType<typeof mount> | undefined;

describe('AppUpgradePage 群組對應 (#95 S9)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('應用程式與主檔的群組區都說明：沒勾到用它的項目就不會建立', async () => {
    api.previewAppUpgrade.mockResolvedValue(PREVIEW);
    api.getAdminGroups.mockResolvedValue([] as never);
    api.getApps.mockResolvedValue([] as never);
    mounted = await mountUpgradePage(AppUpgradePage, 'crm');
    for (const id of ['upgrade-groups', 'upgrade-master-groups'])
      expect(document.body.querySelector(`[data-testid="${id}"]`)!.textContent).toContain('沒勾到用它的項目就不會建立');
  });
});
