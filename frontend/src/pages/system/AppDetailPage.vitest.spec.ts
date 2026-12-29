import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, type Router } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import {
  dynamicApi, type AppDetail, type AppInfo, type AppIntegrationInfo, type AppGroupMap, type GroupMapPreview,
} from 'src/services/api/dynamic-api';
import AppDetailPage from './AppDetailPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getMe: vi.fn(), getApps: vi.fn(), getApp: vi.fn(), getAppPackages: vi.fn(), closeApp: vi.fn(), reopenApp: vi.fn(),
    getAppDeleteCheck: vi.fn(), deleteApp: vi.fn(), exportApp: vi.fn(), getAppExportWarnings: vi.fn(),
    setAppIntegration: vi.fn(), retryAppIntegration: vi.fn(), getCatchUpCandidates: vi.fn(), catchUpRecord: vi.fn(),
    getAppGroupMap: vi.fn(), previewAppGroupMap: vi.fn(), setAppGroupMap: vi.fn(), getAdminGroups: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);
const zh = (s: string) => ({ 'zh-TW': s });
const D = zhTW.apps.detail;

const app = (key: string, name: string, status: AppInfo['status'] = 'Open', extra: Partial<AppInfo> = {}): AppInfo => ({
  key, name: zh(name), kind: 'app', packageVersion: '1.0.0', status, rowVersion: 'r', modules: [], dependents: [], unaffiliatedReferrers: [], warnings: [], ...extra,
});
const integration = (status: AppIntegrationInfo['status'], extra: Partial<AppIntegrationInfo> = {}): AppIntegrationInfo => ({
  code: 'purchase-inbound', name: zh('採購轉進貨'), enabled: status !== 'Disabled', installed: status !== 'Waiting', status, reason: null,
  onPartnerClosed: 'skip', partners: [{ id: 'purchase', modules: ['po'] }], catchUp: [], ...extra,
});
const detail = (extra: Partial<AppDetail> = {}): AppDetail => ({
  ...app('inventory', '庫存'), packageVersion: '1.2.0', formatVersion: 40, source: 'builtIn',
  requires: { apps: [], entities: [], masters: [{ id: 'bp', modules: ['bp'] }] },
  modules: [{ code: 'stock', key: 'stock-doc', id: 1, name: zh('庫存單'), status: 'Active' }],
  dependents: ['mes'], unaffiliatedReferrers: ['my-notes'], integrations: [], upgrade: null, ...extra,
});
const groupMap: AppGroupMap = {
  available: true,
  groups: [
    { code: 'sales', name: zh('業務'), status: 'mapped', groupId: 7, groupName: zh('業務部'), substitutions: [] },
    {
      code: 'boss', name: zh('主管'), status: 'unmapped', groupId: null, groupName: null,
      substitutions: [{
        flow: 'f1', flowName: zh('請購核准'), moduleKey: 'po', stage: 's1', stageName: zh('主管核准'), group: 'boss', groupName: zh('主管'),
        kind: 'approvers', replacedBy: 'policyDefault',
      }],
    },
  ],
};
const preview: GroupMapPreview = {
  token: 'tok-1', group: 'sales', groupName: zh('業務'), currentGroupId: 7, currentGroupName: zh('業務部'), targetGroupId: 9, targetGroupName: zh('業務二組'),
  modules: [{
    moduleKey: 'stock-doc', moduleName: zh('庫存單'),
    changes: [
      { added: true, actions: ['add', 'edit'], before: [], after: ['own'] },
      { added: false, actions: ['read'], before: ['own'], after: ['group'] },
    ],
  }],
  fields: [{ moduleKey: 'stock-doc', moduleName: zh('庫存單'), fieldId: 3, fieldName: zh('成本'), before: 'hidden', after: 'readOnly' }],
  options: [], notApplied: [], skipped: [{ kind: 'module', code: 'gone', name: zh('已刪的單') }], substitutions: [],
};

