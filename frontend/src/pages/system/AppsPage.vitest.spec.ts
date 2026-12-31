import { onlineManager, QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import enUS from 'shared/i18n/en-US/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi, type AppInfo, type AppPackageSummary, type ApprovalSubstitution, type GroupMapNotApplied, type MasterNotApplied, type OpenPreview } from 'src/services/api/dynamic-api';
import AppsPage from './AppsPage.vue';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { TEST_LIMITS } from 'src/stores/test-limits';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: {
    getMe: vi.fn(), getAppPackages: vi.fn(), getApps: vi.fn(), importAppPackage: vi.fn(),
    previewOpenApp: vi.fn(), openApp: vi.fn(), getAdminGroups: vi.fn(), closeApp: vi.fn(), reopenApp: vi.fn(), getAppDeleteCheck: vi.fn(), deleteApp: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const pkg = (id: string, status: AppPackageSummary['status'], extra: Partial<AppPackageSummary> = {}): AppPackageSummary => ({
  id, version: '1.0.0', name: { 'zh-TW': `套件-${id}` }, source: 'imported', kind: 'app', requires: { apps: [] }, groups: [], modules: [], status, ...extra,
});
const app = (key: string, status: AppInfo['status'], extra: Partial<AppInfo> = {}): AppInfo => ({
  key, name: { 'zh-TW': key }, kind: 'app', packageVersion: '1.0.0', status, rowVersion: 'r', modules: [], dependents: [], unaffiliatedReferrers: [], warnings: [], ...extra,
});
const okPreview: OpenPreview = {
  errors: [], keyConflicts: [], hostEntityConflicts: [], missingDependencies: [],
  groups: [{ code: 'sales', name: { 'zh-TW': '業務' }, suggestion: 'map', suggestedGroupId: 7 }, { code: 'ops', name: { 'zh-TW': '營運' }, suggestion: 'create' }],
  warnings: [], canOpen: true,
};

let mounted: ReturnType<typeof mount> | undefined;
async function mountPage(packages: AppPackageSummary[], apps: AppInfo[], designer = { read: true, add: true, edit: true, delete: true }, isSystemAdmin = true, loc: 'zh-TW' | 'en-US' = 'zh-TW', permissionAdmin = true) {
  api.getMe.mockResolvedValue({ isSystemAdmin, designer, permissionAdmin } as never);
  api.getAppPackages.mockResolvedValue(packages);
  api.getApps.mockResolvedValue(apps);
  api.getAdminGroups.mockResolvedValue([{ id: 7, nameI18n: { 'zh-TW': '業務部' } }, { id: 9, nameI18n: { 'zh-TW': '營運部' } }] as never);
  const i18n = createI18n({ legacy: false, locale: loc, messages: { 'zh-TW': zhTW, 'en-US': enUS } });
  const stub = { template: '<i/>' };
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/', component: stub }, { path: '/system/dynamic-modules/:moduleKey/approval-flows/:flowKey', name: 'flow-designer', component: stub }],
  });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppsPage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, createPinia(), router,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLButtonElement | null;
const all = (id: string) => [...document.body.querySelectorAll(`[data-testid="${id}"]`)] as HTMLElement[];
const click = async (id: string) => { q(id)!.click(); await flushPromises(); };

describe('AppsPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('shows one row per package with its state, and the action that fits the state', async () => {
    await mountPage([pkg('a', null), pkg('b', 'Open'), pkg('c', 'Closed')], [app('b', 'Open'), app('c', 'Closed')]);
    const rows = all('app-row');
    expect(rows).toHaveLength(3);
    expect(rows[0].querySelector('[data-testid="app-open"]')).not.toBeNull();
    expect(rows[1].querySelector('[data-testid="app-close"]')).not.toBeNull();
    expect(rows[2].querySelector('[data-testid="app-reopen"]')).not.toBeNull();
    expect(rows[2].textContent).toContain(zhTW.apps.status.Closed);
  });

  it('an opened app shows its installed version next to the newer-version badge, and only system admins get the review button', async () => {
    const upgrade = { toVersion: '1.3.0', masters: [] };
    await mountPage([pkg('b', 'Open', { version: '1.3.0', upgrade })], [app('b', 'Open', { packageVersion: '1.2.9' })]);
    expect(q('app-version')!.textContent).toBe('v1.2.9');
    expect(q('app-upgrade-badge')!.textContent).toContain('1.3.0');
    expect(q('app-upgrade')).not.toBeNull();
    mounted?.unmount(); document.body.innerHTML = '';

    await mountPage([pkg('b', 'Open', { version: '1.3.0', upgrade })], [app('b', 'Open', { packageVersion: '1.2.9' })], undefined, false);
    expect(q('app-upgrade-badge')).not.toBeNull();
    expect(q('app-upgrade')).toBeNull();
  });

  it('the name links to the detail page only for apps opened or closed, not for unopened packages', async () => {
    await mountPage([pkg('a', null), pkg('b', 'Open'), pkg('c', 'Closed')], [app('b', 'Open'), app('c', 'Closed')]);
    expect(all('app-row').map((r) => r.querySelector('[data-testid="app-link"]')?.getAttribute('href') ?? null))
      .toEqual([null, '/system/apps/b', '/system/apps/c']);
  });

  it('names the packages a package requires (the API sends them as id)', async () => {
    await mountPage([pkg('b', null, { requires: { apps: [{ id: 'sales', modules: ['order'] }] } })], []);
    expect(q('app-row')!.textContent).toContain('需要 sales');
  });

  it('shows the empty hint with no packages', async () => {
    await mountPage([], []);
    expect(q('apps-empty')).not.toBeNull();
  });

  it('without designer add/edit there are no write actions', async () => {
    await mountPage([pkg('a', null), pkg('b', 'Open')], [app('b', 'Open')], { read: true, add: false, edit: false, delete: false });
    expect(q('app-open')).toBeNull();
    expect(q('app-close')).toBeNull();
    expect(q('apps-import')).toBeNull();
  });

  it('open: previews first, sends the suggested group mapping, and enables confirm only when canOpen', async () => {
    api.previewOpenApp.mockResolvedValue(okPreview);
    api.openApp.mockResolvedValue(app('a', 'Open'));
    await mountPage([pkg('a', null)], []);
    await click('app-open');
    expect(api.previewOpenApp).toHaveBeenNthCalledWith(1, 'a', { locale: 'zh-TW' });
    // 警告要看套用建議後的結果，所以第二次預覽帶著建議的對應
    expect(api.previewOpenApp).toHaveBeenNthCalledWith(2, 'a', {
      groupMap: { sales: { mode: 'map', groupId: 7 }, ops: { mode: 'create' } }, locale: 'zh-TW',
    });
    await click('open-confirm');
    expect(api.openApp).toHaveBeenCalledWith('a', {
      groupMap: { sales: { mode: 'map', groupId: 7 }, ops: { mode: 'create' } }, locale: 'zh-TW',
    });
  });

  describe('群組對應可改選（#168）', () => {
    const select = (testid: string, index = 0) =>
      mounted!.findAllComponents(quasar.QSelect).filter((s) => s.vm.$attrs['data-testid'] === testid)[index]!;
    const choose = async (testid: string, value: string, index = 0) => { select(testid, index).vm.$emit('update:modelValue', value); await flushPromises(); };

    it('每個群組可選對應哪個現有群組、建立新群組或略過；改了帶新的對應重新預覽，開啟照改過的送出', async () => {
      api.previewOpenApp.mockResolvedValue(okPreview);
      api.openApp.mockResolvedValue(app('a', 'Open'));
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      expect(select('open-group-choice', 0).props('modelValue')).toBe('map:7');
      expect(select('open-group-choice', 1).props('modelValue')).toBe('create');
      expect((select('open-group-choice', 1).props('options') as { value: string }[]).map((o) => o.value)).toEqual(['map:7', 'map:9', 'create', 'skip']);

      await choose('open-group-choice', 'map:9', 1);
      const changed = { groupMap: { sales: { mode: 'map', groupId: 7 }, ops: { mode: 'map', groupId: 9 } }, locale: 'zh-TW' };
      expect(api.previewOpenApp).toHaveBeenNthCalledWith(3, 'a', changed);
      expect(select('open-group-choice', 1).props('modelValue')).toBe('map:9');
      await choose('open-group-choice', 'skip', 0);
      expect(api.previewOpenApp).toHaveBeenLastCalledWith('a', { ...changed, groupMap: { sales: { mode: 'skip' }, ops: { mode: 'map', groupId: 9 } } });

      await click('open-confirm');
      expect(api.openApp).toHaveBeenCalledWith('a', { groupMap: { sales: { mode: 'skip' }, ops: { mode: 'map', groupId: 9 } }, locale: 'zh-TW' });
    });

    it('建立新群組撞同名被擋下時仍列出群組下拉，改選對應現有群組就能開啟', async () => {
      const taken = { ...okPreview, canOpen: false, errors: ['groupMap.ops: 已有同名的群組「營運」，不能再建立新群組。請改選「對應現有群組」指向它（直接呼叫 API 時 mode 用 map）'] };
      api.previewOpenApp.mockResolvedValueOnce(okPreview).mockResolvedValueOnce(taken).mockResolvedValueOnce(okPreview);
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      expect(q('open-blockers')).not.toBeNull();
      expect(q('open-confirm')!.disabled).toBe(true);
      await choose('open-group-choice', 'map:9', 1);
      expect(q('open-blockers')).toBeNull();
      expect(q('open-confirm')!.disabled).toBe(false);
    });

    it('一起開啟的共用主檔群組同樣可改，送在 masters 底下', async () => {
      api.previewOpenApp.mockResolvedValue({
        ...okPreview, groups: [],
        masters: [{ id: 'bp', name: { 'zh-TW': '往來對象' }, action: 'open', groups: [{ code: 'steward', name: { 'zh-TW': '往來對象管理員' }, suggestion: 'create' }] }],
      });
      api.openApp.mockResolvedValue(app('a', 'Open'));
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      await choose('open-master-group-choice', 'map:7');
      expect(api.previewOpenApp).toHaveBeenLastCalledWith('a', { groupMap: {}, masters: { bp: { steward: { mode: 'map', groupId: 7 } } }, locale: 'zh-TW' });
      await click('open-confirm');
      expect(api.openApp).toHaveBeenCalledWith('a', { groupMap: {}, masters: { bp: { steward: { mode: 'map', groupId: 7 } } }, locale: 'zh-TW' });
    });
  });

  it('open: masters opened along with it get their own group mapping (steward is not skipped)', async () => {
    api.previewOpenApp.mockResolvedValue({
      ...okPreview, groups: [],
      masters: [
        { id: 'bp', name: { 'zh-TW': '往來對象' }, action: 'open', groups: [{ code: 'steward', name: { 'zh-TW': '往來對象管理員' }, suggestion: 'create' }] },
        { id: 'ct', name: { 'zh-TW': '聯絡人' }, action: 'bind', groups: [] },
      ],
      unbound: [],
    });
    api.openApp.mockResolvedValue(app('a', 'Open'));
    await mountPage([pkg('a', null)], []);
    await click('app-open');
    const masters = { bp: { steward: { mode: 'create' } } };
    expect(api.previewOpenApp).toHaveBeenNthCalledWith(2, 'a', { groupMap: {}, masters, locale: 'zh-TW' });
    expect(q('open-masters')!.textContent).toContain('往來對象管理員');
    await click('open-confirm');
    expect(api.openApp).toHaveBeenCalledWith('a', { groupMap: {}, masters, locale: 'zh-TW' });
  });

  it('open: fields the package hides from AI are counted, and expand to module．field names (P17)', async () => {
    api.previewOpenApp.mockResolvedValue({
      ...okPreview,
      aiExcludedFields: [
        { field: 'doc.idNo', module: { 'zh-TW': '文件', 'en-US': 'Document' }, label: { 'zh-TW': '身分證字號', 'en-US': 'ID number' } },
        { field: 'doc.salary', module: { 'zh-TW': '文件' }, label: { 'zh-TW': '薪資' } },
      ],
    });
    await mountPage([pkg('a', null)], [], undefined, true, 'en-US');
    await click('app-open');
    const section = q('open-ai-excluded')!;
    expect(section.textContent).toContain('Fields to be marked "Hide from AI tools": 2');
    (section.querySelector('.q-item') as HTMLElement).click();
    await flushPromises();
    expect(section.textContent).toContain('Document › ID number');
    expect(section.textContent).toContain('文件 › 薪資');
  });

  it('open: no AI section when nothing is hidden from AI', async () => {
    api.previewOpenApp.mockResolvedValue(okPreview);
    await mountPage([pkg('a', null)], []);
    await click('app-open');
    expect(q('open-dialog')).not.toBeNull();
    expect(q('open-ai-excluded')).toBeNull();
  });

  it('open: unbound master symbols are blockers', async () => {
    api.previewOpenApp.mockResolvedValue({ ...okPreview, canOpen: false, masters: [], unbound: ['ship.customer.fill.map: bp/partner.phone'] });
    await mountPage([pkg('a', null)], []);
    await click('app-open');
    expect(q('open-blockers')!.textContent).toContain('bp/partner.phone');
  });

  describe('略過群組的頂替清單與設計器連結（px1c）', () => {
    const subst = (over: Partial<ApprovalSubstitution> = {}): ApprovalSubstitution => ({
      flow: 'po-large', flowName: { 'zh-TW': '採購單（大額）' }, moduleKey: 'po', stage: null, stageName: null,
      group: 'sales', groupName: { 'zh-TW': '業務' }, kind: 'fallback', replacedBy: 'policyDefault', ...over,
    });
    const two = [
      subst(),
      subst({ flow: 'po-mid', flowName: { 'zh-TW': '採購單（中額）' }, stage: 'gm', stageName: { 'zh-TW': '總經理' }, kind: 'approvers', replacedBy: 'flowFallback' }),
    ];
    const select = (testid: string, index = 0) =>
      mounted!.findAllComponents(quasar.QSelect).filter((s) => s.vm.$attrs['data-testid'] === testid)[index]!;
    const choose = async (value: string, index = 0) => { select('open-group-choice', index).vm.$emit('update:modelValue', value); await flushPromises(); };

    it('AC-27 選略過時下拉下方提示處數、頂替區依群組列出；改回建立後提示與頂替區消失', async () => {
      const skipped = { ...okPreview, approvalSubstitutions: two };
      api.previewOpenApp.mockResolvedValueOnce(okPreview).mockResolvedValueOnce(okPreview).mockResolvedValueOnce(skipped).mockResolvedValueOnce(okPreview);
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      expect(q('open-substitutions')).toBeNull();
      expect(q('open-skip-hint')).toBeNull();

      await choose('skip', 0);
      expect(q('open-skip-hint')!.textContent).toBe('簽核流程有 2 處用到，略過後由備援頂替');
      expect(q('subst-group-title')!.textContent).toBe('業務（略過）');
      const lines = all('subst-item').map((x) => x.textContent!.trim());
      expect(lines).toEqual([
        '採購單（大額）：備援簽核人改用系統預設（政策「預設備援簽核人」）',
        '採購單（中額）・總經理：改由流程的備援簽核人頂替這一席',
      ]);
      expect(all('subst-link')).toHaveLength(0);

      await choose('create', 0);
      expect(q('open-skip-hint')).toBeNull();
      expect(q('open-substitutions')).toBeNull();
    });

    it('四種頂替各自的句子（通知、候選群組、系統預設備援）', async () => {
      const kinds = [
        subst({ kind: 'notify', replacedBy: 'skipped', stage: 'tell', stageName: { 'zh-TW': '通知財務' } }),
        subst({ kind: 'candidates', replacedBy: 'policyDefault', stage: 'owner', stageName: { 'zh-TW': '負責人' } }),
        subst({ kind: 'approvers', replacedBy: 'policyDefault', stage: 'gm', stageName: null }),
      ];
      api.previewOpenApp.mockResolvedValue({ ...okPreview, approvalSubstitutions: kinds });
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      expect(all('subst-item').map((x) => x.textContent!.trim())).toEqual([
        '採購單（大額）・通知財務：不通知這個群組',
        '採購單（大額）・負責人：發起人可選的候選群組少了這一組，改由備援頂替',
        '採購單（大額）・gm：改由系統預設的備援簽核人頂替這一席',
      ]);
    });

    it('AC-28 開啟成功且有頂替：對話框換成結果畫面，每筆連到設計器；按完成才關', async () => {
      api.previewOpenApp.mockResolvedValue({ ...okPreview, approvalSubstitutions: two });
      api.openApp.mockResolvedValue({ ...app('a', 'Open'), approvalSubstitutions: two });
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      await click('open-confirm');
      expect(q('open-dialog')).toBeNull();
      expect(q('open-done-intro')!.textContent).toContain('套件-a');
      const links = all('subst-link') as unknown as HTMLAnchorElement[];
      expect(links.map((l) => l.getAttribute('href'))).toEqual([
        '/system/dynamic-modules/po/approval-flows/po-large',
        '/system/dynamic-modules/po/approval-flows/po-mid?node=gm',
      ]);
      expect(links[0].textContent).toContain('到設計器調整');
      // 點背景不會關：結果關掉就看不回來了
      document.body.querySelector('.q-dialog__backdrop')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
      await flushPromises();
      expect(q('open-done')).not.toBeNull();
      await click('open-done-close');
      expect(q('open-done')).toBeNull();
    });

    it('#570 主檔權限有不套用的項目：開啟前依群組列出項目與原因，開啟後列實際沒套用的', async () => {
      const row = (groupId: number | null, group: string, item: Partial<GroupMapNotApplied>): MasterNotApplied => ({
        groupId, groupName: { 'zh-TW': group },
        item: { kind: 'access', moduleKey: 'master-partner', moduleName: { 'zh-TW': '往來對象' }, actions: ['read'], wanted: 'all', reason: 'wouldExceed', ...item },
      });
      const rows = [
        row(7, '業務部', {}),
        row(7, '業務部', { kind: 'field', name: { 'zh-TW': '電話' }, actions: null, wanted: 'hidden', reason: 'wouldTighten' }),
        row(null, '營運', { wanted: null, scopes: ['own', 'all'], reason: 'notComparable' }),
      ];
      api.previewOpenApp.mockResolvedValue({ ...okPreview, masterNotApplied: rows });
      api.openApp.mockResolvedValue({ ...app('a', 'Open'), masterNotApplied: rows.slice(0, 1) });
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      const reason = zhTW.apps.detail.groupMap.reason;
      expect(all('master-not-applied-group')).toHaveLength(2);
      const lines = all('master-not-applied-item').map((x) => x.textContent!);
      expect(lines).toHaveLength(3);
      expect(lines[0]).toContain('往來對象');
      expect(lines[0]).toContain(reason.wouldExceed);
      expect(lines[1]).toContain('電話');
      expect(lines[1]).toContain(reason.wouldTighten);
      expect(lines[2]).toContain(reason.notComparable);
      await click('open-confirm');
      expect(q('open-done-intro')!.textContent).toBe('已開啟「套件-a」。');
      expect(q('subst-list')).toBeNull();
      expect(q('master-not-applied')!.textContent).toContain(zhTW.apps.masterNotApplied.done);
      expect(all('master-not-applied-item')).toHaveLength(1);
    });

    it('開啟還沒做完時點背景不會關、取消也不能按：結果回來照樣顯示', async () => {
      api.previewOpenApp.mockResolvedValue({ ...okPreview, approvalSubstitutions: two });
      let finish!: (r: AppInfo) => void;
      api.openApp.mockReturnValue(new Promise((resolve) => { finish = resolve; }) as never);
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      await click('open-confirm');
      document.body.querySelector('.q-dialog__backdrop')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
      await click('open-cancel');
      expect(q('open-dialog')).not.toBeNull();
      finish({ ...app('a', 'Open'), approvalSubstitutions: two });
      await flushPromises();
      expect(q('open-done')).not.toBeNull();
    });

    it('離線時按開啟：直接報錯、對話框關得掉，恢復連線也不會補送', async () => {
      api.previewOpenApp.mockResolvedValue(okPreview);
      api.openApp.mockRejectedValue({ status: 0, code: 'network', message: 'x' });
      await mountPage([pkg('a', null)], []);
      const notify = vi.spyOn(mounted!.findComponent(AppsPage).vm.$q, 'notify');
      await click('app-open');
      onlineManager.setOnline(false);
      try {
        await click('open-confirm');
        expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative' }));
        expect(q('open-cancel')!.disabled).toBe(false);
        await click('open-cancel');
        expect(q('open-dialog')).toBeNull();
        onlineManager.setOnline(true);
        await flushPromises();
        expect(api.openApp).toHaveBeenCalledTimes(1);
      } finally { onlineManager.setOnline(true); }
    });

    it('AC-28 沒有頂替時照舊關閉並跳「已開啟」', async () => {
      api.previewOpenApp.mockResolvedValue(okPreview);
      api.openApp.mockResolvedValue({ ...app('a', 'Open'), approvalSubstitutions: [] });
      await mountPage([pkg('a', null)], []);
      const notify = vi.spyOn(mounted!.findComponent(AppsPage).vm.$q, 'notify');
      await click('app-open');
      await click('open-confirm');
      expect(q('open-done')).toBeNull();
      expect(q('open-dialog')).toBeNull();
      expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'positive', message: zhTW.apps.opened }));
    });

    it('AC-32 預覽被擋下時阻擋原因與頂替區都列出、開啟鈕停用', async () => {
      api.previewOpenApp.mockResolvedValue({ ...okPreview, canOpen: false, errors: ['簽核流程「採購單（大額）」節點「通知財務」沒有收件人'], approvalSubstitutions: two });
      await mountPage([pkg('a', null)], []);
      await click('app-open');
      expect(q('open-blockers')!.textContent).toContain('沒有收件人');
      expect(all('subst-item')).toHaveLength(2);
      expect(q('open-confirm')!.disabled).toBe(true);
    });

    it('AC-31 四語都有字（缺鍵時 vue-i18n 會回鍵名）', async () => {
      api.previewOpenApp.mockResolvedValue({ ...okPreview, approvalSubstitutions: two });
      await mountPage([pkg('a', null)], [], undefined, true, 'en-US');
      await click('app-open');
      expect(q('open-substitutions')!.textContent).toContain('How skipped groups affect approval flows');
      expect(q('open-substitutions')!.textContent).not.toContain('apps.subst');
    });
  });

  it('import: a merged master shows its warnings', async () => {
    api.importAppPackage.mockResolvedValue({ ...pkg('bp', 'Open'), merged: true, warnings: ['「電話」（phone）的型別和匯入的不同，保留既有的'] });
    await mountPage([], []);
    const notify = vi.spyOn(mounted!.findComponent(AppsPage).vm.$q, 'notify');
    const input = q('apps-file') as unknown as HTMLInputElement;
    const file = new File(['{}'], 'bp.app.json', { type: 'application/json' });
    Object.defineProperty(file, 'text', { value: () => Promise.resolve('{}') });
    Object.defineProperty(input, 'files', { value: [file] });
    input.dispatchEvent(new Event('change'));
    await flushPromises();
    expect(api.importAppPackage).toHaveBeenCalledWith('{}');
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'positive', message: zhTW.apps.merged }));
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message: '「電話」（phone）的型別和匯入的不同，保留既有的' }));
  });

  it('open: blockers are listed and confirm stays disabled (nothing is sent)', async () => {
    api.previewOpenApp.mockResolvedValue({
      ...okPreview, canOpen: false, keyConflicts: [{ moduleCode: 'cust', key: 'customer' }],
      missingDependencies: [{ kind: 'app', appId: 'crm', reason: 'notInstalled' }],
    });
    await mountPage([pkg('a', null)], []);
    await click('app-open');
    const blockers = q('open-blockers')!.textContent!;
    expect(blockers).toContain('customer');
    expect(blockers).toContain('crm');
    expect(q('open-confirm')!.disabled).toBe(true);
    await click('open-confirm');
    expect(api.openApp).not.toHaveBeenCalled();
  });

  it('close without dependents closes without cascade', async () => {
    api.closeApp.mockResolvedValue({ app: app('b', 'Closed'), closed: ['b'], warnings: [] });
    await mountPage([pkg('b', 'Open')], [app('b', 'Open')]);
    await click('app-close');
    expect(q('close-cascade')).toBeNull();
    await click('close-confirm');
    expect(api.closeApp).toHaveBeenCalledWith('b', false);
  });

  it('close with dependents names them and only offers cascade', async () => {
    api.closeApp.mockResolvedValue({ app: app('b', 'Closed'), closed: ['q', 'b'], warnings: [] });
    await mountPage([pkg('b', 'Open')], [app('b', 'Open', { dependents: ['quote'], unaffiliatedReferrers: ['my_mod'] })]);
    await click('app-close');
    expect(q('close-dependents')!.textContent).toContain('quote');
    expect(q('close-referrers')!.textContent).toContain('my_mod');
    expect(q('close-confirm')).toBeNull();
    await click('close-cascade');
    expect(api.closeApp).toHaveBeenCalledWith('b', true);
  });

  it('reopen calls the API with the app key', async () => {
    api.reopenApp.mockResolvedValue(app('c', 'Open'));
    await mountPage([pkg('c', 'Closed')], [app('c', 'Closed')]);
    await click('app-reopen');
    expect(api.reopenApp).toHaveBeenCalledWith('c');
  });

  it('shows the forbidden notice instead of the list when the API refuses a non-admin', async () => {
    const err = Object.assign(new Error('forbidden'), { status: 403 });
    api.getMe.mockResolvedValue({ isSystemAdmin: false, designer: { read: true, add: false, edit: false, delete: false } } as never);
    api.getAppPackages.mockRejectedValue(err);
    api.getApps.mockRejectedValue(err);
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppsPage))) };
    mounted = mount(Host, {
      attachTo: document.body,
      global: {
        plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, createPinia(),
          [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
      },
    });
    await flushPromises();
    expect(q('forbidden')).not.toBeNull();
    expect(all('app-reopen')).toHaveLength(0);
  });
  it('two sections when there are apps and templates', async () => {
    await mountPage([pkg('t1', null, { kind: 'template' }), pkg('a1', null, { kind: 'app' })], []);
    const sections = [...document.body.querySelectorAll('[data-testid^="apps-section-"]')].map((e) => e.getAttribute('data-testid'));
    expect(sections).toEqual(['apps-section-apps', 'apps-section-templates']);
    expect(q('apps-templates-hint')!.textContent).toBe(zhTW.apps.sections.templatesHint);
    expect(q('apps-section-apps')!.textContent).toContain('套件-a1');
    expect(q('apps-section-apps')!.textContent).not.toContain('套件-t1');
    expect(q('apps-section-templates')!.textContent).toContain('套件-t1');
  });

  it('no template section without templates', async () => {
    await mountPage([pkg('a1', null, { kind: 'app' })], []);
    expect(q('apps-section-apps')).not.toBeNull();
    expect(q('apps-section-templates')).toBeNull();
    mounted?.unmount(); document.body.innerHTML = '';
    await mountPage([], []);
    expect(q('apps-empty')).not.toBeNull();
    expect(q('apps-section-apps')).toBeNull();
    expect(q('apps-section-templates')).toBeNull();
  });

  it('template open dialog adds the template hint', async () => {
    api.previewOpenApp.mockResolvedValue(okPreview);
    await mountPage([pkg('t1', null, { kind: 'template' }), pkg('a1', null, { kind: 'app' })], []);
    await click('app-open'); // first row: the app
    expect(q('open-template-hint')).toBeNull();
    mounted?.unmount(); document.body.innerHTML = '';
    await mountPage([pkg('t1', null, { kind: 'template' })], []);
    await click('app-open');
    expect(q('open-template-hint')!.textContent).toBe(zhTW.apps.template.openHint);
  });

  it('isTemplate missing dependency shows a sentence, not the code', async () => {
    api.previewOpenApp.mockResolvedValue({ ...okPreview, canOpen: false, missingDependencies: [{ kind: 'app', appId: 'tpl-x', reason: 'isTemplate' }] });
    await mountPage([pkg('a1', null)], []);
    await click('app-open');
    expect(q('open-blockers')!.textContent).toContain('tpl-x 是範本，不能被依賴');
    expect(q('open-blockers')!.textContent).not.toContain('isTemplate');
    mounted?.unmount(); document.body.innerHTML = '';
    await mountPage([pkg('a1', null)], [], undefined, true, 'en-US');
    await click('app-open');
    expect(q('open-blockers')!.textContent).toContain(enUS.apps.missingReason.isTemplate.replace('{app}', 'tpl-x'));
    expect(q('open-blockers')!.textContent).not.toMatch(/[\u4e00-\u9fff]|isTemplate/);
  });

  it('other missing reasons keep the generic sentence', async () => {
    api.previewOpenApp.mockResolvedValue({ ...okPreview, canOpen: false, missingDependencies: [{ kind: 'app', appId: 'app-z', reason: 'notOpen' }] });
    await mountPage([pkg('a1', null)], []);
    await click('app-open');
    expect(q('open-blockers')!.textContent).toContain('缺少依賴 app-z');
  });

  it('template row shows the opened version and no upgrade', async () => {
    await mountPage([pkg('t1', 'Open', { kind: 'template', version: '1.1.0', upgrade: null })], [app('t1', 'Open', { kind: 'template', packageVersion: '1.0.0' })]);
    expect(q('app-version')!.textContent).toBe('v1.0.0');
    expect(q('app-upgrade-badge')).toBeNull();
    expect(q('app-upgrade')).toBeNull();
  });

  // 按鈕層級（積木包用詞設計 §3）：開啟／重新開啟是主要實心，刪除是紅框，檢視更新是主色文字鈕，關閉是一般文字色外框（不能像停用）
  it('button hierarchy: review update is a flat primary button, close is an outline in the normal text color', async () => {
    const upgrade = { toVersion: '1.3.0', masters: [] };
    await mountPage([pkg('b', 'Open', { upgrade }), pkg('c', 'Closed'), pkg('a', null)], [app('b', 'Open'), app('c', 'Closed')]);
    const classes = (id: string) => [...q(id)!.classList];
    expect(classes('app-upgrade')).toEqual(expect.arrayContaining(['q-btn--flat', 'text-primary']));
    expect(classes('app-upgrade')).not.toContain('q-btn--outline');
    expect(classes('app-close')).toEqual(expect.arrayContaining(['q-btn--outline', 'text-default']));
    expect(classes('app-close')).not.toContain('disabled');
    expect(classes('app-open')).toEqual(expect.arrayContaining(['q-btn--standard', 'bg-primary']));
    expect(classes('app-reopen')).toEqual(expect.arrayContaining(['q-btn--standard', 'bg-primary']));
    expect(classes('app-delete')).toEqual(expect.arrayContaining(['q-btn--outline', 'text-negative']));
  });

  it('delete button only on closed rows for system admins', async () => {
    const rows = [pkg('a', null), pkg('b', 'Open'), pkg('c', 'Closed')];
    const apps = [app('b', 'Open'), app('c', 'Closed')];
    await mountPage(rows, apps);
    const r = all('app-row');
    expect(r.map((x) => !!x.querySelector('[data-testid="app-delete"]'))).toEqual([false, false, true]);
    for (const args of [[undefined, false], [{ read: true, add: true, edit: true, delete: false }, true]] as const) {
      mounted?.unmount(); document.body.innerHTML = '';
      await mountPage(rows, apps, args[0], args[1]);
      expect(q('app-delete')).toBeNull();
    }
    mounted?.unmount(); document.body.innerHTML = '';
    await mountPage(rows, apps, undefined, true, 'zh-TW', false);
    expect(q('app-delete')).toBeNull();
  });

  it('delete button follows the delete permissions, not canWrite', async () => {
    await mountPage([pkg('c', 'Closed')], [app('c', 'Closed')], { read: true, add: false, edit: false, delete: true }, true, 'zh-TW', true);
    expect(q('app-delete')).not.toBeNull();
    expect(q('app-open')).toBeNull();
    expect(q('app-close')).toBeNull();
    expect(q('app-reopen')).toBeNull();
  });

  it('after delete the row is back to not opened', async () => {
    api.getAppDeleteCheck.mockResolvedValue({ canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 }, clearedValues: 0, purgedTotal: 0, cleared: [], orphaned: [], reports: [] });
    api.deleteApp.mockImplementation(async () => {
      api.getAppPackages.mockResolvedValue([pkg('c', null)]);
      api.getApps.mockResolvedValue([]);
      return { warnings: [] };
    });
    await mountPage([pkg('c', 'Closed')], [app('c', 'Closed')]);
    await click('app-delete');
    expect(api.getAppDeleteCheck).toHaveBeenCalledWith('c');
    await click('app-delete-confirm');
    await click('app-delete-submit');
    expect(api.deleteApp).toHaveBeenCalledWith('c', 0);
    const row = all('app-row')[0];
    expect(row.querySelector('[data-testid="app-status"]')!.textContent).toContain(zhTW.apps.status.none);
    expect(row.querySelector('[data-testid="app-open"]')).not.toBeNull();
    expect(row.querySelector('[data-testid="app-delete"]')).toBeNull();
  });
});

// #592 驗收 4
describe('AppsPage 匯入大小上限', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('超過上限的積木包不讀不送，直接說明上限', async () => {
    await mountPage([], []);
    useIdentityStore(mounted!.vm.$.appContext.config.globalProperties.$pinia).nameLimits = { ...TEST_LIMITS, appPackageBytes: 1024 };
    const notify = vi.spyOn(mounted!.findComponent(AppsPage).vm.$q, 'notify');
    const input = q('apps-file') as unknown as HTMLInputElement;
    Object.defineProperty(input, 'files', { value: [new File(['x'.repeat(1025)], 'big.app.json')] });
    input.dispatchEvent(new Event('change'));
    await flushPromises();
    expect(api.importAppPackage).not.toHaveBeenCalled();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '「big.app.json」超過大小上限（1 KB）' }));
  });
});
