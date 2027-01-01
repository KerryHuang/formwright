import { onlineManager, QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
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
    setAppIntegration: vi.fn(), setAppIntegrationNotify: vi.fn(), retryAppIntegration: vi.fn(), getCatchUpCandidates: vi.fn(), catchUpRecord: vi.fn(),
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
  onPartnerClosed: 'skip', partners: [{ id: 'purchase', modules: ['po'] }], catchUp: [], notifyEvents: [], ...extra,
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
const pick = async (testid: string, value: unknown) => {
  mounted!.findAllComponents(quasar.QSelect).find((s) => s.vm.$attrs['data-testid'] === testid)!.vm.$emit('update:modelValue', value);
  await flushPromises();
};

const retryIn = (id: string) => q(id)!.querySelector<HTMLElement>('[data-testid="load-retry"]');

describe('AppDetailPage', () => {
  let saved: string[] = [];
  beforeEach(() => {
    vi.clearAllMocks();
    saved = [];
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    URL.createObjectURL = vi.fn(() => 'blob:x');
    URL.revokeObjectURL = vi.fn();
    vi.spyOn(HTMLAnchorElement.prototype, 'click').mockImplementation(function (this: HTMLAnchorElement) { saved.push(this.download); });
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

  it('載入失敗（不是 404）：和找不到分開，可以重新載入', async () => {
    const p = mountPage(detail());
    api.getApp.mockRejectedValueOnce({ status: 500, message: '伺服器忙線' });
    await p;
    expect(q('app-detail-not-found')).toBeNull();
    expect(q('app-detail-error')!.textContent).toContain('伺服器忙線');
    await click(retryIn('app-detail-error'));
    expect(q('app-detail-error')).toBeNull();
    expect(q('app-detail-summary')).not.toBeNull();
  });

  describe('整合', () => {
    it('夥伴清單載入失敗：不寫成「沒開」，重新載入後照實際狀態', async () => {
      const p = mountPage(detail({ integrations: [integration('Waiting', { reason: 'waiting: 等待 purchase' })] }));
      api.getApps.mockRejectedValueOnce({ status: 500 });
      await p;
      expect(q('integration-reason')!.textContent).toBe(D.integration.partnersFailed);
      expect(q('app-names-failed')!.textContent).toContain(D.namesFailed);
      await click(retryIn('app-names-failed'));
      expect(q('app-names-failed')).toBeNull();
      expect(q('integration-reason')!.textContent).toContain('採購沒開');
    });

    it('夥伴清單還在載入：先不寫原因', async () => {
      const p = mountPage(detail({ integrations: [integration('Waiting', { reason: 'waiting: 等待 purchase' })] }));
      api.getApps.mockReturnValue(new Promise(() => {}));
      await p;
      expect(q('integration-status')).not.toBeNull();
      expect(q('integration-reason')).toBeNull();
    });

    it('補連動第一次就載入失敗：不顯示「沒有單據」，可以重新載入；換頁失敗從同一頁再試', async () => {
      api.getCatchUpCandidates.mockRejectedValueOnce({ status: 500 })
        .mockResolvedValueOnce({ items: [{ id: 11, title: 'PO-1' }], hasMore: true, next: 11 })
        .mockRejectedValueOnce({ status: 500 })
        .mockResolvedValueOnce({ items: [{ id: 20, title: 'PO-9' }], hasMore: false, next: null });
      await mountPage(detail({ integrations: [integration('Active', { catchUp: [{ event: 'ev1', name: zh('進貨') }] })] }));
      await click(q('integration-catch-up'));
      expect(q('catch-up-empty')).toBeNull();
      await click(retryIn('catch-up-failed'));
      expect(all('catch-up-candidate')).toHaveLength(1);
      await click(q('catch-up-more'));
      expect(q('catch-up-more')).toBeNull();
      await click(retryIn('catch-up-failed'));
      expect(api.getCatchUpCandidates).toHaveBeenLastCalledWith('inventory', 'purchase-inbound', 'ev1', 11);
      expect(all('catch-up-candidate')).toHaveLength(2);
      expect(q('catch-up-failed')).toBeNull();
    });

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

    it.each(['integration-retry', 'integration-toggle'])('#598 恢復後還有欄位讀舊來源（%s）：逐條通知，重抓後列在這個整合下面', async (button) => {
      const lines = ['「公式引用方」的欄位「三倍」看起來仍讀舊來源', '「公式引用方」的欄位「兩倍」看起來仍讀舊來源'];
      const enable = button === 'integration-toggle';
      api.retryAppIntegration.mockResolvedValue(detail({ warnings: lines }));
      api.setAppIntegration.mockResolvedValue(detail({ warnings: lines }));
      await mountPage(detail({ integrations: [integration(enable ? 'Disabled' : 'Blocked')] }));
      expect(q('integration-notice')).toBeNull();
      const notify = vi.spyOn(mounted!.findComponent(AppDetailPage).vm.$q, 'notify');
      api.getApp.mockResolvedValue(detail({ integrations: [integration('Active', { notices: lines })] }));

      await click(q(button));

      for (const message of lines) expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message, timeout: 0 }));
      expect([...document.body.querySelectorAll('[data-testid="integration-notice"]')].map((e) => e.textContent?.trim())).toEqual(lines);
    });

    it('沒有設計器編輯權限：啟停與重試停用並寫原因', async () => {
      await mountPage(detail({ integrations: [integration('Blocked')] }), { edit: false });
      expect(disabled(q('integration-toggle'))).toBe(true);
      expect(disabled(q('integration-retry'))).toBe(true);
      expect(q('integration-readonly')!.textContent).toContain(D.integration.readonlyHint);
    });

    describe('變更通知的群組 #576', () => {
      const event = (groups: AppIntegrationInfo['notifyEvents'][number]['groups'], token = 't1', name = '確認建工令') => [{ event: 'ev1', name: zh(name), groups, token }];
      const picked = () => mounted!.findAllComponents(quasar.QSelect).find((s) => s.vm.$attrs['data-testid'] === 'integration-notify-groups')!.props('modelValue');
      const line = () => q('integration-notify')!.textContent!;

      it('沒有宣告通知的整合不列；空的寫不通知任何人', async () => {
        await mountPage(detail({ integrations: [integration('Active')] }));
        expect(q('integration-notify')).toBeNull();
        mounted!.unmount();
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }));
        expect(line()).toContain('確認建工令');
        expect(line()).toContain(D.integration.notify.nobody);
      });

      it('多選後儲存：送整份清單，重抓後顯示新的群組', async () => {
        await mountPage(detail({ integrations: [integration('Disabled', { notifyEvents: event([{ id: 7, name: zh('業務部') }]) })] }));
        expect(line()).toContain('業務部');
        await click(q('integration-notify-adjust'));
        expect(q('integration-notify-dialog')!.textContent).toContain(D.integration.notify.hint);
        expect(mounted!.findAllComponents(quasar.QSelect).find((s) => s.vm.$attrs['data-testid'] === 'integration-notify-groups')!.props('modelValue')).toEqual([7]);
        await pick('integration-notify-groups', [7, 9]);
        api.setAppIntegrationNotify.mockResolvedValue(detail());
        api.getApp.mockResolvedValue(detail({ integrations: [integration('Disabled', { notifyEvents: event([{ id: 7, name: zh('業務部') }, { id: 9, name: zh('業務二組') }]) })] }));

        await click(q('integration-notify-save'));

        expect(api.setAppIntegrationNotify).toHaveBeenCalledWith('inventory', 'purchase-inbound', 'ev1', [7, 9], 't1');
        expect(line()).toContain('業務二組');
      });

      it('全部拿掉照樣能存；失敗時留在對話框寫原因', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 7, name: zh('業務部') }]) })] }));
        await click(q('integration-notify-adjust'));
        await pick('integration-notify-groups', []);
        api.setAppIntegrationNotify.mockRejectedValue({ status: 400, errors: { groupIds: ['通知群組「7」不存在'] } });

        await click(q('integration-notify-save'));

        expect(api.setAppIntegrationNotify).toHaveBeenCalledWith('inventory', 'purchase-inbound', 'ev1', [], 't1');
        expect(q('integration-notify-error')!.textContent).toContain('通知群組「7」不存在');
      });

      it('群組清單載入失敗：不能存，可重試', async () => {
        api.getAdminGroups.mockRejectedValueOnce({ status: 500 });
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }));
        await click(q('integration-notify-adjust'));
        expect(disabled(q('integration-notify-save'))).toBe(true);
        await click(retryIn('integration-notify-groups-failed'));
        expect(disabled(q('integration-notify-save'))).toBe(false);
      });

      it('載入過的群組清單重抓失敗：也不能存', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }));
        await click(q('integration-notify-adjust'));
        api.setAppIntegrationNotify.mockRejectedValue({ status: 400, errors: { groupIds: ['通知群組「7」不存在'] } });
        api.getAdminGroups.mockRejectedValueOnce({ status: 500 });
        await click(q('integration-notify-save'));
        expect(disabled(q('integration-notify-save'))).toBe(true);
        await click(retryIn('integration-notify-groups-failed'));
        expect(disabled(q('integration-notify-save'))).toBe(false);
      });

      it('這次新選的群組剛被別人刪掉（400）：標出來，移除後才能存，用原來的版本', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 7, name: zh('業務部') }]) })] }));
        await click(q('integration-notify-adjust'));
        await pick('integration-notify-groups', [7, 9]);
        api.setAppIntegrationNotify.mockRejectedValueOnce({ status: 400, errors: { groupIds: ['通知群組「9」不存在'] } });
        api.getAdminGroups.mockResolvedValue([{ id: 7, nameI18n: zh('業務部') }] as never);
        await click(q('integration-notify-save'));
        expect(q('integration-notify-missing')!.textContent).toContain('業務二組');
        expect(disabled(q('integration-notify-save'))).toBe(true);
        await pick('integration-notify-groups', [7]);
        expect(q('integration-notify-missing')).toBeNull();
        api.setAppIntegrationNotify.mockResolvedValue(detail());
        await click(q('integration-notify-save'));
        expect(api.setAppIntegrationNotify).toHaveBeenLastCalledWith('inventory', 'purchase-inbound', 'ev1', [7], 't1');
      });

      it('原本的收件群組被別人刪掉（409）：載入少了它的新設定與版本，再確認才送', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 7, name: zh('業務部') }, { id: 9, name: zh('業務二組') }]) })] }));
        await click(q('integration-notify-adjust'));
        api.setAppIntegrationNotify.mockRejectedValueOnce({ status: 409, code: 'integrationNotifyStale', errors: {} });
        api.getAdminGroups.mockResolvedValue([{ id: 9, nameI18n: zh('業務二組') }] as never);
        api.getApp.mockResolvedValue(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 9, name: zh('業務二組') }], 't2') })] }));
        await click(q('integration-notify-save'));
        expect(api.setAppIntegrationNotify).toHaveBeenCalledTimes(1);
        expect(q('integration-notify-stale')).not.toBeNull();
        expect(q('integration-notify-missing')).toBeNull();
        expect(picked()).toEqual([9]);
        api.setAppIntegrationNotify.mockResolvedValue(detail());
        await click(q('integration-notify-save'));
        expect(api.setAppIntegrationNotify).toHaveBeenLastCalledWith('inventory', 'purchase-inbound', 'ev1', [9], 't2');
      });

      it('群組清單重抓期間不能存，抓完才放行', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 7, name: zh('業務部') }]) })] }));
        await click(q('integration-notify-adjust'));
        api.setAppIntegrationNotify.mockRejectedValueOnce({ status: 400, errors: { groupIds: ['通知群組「9」不存在'] } });
        let done!: (groups: never) => void;
        api.getAdminGroups.mockReturnValueOnce(new Promise((resolve) => { done = resolve; }) as never);
        await click(q('integration-notify-save'));
        expect(disabled(q('integration-notify-save'))).toBe(true);
        done([{ id: 7, nameI18n: zh('業務部') }] as never);
        await flushPromises();
        expect(disabled(q('integration-notify-save'))).toBe(false);
      });

      it('已被別人改過（409）：重抓、換成目前的設定並說明，不自動重送；再存帶新的版本', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 7, name: zh('業務部') }]) })] }));
        await click(q('integration-notify-adjust'));
        await pick('integration-notify-groups', [7, 9]);
        api.setAppIntegrationNotify.mockRejectedValueOnce({ status: 409, code: 'integrationNotifyStale', errors: {} });
        api.getApp.mockResolvedValue(detail({ integrations: [integration('Active', { notifyEvents: event([{ id: 9, name: zh('業務二組') }], 't2', '改過名字的動作') })] }));

        await click(q('integration-notify-save'));

        expect(api.setAppIntegrationNotify).toHaveBeenCalledTimes(1);
        expect(q('integration-notify-stale')!.textContent).toContain(D.integration.notify.stale);
        expect(picked()).toEqual([9]);
        expect(q('integration-notify-dialog')!.textContent).toContain('改過名字的動作');
        expect(q('integration-notify-dialog')!.textContent).not.toContain('確認建工令');
        expect(line()).toContain('業務二組');
        api.setAppIntegrationNotify.mockResolvedValue(detail());
        await click(q('integration-notify-save'));
        expect(api.setAppIntegrationNotify).toHaveBeenLastCalledWith('inventory', 'purchase-inbound', 'ev1', [9], 't2');
      });

      it.each([{ status: 409, code: 'integrationNotifyStale' }, { status: 404 }])('重抓後這個事件已經不在：關掉並提示（$status）', async (refused) => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }));
        const notify = vi.spyOn(mounted!.findComponent(AppDetailPage).vm.$q, 'notify');
        await click(q('integration-notify-adjust'));
        api.setAppIntegrationNotify.mockRejectedValueOnce({ ...refused, errors: {} });
        api.getApp.mockResolvedValue(detail({ integrations: [integration('Active')] }));
        await click(q('integration-notify-save'));
        expect(mounted!.findComponent({ name: 'NotifyGroupsDialog' }).exists()).toBe(false);
        expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message: D.integration.notify.gone }));
      });

      it('重抓失敗：留在對話框寫原因，舊的設定不能當成最新的', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }));
        await click(q('integration-notify-adjust'));
        api.setAppIntegrationNotify.mockRejectedValueOnce({ status: 409, code: 'integrationNotifyStale', errors: {} });
        api.getApp.mockRejectedValueOnce({ status: 500 });
        await click(q('integration-notify-save'));
        expect(q('integration-notify-stale')).toBeNull();
        expect(q('integration-notify-error')!.textContent).toContain(D.integration.notify.failed);
      });

      it('離線時存檔直接報錯，不卡在等待', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }));
        await click(q('integration-notify-adjust'));
        onlineManager.setOnline(false);
        try {
          api.setAppIntegrationNotify.mockRejectedValueOnce({ status: 0 });
          await click(q('integration-notify-save'));
          expect(api.setAppIntegrationNotify).toHaveBeenCalledTimes(1);
          expect(q('integration-notify-error')!.textContent).toContain(D.integration.notify.failed);
        } finally { onlineManager.setOnline(true); }
      });

      it('沒有設計器編輯權限：不能調整', async () => {
        await mountPage(detail({ integrations: [integration('Active', { notifyEvents: event([]) })] }), { edit: false });
        expect(disabled(q('integration-notify-adjust'))).toBe(true);
      });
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
    expect(saved).toEqual(['inventory.app.json']);
  });

  it.each([403, 400, 409])('匯出被擋（%i）：不下載檔案、不取警告', async (status) => {
    api.exportApp.mockRejectedValue({ status, message: '不能匯出' });
    await mountPage(detail());
    await click(q('app-export'));
    expect(saved).toEqual([]);
    expect(api.getAppExportWarnings).not.toHaveBeenCalled();
    expect(disabled(q('app-export'))).toBe(false);
  });

  it('警告清單取不到：檔案照樣下載', async () => {
    api.exportApp.mockResolvedValue({ blob: new Blob(['{}']), fileName: 'inventory.app.json', warningCount: 2 });
    api.getAppExportWarnings.mockRejectedValue(new Error('伺服器忙線'));
    await mountPage(detail());
    await click(q('app-export'));
    expect(saved).toEqual(['inventory.app.json']);
    expect(all('export-other-warning')).toHaveLength(0);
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

    it('對應還在載入與載入失敗分開顯示，失敗可以重新載入', async () => {
      let reject!: (e: unknown) => void;
      api.getAppGroupMap.mockReturnValueOnce(new Promise((_, r) => { reject = r; }));
      await mountPage(detail());
      expect(q('group-map-loading')).not.toBeNull();
      reject({ status: 500 });
      await flushPromises();
      expect(q('group-map-loading')).toBeNull();
      await click(retryIn('group-map-failed'));
      expect(all('group-map-row')).toHaveLength(2);
    });

    it('權限群組載入失敗：不能選並寫原因，重新載入後可以選', async () => {
      api.getAdminGroups.mockRejectedValueOnce({ status: 500 });
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      const select = () => mounted!.findAllComponents(quasar.QSelect).find((s) => s.vm.$attrs['data-testid'] === 'group-map-target')!;
      expect(q('group-map-groups-failed')!.textContent).toContain(D.groupMap.groupsFailed);
      expect(select().props('disable')).toBe(true);
      await click(retryIn('group-map-groups-failed'));
      expect(q('group-map-groups-failed')).toBeNull();
      expect(select().props('disable')).toBe(false);
    });

    it('整組不給的模組寫出原本要給什麼與原因；關閉中的動作標「重新開啟後才生效」', async () => {
      const base = { moduleKey: 'stock-doc', moduleName: zh('庫存單') };
      api.previewAppGroupMap.mockResolvedValue({
        ...preview,
        modules: [{ ...base, changes: [
          { added: true, actions: ['read'], before: [], after: ['all'] }, { added: true, actions: ['edit'], before: [], after: ['all'], afterReopen: true },
        ] }],
        notApplied: [
          { kind: 'access', ...base, wanted: 'all', actions: ['read', 'add'], reason: 'wouldExceed' },
          { kind: 'access', ...base, wanted: 'group', actions: ['read'], reason: 'fieldExposed' },
          { kind: 'access', ...base, wanted: null, scopes: ['group', 'department'], actions: ['edit'], reason: 'notComparable' },
          { kind: 'field', ...base, name: zh('成本'), wanted: 'hidden', reason: 'managed' },
          { kind: 'field', ...base, name: zh('評等'), wanted: 'visible', reason: 'wouldExceed' },
          { kind: 'option', ...base, name: zh('重要'), reason: 'wouldTighten' },
        ],
      });
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      await pick('group-map-target', 'map:9');
      const text = q('group-map-preview')!.textContent!;
      const r = D.groupMap.reason;
      for (const s of [
        `庫存單：可讀、可新增（全部）整組不給，${r.wouldExceed}`, `庫存單：可讀（同群組）整組不給，${r.fieldExposed}`,
        `庫存單：可編輯（同群組、本部門）整組不給，${r.notComparable}`, `庫存單・評等：可看見（${r.wouldExceed}）`,
        `庫存單・成本：隱藏（${r.managed}）`, `庫存單・重要（${r.wouldTighten}）`, '新增：可編輯（全部），重新開啟積木包後才生效',
      ]) expect(text).toContain(s);
      expect(text).not.toContain('可讀（全部），重新開啟');
    });

    it('一項都沒加：有不套用或略過的項目就不能寫成「已經有需要的權限」', async () => {
      const none = { ...preview, modules: [], fields: [], options: [], skipped: [] };
      const moduleRow = { moduleKey: 'stock-doc', moduleName: zh('庫存單') };
      const has = D.groupMap.nothing.replace('{name}', '業務二組'), cannot = D.groupMap.nothingToAdd.replace('{name}', '業務二組');
      await mountPage(detail());
      await click(all('group-map-adjust')[0]!);
      for (const [p, shown, hidden] of [
        [none, has, cannot],
        [{ ...none, notApplied: [{ kind: 'access', ...moduleRow, wanted: 'all', actions: ['read'], reason: 'wouldExceed' }] }, cannot, has],
        [{ ...none, skipped: preview.skipped }, cannot, has],
      ] as [GroupMapPreview, string, string][]) {
        api.previewAppGroupMap.mockResolvedValue(p);
        await pick('group-map-target', 'map:9');
        expect(q('group-map-preview')!.textContent).toContain(shown);
        expect(q('group-map-preview')!.textContent).not.toContain(hidden);
      }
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
