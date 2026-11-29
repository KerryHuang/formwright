import { flushPromises, type mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { dynamicApi, type UpgradePreview } from 'src/services/api/dynamic-api';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import AppUpgradePage from './AppUpgradePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { previewAppUpgrade: vi.fn(), applyAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(), exportApp: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const zh = (s: string) => ({ 'zh-TW': s });
const CONFLICTED: UpgradePreview = {
  app: 'crm', name: zh('客戶'), fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, token: 't1', canApply: false,
  blockers: [], groups: [], keyConflicts: [{ moduleCode: 'visit', key: 'crm-visit' }], counts: {}, masters: [], warnings: [],
  items: [{
    id: 'module:visit', section: 'modules', module: 'visit', label: zh('拜訪紀錄'), category: 'added', defaultSelected: true, applicable: true,
    reason: null, dependsOn: [], properties: [], attachedPermissions: [], inCurrent: false,
  }],
};

const zhModuleKeyInvalid = '代碼格式不正確';
let mounted: ReturnType<typeof mount> | undefined;
const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const input = () => find('upgrade-module-key')!.closest('.q-field')!.querySelector('input') ?? (find('upgrade-module-key') as HTMLInputElement);

async function type(value: string) {
  const el = input();
  el.value = value;
  el.dispatchEvent(new Event('input'));
  await flushPromises();
  el.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
  el.dispatchEvent(new KeyboardEvent('keyup', { key: 'Enter' }));
  await flushPromises();
}

describe('AppUpgradePage 新模組代號撞名 (#95 S6)', () => {
  beforeEach(async () => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.previewAppUpgrade.mockImplementation(async (_key, body) =>
      body?.moduleKeys?.visit ? { ...CONFLICTED, token: 't2', canApply: true, keyConflicts: [] } : CONFLICTED);
    api.getAdminGroups.mockResolvedValue([] as never);
    api.getApps.mockResolvedValue([] as never);
    mounted = await mountUpgradePage(AppUpgradePage, 'crm');
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('阻擋橫幅說明撞名的模組與代號', () => {
    expect(find('upgrade-blockers')!.textContent).toContain('模組「拜訪紀錄」的代號 crm-visit 已被使用');
  });

  it('輸入新代號後帶 moduleKeys 重新預覽，撞名解除', async () => {
    await type('crm-visit-2');
    expect(api.previewAppUpgrade).toHaveBeenLastCalledWith('crm', { moduleKeys: { visit: 'crm-visit-2' } });
    expect(find('upgrade-blockers')).toBeNull();
    expect(input().value).toBe('crm-visit-2');
  });

  it('格式不對只提示、不送出', async () => {
    await type('Bad Key');
    expect(api.previewAppUpgrade).toHaveBeenCalledTimes(1);
    expect(document.body.textContent).toContain(zhModuleKeyInvalid);
  });
});
