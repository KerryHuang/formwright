import { type mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import viVN from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { groupChoiceOptions } from 'src/presentation/dynamic/apps/group-choice';
import groupChoiceSource from 'src/presentation/dynamic/apps/group-choice.ts?raw';
import { dynamicApi, type UpgradeGroup, type UpgradePreview } from 'src/services/api/dynamic-api';
import { mountUpgradePage } from 'src/test-utils/mount-upgrade-page';
import AppUpgradePage from './AppUpgradePage.vue';
import pageSource from './AppUpgradePage.vue?raw';

// #573：標點由語系字串提供，越文、泰文介面不出現全形冒號
vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { previewAppUpgrade: vi.fn(), applyAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(), exportApp: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const group: UpgradeGroup = { code: 'audit', name: { 'zh-TW': 'Auditors' }, reason: 'new', choice: { mode: 'create' } };
const PREVIEW: UpgradePreview = {
  app: 'crm', name: { 'zh-TW': 'CRM' }, fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, token: 't1', canApply: true,
  blockers: [], groups: [group], keyConflicts: [], items: [], counts: {}, warnings: [], masters: [],
};

let mounted: ReturnType<typeof mount> | undefined;

describe('#573 群組對應的冒號跟著語系', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it.each(Object.entries({ 'zh-TW': zhTW, 'en-US': enUS, th, vi: viVN }))('下拉選項用 %s 的冒號', (_, messages) => {
    const [first] = groupChoiceOptions([{ id: 7, nameI18n: { 'zh-TW': 'Sales' } }],
      { mapTo: 'Map', colon: messages.tasks.colon, create: 'c', skip: 's' }, (n) => n['zh-TW']!);
    expect(first!.label).toBe(`Map${messages.tasks.colon}Sales`);
  });

  it.each(Object.entries({ 'en-US': enUS, th, vi: viVN }))('更新頁的群組說明在 %s 沒有全形冒號', async (code, messages) => {
    api.previewAppUpgrade.mockResolvedValue(PREVIEW);
    api.getAdminGroups.mockResolvedValue([] as never);
    api.getApps.mockResolvedValue([] as never);
    mounted = await mountUpgradePage(AppUpgradePage, 'crm', code, messages);
    const text = document.body.querySelector('[data-testid="upgrade-groups"]')!.textContent!;
    expect(text).toContain(`(audit)${messages.tasks.colon.trim()}`);
    expect(text).not.toContain('：');
  });

  it('更新頁與群組下拉的程式裡沒有寫死的全形冒號、分號', () => {
    for (const source of [pageSource, groupChoiceSource]) {
      const code = source.replace(/<!--[\s\S]*?-->|\/\*[\s\S]*?\*\/|^\s*\/\/.*$/gm, '');
      expect(code.split('\n').filter((l) => /[：；]/.test(l))).toEqual([]);
    }
  });
});