let mounted: ReturnType<typeof mount> | undefined;
let router: Router;
interface MountOptions { isSystemAdmin?: boolean; permissionAdmin?: boolean; edit?: boolean; apps?: AppInfo[] }
async function mountPage(d: AppDetail, o: MountOptions = {}) {
  const edit = o.edit ?? true;
  api.getMe.mockResolvedValue({
    isSystemAdmin: o.isSystemAdmin ?? true, permissionAdmin: o.permissionAdmin ?? true, designer: { read: true, add: edit, edit, delete: edit },
  } as never);
  api.getApp.mockResolvedValue(d);
  api.getApps.mockResolvedValue(o.apps ?? [d, app('purchase', '採購', 'Closed'), app('mes', '製造'), app('bp', '往來對象', 'Open', { kind: 'master' })]);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const stub = { template: '<i/>' };
  router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/system/apps', component: stub }, { path: '/system/apps/:key', component: AppDetailPage }, { path: '/system/apps/:key/upgrade', component: stub },
      { path: '/system/dynamic-modules/:moduleKey', component: stub },
      { path: '/system/dynamic-modules/:moduleKey/approval-flows/:flowKey', name: 'flow-designer', component: stub },
    ],
  });
  await router.push(`/system/apps/${d.key}`);
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppDetailPage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, createPinia(), router,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
}
const q = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const all = (id: string) => [...document.body.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`)];
const click = async (el: HTMLElement | null) => { el!.click(); await flushPromises(); };
const disabled = (el: HTMLElement | null) => (el as HTMLButtonElement).disabled;
const pick = async (testid: string, value: string) => {
  mounted!.findAllComponents(quasar.QSelect).find((s) => s.vm.$attrs['data-testid'] === testid)!.vm.$emit('update:modelValue', value);
  await flushPromises();
};

describe('AppDetailPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(() => {});
    api.getAppGroupMap.mockResolvedValue(groupMap);
    api.getAppPackages.mockResolvedValue([]);
    api.getAdminGroups.mockResolvedValue([{ id: 7, nameI18n: zh('業務部') }, { id: 9, nameI18n: zh('業務二組') }] as never);
    api.previewAppGroupMap.mockResolvedValue(preview);
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; vi.restoreAllMocks(); });

  it('列出摘要、成員模組與相依，成員與已開啟的相依積木包可以點進去', async () => {
    await mountPage(detail());
    expect(q('app-detail-title')!.textContent).toContain('庫存');
    const summary = q('app-detail-summary')!.textContent!;
    for (const s of ['1.2.0', D.sourceBuiltIn, '40', zhTW.apps.status.Open, D.kindApp]) expect(summary).toContain(s);
    expect(q('app-member-link')!.getAttribute('href')).toBe('/system/dynamic-modules/stock-doc');
    expect(q('app-members')!.textContent).toContain(zhTW.designer.moduleStatus.Active);
    const relations = q('app-relations')!;
    expect([...relations.querySelectorAll('a')].map((a) => [a.textContent!.trim(), a.getAttribute('href')])).toEqual([
      ['往來對象', '/system/apps/bp'], ['製造', '/system/apps/mes'],
    ]);
    expect(relations.textContent).toContain('my-notes');
  });

  it('關閉沿用清單的對話框；共用主檔不出現關閉與刪除', async () => {
    api.closeApp.mockResolvedValue({ app: app('inventory', '庫存', 'Closed'), closed: ['inventory'], warnings: [] });
    await mountPage(detail({ dependents: [] }));
    await click(q('app-close'));
    await click(q('close-confirm'));
    expect(api.closeApp).toHaveBeenCalledWith('inventory', false);
    mounted?.unmount(); document.body.innerHTML = '';

    await mountPage(detail({ key: 'bp', kind: 'master' }));
    expect(q('app-close')).toBeNull();
    expect(q('app-delete')).toBeNull();
    expect(q('app-master-hint')).not.toBeNull();
  });

  it('找不到積木包：顯示說明，不留空白頁', async () => {
    await mountPage(detail());
    mounted?.unmount(); document.body.innerHTML = '';
    const d = detail();
    const p = mountPage(d);
    api.getApp.mockRejectedValue({ status: 404 });
    await p;
    expect(q('app-detail-not-found')!.textContent).toContain(D.notFound);
  });

  describe('整合', () => {
    it('等待：用夥伴名稱寫出誰沒開', async () => {
      await mountPage(detail({ integrations: [integration('Waiting', { reason: 'waiting: 等待 purchase' })] }));
      expect(q('integration-status')!.textContent).toContain('等待');
      expect(q('integration-reason')!.textContent).toContain('採購沒開');
      expect(q('integration-suspended-note')).toBeNull();
    });

    it('T-V35 暫停：顯示原因與「期間的單據不會補連動」，並連到補連動', async () => {
      await mountPage(detail({ integrations: [integration('Suspended', { reason: 'suspended: 夥伴 purchase 不在', catchUp: [{ event: 'ev1', name: zh('進貨') }] })] }));
      expect(q('integration-reason')!.textContent).toContain('採購沒開');
      expect(q('integration-suspended-note')!.textContent).toContain(D.integration.suspendedNote);
      await click(q('integration-catch-up'));
      expect(q('catch-up-inactive')!.textContent).toContain(D.catchUp.inactive);
      expect(api.getCatchUpCandidates).not.toHaveBeenCalled();
    });

    it('受阻：顯示後端原因並可重試；停用先確認再送', async () => {
      api.retryAppIntegration.mockResolvedValue(detail());
      api.setAppIntegration.mockResolvedValue(detail());
      await mountPage(detail({ integrations: [integration('Blocked', { reason: 'conflict: 欄位代號撞名' })] }));
      expect(q('integration-reason')!.textContent).toContain('欄位代號撞名');
      expect(q('integration-reason')!.textContent).not.toContain('conflict:');
      await click(q('integration-retry'));
      expect(api.retryAppIntegration).toHaveBeenCalledWith('inventory', 'purchase-inbound');
      await click(q('integration-toggle'));
      expect(api.setAppIntegration).not.toHaveBeenCalled();
      await click(q('integration-disable-confirm'));
      expect(api.setAppIntegration).toHaveBeenCalledWith('inventory', 'purchase-inbound', false);
    });

    it('沒有設計器編輯權限：啟停與重試停用並寫原因', async () => {
      await mountPage(detail({ integrations: [integration('Blocked')] }), { edit: false });
      expect(disabled(q('integration-toggle'))).toBe(true);
      expect(disabled(q('integration-retry'))).toBe(true);
      expect(q('integration-readonly')!.textContent).toContain(D.integration.readonlyHint);
    });

    it('補連動：列候選、逐筆執行、帶冪等金鑰，做完的從清單拿掉', async () => {
      api.getCatchUpCandidates.mockResolvedValueOnce({ items: [{ id: 11, title: 'PO-1' }, { id: 12, title: null }], hasMore: true, next: 12 })
        .mockResolvedValueOnce({ items: [{ id: 20, title: 'PO-9' }], hasMore: false, next: null });
      api.catchUpRecord.mockResolvedValue({});
      await mountPage(detail({ integrations: [integration('Active', { catchUp: [{ event: 'ev1', name: zh('進貨') }] })] }));
      await click(q('integration-catch-up'));
      expect(api.getCatchUpCandidates).toHaveBeenCalledWith('inventory', 'purchase-inbound', 'ev1', undefined);
      expect(all('catch-up-candidate').map((x) => x.textContent)).toEqual([expect.stringContaining('PO-1'), expect.stringContaining('#12')]);
      await click(all('catch-up-candidate')[0]!.querySelector('button'));
      expect(api.catchUpRecord).toHaveBeenCalledWith(11, 'ev1', expect.any(String));
      expect(all('catch-up-candidate')).toHaveLength(1);
      await click(q('catch-up-more'));
      expect(api.getCatchUpCandidates).toHaveBeenLastCalledWith('inventory', 'purchase-inbound', 'ev1', 12);
      expect(all('catch-up-candidate')).toHaveLength(2);
    });
  });

  it('T-V39 沒有新版也能下載匯出檔；有警告開對話框', async () => {
    api.exportApp.mockResolvedValue({ blob: new Blob(['{}']), fileName: 'inventory.app.json', warningCount: 1 });
    api.getAppExportWarnings.mockResolvedValue({ warnings: ['略過一個設定'], nameFills: [], otherWarnings: ['略過一個設定'] });
    await mountPage(detail());
    expect(q('app-upgrade')).toBeNull();
    await click(q('app-export'));
    expect(api.exportApp).toHaveBeenCalledWith('inventory');
    expect(all('export-other-warning').map((n) => n.textContent!.trim())).toEqual(['略過一個設定']);
  });

  describe('群組對應', () => {
    it('列出目前對應；開啟時略過的群組附頂替清單與到設計器的連結', async () => {
      await mountPage(detail());
      const rows = all('group-map-row');
      expect(rows).toHaveLength(2);
      expect(rows[0]!.textContent).toContain('業務部');
      expect(rows[1]!.textContent).toContain(D.groupMap.unmapped);
      const subst = q('group-map-substitutions')!;
      expect(subst.textContent).toContain(D.groupMap.substHint);
      expect(subst.textContent).toContain('請購核准');
      expect(subst.querySelector('[data-testid="subst-link"]')).not.toBeNull();
    });

    it('沒有權限設定權：看得到對應，「調整」停用並寫原因', async () => {
      await mountPage(detail(), { permissionAdmin: false });
      expect(all('group-map-row')).toHaveLength(2);
      expect(all('group-map-adjust').every(disabled)).toBe(true);
      expect(q('group-map-no-permission')!.textContent).toContain(D.groupMap.noPermission);
    });

    it('沒有套件內容（範本、更新功能上線前開啟）：說明不能調整', async () => {
      api.getAppGroupMap.mockResolvedValue({ available: false, groups: [] });
      await mountPage(detail());
      expect(q('group-map-unavailable')!.textContent).toContain(D.groupMap.unavailable);
    });

    it('選目標後預覽會加的權限，套用帶回 token，完成後提醒原群組的權限沒有移除', async () => {
      api.setAppGroupMap.mockResolvedValue({ ...preview, substitutions: groupMap.groups[1]!.substitutions });
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      expect(disabled(q('group-map-apply'))).toBe(true);
      await pick('group-map-target', 'map:9');
      expect(api.previewAppGroupMap).toHaveBeenCalledWith('inventory', { group: 'sales', mode: 'map', groupId: 9 });
      const text = q('group-map-preview')!.textContent!;
      for (const s of ['庫存單', '可新增、可編輯', '本人 → 同群組', '成本', '隱藏 → 唯讀', '已刪的單']) expect(text).toContain(s);
      expect(q('group-map-kept')!.textContent).toContain('業務部');
      await click(q('group-map-apply'));
      expect(api.setAppGroupMap).toHaveBeenCalledWith('inventory', 'sales', { mode: 'map', groupId: 9, token: 'tok-1' });
      expect(q('group-map-done')!.textContent).toContain('業務二組');
      expect(q('group-map-done')!.textContent).toContain('業務部');
    });

    it('建立新群組：名稱預設帶積木包群組名，可改；空白不能套用', async () => {
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      await pick('group-map-target', 'create');
      expect(api.previewAppGroupMap).toHaveBeenLastCalledWith('inventory', { group: 'sales', mode: 'create', name: '業務' });
      const input = mounted!.findAllComponents(quasar.QInput).find((s) => s.vm.$attrs['data-testid'] === 'group-map-name')!;
      input.vm.$emit('update:modelValue', '業務二組');
      await flushPromises();
      expect(api.previewAppGroupMap).toHaveBeenLastCalledWith('inventory', { group: 'sales', mode: 'create', name: '業務二組' });
      input.vm.$emit('update:modelValue', ' ');
      await flushPromises();
      expect(disabled(q('group-map-apply'))).toBe(true);
    });

    it('預覽失敗（同名群組）：顯示後端訊息，不能套用', async () => {
      api.previewAppGroupMap.mockRejectedValue({ status: 400, errors: { name: ['已有同名群組「業務」，請改選對應'] } });
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      await pick('group-map-target', 'create');
      expect(q('group-map-error')!.textContent).toContain('已有同名群組');
      expect(disabled(q('group-map-apply'))).toBe(true);
    });

    it('套用時內容已變（409 groupMapStale）：重新預覽，不自動重送', async () => {
      api.setAppGroupMap.mockRejectedValue({ status: 409, code: 'groupMapStale' });
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      await pick('group-map-target', 'map:9');
      api.previewAppGroupMap.mockResolvedValue({ ...preview, token: 'tok-2' });
      await click(q('group-map-apply'));
      expect(api.previewAppGroupMap).toHaveBeenCalledTimes(2);
      expect(api.setAppGroupMap).toHaveBeenCalledTimes(1);
      expect(q('group-map-stale')).not.toBeNull();
      expect(q('group-map-done')).toBeNull();
    });
  });
});
