import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi, type UpgradeItem, type UpgradePreview } from 'src/services/api/dynamic-api';
import { rawCodes } from 'src/test-utils/raw-codes';
import AppUpgradePage from './AppUpgradePage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { previewAppUpgrade: vi.fn(), applyAppUpgrade: vi.fn(), getAdminGroups: vi.fn(), getApps: vi.fn(), exportApp: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const zh = (s: string) => ({ 'zh-TW': s });
const prop = (name: string, base: unknown, next: unknown) => ({ name, locale: null, base, new: next, current: base, result: 'newOnly' });
const item = (id: string, section: string, label: string, properties: UpgradeItem['properties'], dependsOn: string[] = []): UpgradeItem => ({
  id, section, module: 'wo', label: zh(label), category: 'newOnly', defaultSelected: true, applicable: true, reason: null,
  dependsOn, properties, attachedPermissions: [], inCurrent: true,
});
// 節點與連線的值是整份 JSON，超過行內長度，畫面收成「檢視」鈕
const graph = (k: number) => Array.from({ length: k }, (_, i) => ({ id: `n${i}`, kind: 'approval', name: zh(`第 ${i + 1} 關`) }));

const ITEMS: UpgradeItem[] = [
  item('state:wo.opt_done', 'workflows', '工令：已完工', [prop('editable', null, true)]),
  item('transition:wo:opt_new>opt_done', 'workflows', '工令：新建 → 已完工',
    [prop('groups', [101], [101, 102]), prop('approval', null, null)], ['state:wo.opt_done']),
  item('approvalFlow:flow_big', 'approvalFlows', '大額工令簽核', [
    prop('stages', null, [{ code: 'st_boss', name: zh('主管關'), mode: 'any' }]),
    prop('approvers', null, { $fallback: { source: 'group', groups: [102] } }),
    prop('nodes', graph(2), graph(3)),
    prop('edges', graph(2), graph(3)),
  ]),
  item('printTemplate:wo_sheet', 'printTemplates', '工令單', [prop('body', '舊版內文', '新版內文')]),
  item('report:wo_monthly', 'reports', '工令月報', [prop('shareWith', [101], [102])]),
  item('field:wo.fld_qty', 'fields', '數量', [
    prop('config.maxLength', 10, 20), prop('config.resultType', null, '數字'), prop('config.parentDefaultField', null, null),
    prop('config.refGuard', null, null), prop('config.defaultToday', null, true),
  ]),
  // 權限類與分錄的標題由後端用名稱組好（票 #158）；沒給 label 時畫面只剩 id 裡的代號
  item('permission:wo:101', 'permissions', '工令：生管', [prop('scope', null, null)]),
  item('fieldAccess:wo.fld_qty:101', 'fieldAccess', '工令.數量：生管', [prop('access', null, null)]),
  item('optionScope:wo.opt_done', 'optionScopes', '工令：已完工', [prop('groups', [101], [102])]),
  item('ledger:wo', 'ledgers', '工令', [prop('negate', null, null)]),
];

const PREVIEW: UpgradePreview = {
  app: 'production', name: zh('生產'), fromVersion: '1.0.0', toVersion: '1.1.0', hasBaseline: true, token: 't1', canApply: true,
  blockers: [], groups: [], keyConflicts: [], items: ITEMS, counts: {}, masters: [], warnings: [],
};

const CODES = [
  ...ITEMS.map((i) => i.id), ...ITEMS.flatMap((i) => i.properties.map((p) => p.name)),
  'maxLength', 'resultType', 'parentDefaultField', 'refGuard', 'defaultToday',
  '101', '102', 'wo', 'opt_new', 'opt_done', 'st_boss', 'flow_big', 'fld_qty', '$fallback', 'newOnly', 'workflows', 'approvalFlows', 'printTemplates',
  // 四類項目 id 冒號後那段（labelOf 沒有 label 時的退回值）
  'wo:101', 'wo.fld_qty:101', 'wo.opt_done', 'permissions', 'fieldAccess', 'optionScopes', 'ledgers',
];

let mounted: ReturnType<typeof mount> | undefined;

async function mountPage(preview: UpgradePreview = PREVIEW) {
  api.previewAppUpgrade.mockResolvedValue(preview);
  api.getAdminGroups.mockResolvedValue([{ id: 101, nameI18n: zh('生管') }, { id: 102, nameI18n: zh('廠長') }] as never);
  api.getApps.mockResolvedValue([{ key: 'production', name: zh('生產'), modules: [{ code: 'wo', name: zh('工令') }] }] as never);
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/system/apps', component: { render: () => null } }, { path: '/system/apps/:key/upgrade', component: AppUpgradePage }],
  });
  await router.push('/system/apps/production/upgrade');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AppUpgradePage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], i18n, router,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  for (const b of document.body.querySelectorAll<HTMLElement>('[data-testid="upgrade-expand"]')) b.click();
  await flushPromises();
  return router;
}

describe('AppUpgradePage 不顯示原始代碼', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('轉移項標題、簽核關卡、群組 id、列印範本與欄位設定屬性都顯示名稱', async () => {
    await mountPage();
    const text = document.body.textContent!;
    expect(document.body.querySelectorAll('[data-testid="upgrade-prop"]')).toHaveLength(ITEMS.flatMap((i) => i.properties).length);
    // 轉移項標題與相依項目用名稱
    expect(text).toContain('工令：新建 → 已完工');
    expect(text).toContain('工令：已完工');
    // 群組 id 換名稱、關卡列「n. 名稱（或簽）」、屬性名用標籤
    expect(text).toContain('生管、廠長');
    expect(text).toContain('1. 主管關');
    for (const title of ['工令：生管', '工令.數量：生管']) expect(text).toContain(title);
    for (const label of ['簽核關卡', '流程節點', '流程連線', '本文', '分享群組', '預設帶表頭欄位']) expect(text).toContain(label);
    expect(rawCodes(document.body, CODES)).toEqual([]);
  });

  it('#570 主檔權限不套用的項目列在頁首；套不上的欄位限制寫出原因', async () => {
    await mountPage({
      ...PREVIEW,
      items: [{ ...item('fieldAccess:bp/partner.phone:101', 'fieldAccess', '往來對象.電話：生管', []), applicable: false, reason: 'restrictionWouldTighten' }],
      masterNotApplied: [{
        groupId: 101, groupName: zh('生管'),
        item: { kind: 'access', moduleKey: 'master-partner', moduleName: zh('往來對象'), actions: ['read'], wanted: 'all', reason: 'wouldExceed' },
      }],
    });
    const list = document.body.querySelector('[data-testid="master-not-applied"]')!;
    expect(list.textContent).toContain(zhTW.apps.masterNotApplied.title);
    expect(list.textContent).toContain('生管');
    expect(list.textContent).toContain(zhTW.apps.detail.groupMap.reason.wouldExceed);
    (document.body.querySelector('[data-testid="upgrade-chip-notApplicable"]') as HTMLElement | null)?.click();
    await flushPromises();
    expect(document.body.textContent).toContain(zhTW.apps.upgrade.reason.restrictionWouldTighten);
  });

  it('#570 更新完成後有沒套用的主檔權限：停在結果畫面列出群組與原因，關掉才回清單；都有套用就直接回清單', async () => {
    const click = async (id: string) => { (document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement).click(); await flushPromises(); };
    const router = await mountPage();
    api.applyAppUpgrade.mockResolvedValue({
      warnings: ['整合「來源單據」已暫停'],
      masterNotApplied: [{
        groupId: 101, groupName: zh('生管'),
        item: { kind: 'field', moduleKey: 'master-partner', moduleName: zh('往來對象'), name: zh('電話'), wanted: 'hidden', reason: 'wouldTighten' },
      }],
    } as never);
    await click('upgrade-apply');
    await click('upgrade-confirm-ok');
    // 看結果時斷線又連上會重抓預覽，這時已是最新、回 409：結果畫面不能跟著消失
    api.previewAppUpgrade.mockRejectedValue(Object.assign(new Error('已是最新版本'), { status: 409 }));
    for (const e of ['offline', 'online']) window.dispatchEvent(new Event(e));
    await flushPromises();
    await vi.waitFor(() => expect(document.body.querySelector('[data-testid="upgrade-unavailable"]')).not.toBeNull());

    const done = document.body.querySelector('[data-testid="upgrade-done"]')!;
    expect(router.currentRoute.value.path).toBe('/system/apps/production/upgrade');
    expect(done.textContent).toContain(zhTW.apps.masterNotApplied.done);
    for (const s of ['1.1.0', '整合「來源單據」已暫停', '生管', '電話', zhTW.apps.detail.groupMap.reason.wouldTighten]) expect(done.textContent).toContain(s);
    // 點背景或按 Esc 不會離開：清單關掉就看不回來了
    document.body.querySelector('.q-dialog__backdrop')!.dispatchEvent(new MouseEvent('mousedown', { bubbles: true }));
    window.dispatchEvent(new KeyboardEvent('keydown', { keyCode: 27 } as KeyboardEventInit));
    window.dispatchEvent(new KeyboardEvent('keyup', { keyCode: 27 } as KeyboardEventInit));
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/system/apps/production/upgrade');
    await click('upgrade-done-close');
    expect(router.currentRoute.value.path).toBe('/system/apps');
  });

  it('#570 套用成功、等清單重抓時斷線又連上，預覽重抓變 409（已是最新）：照樣顯示結果清單，不說套用失敗', async () => {
    await mountPage();
    const notify = vi.spyOn(mounted!.findComponent(AppUpgradePage).vm.$q, 'notify');
    let refetched!: () => void;
    api.applyAppUpgrade.mockImplementation(async () => {
      api.previewAppUpgrade.mockRejectedValue(Object.assign(new Error('已是最新版本'), { status: 409 }));
      api.getApps.mockReturnValue(new Promise((resolve) => { refetched = () => resolve([]); }));
      return {
        warnings: [],
        masterNotApplied: [{
          groupId: 101, groupName: zh('生管'),
          item: { kind: 'field', moduleKey: 'master-partner', moduleName: zh('往來對象'), name: zh('電話'), wanted: 'hidden', reason: 'wouldTighten' },
        }],
      } as never;
    });
    for (const id of ['upgrade-apply', 'upgrade-confirm-ok']) {
      (document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement).click();
      await flushPromises();
    }
    for (const e of ['offline', 'online']) window.dispatchEvent(new Event(e));
    await vi.waitFor(() => expect(document.body.querySelector('[data-testid="upgrade-unavailable"]')).not.toBeNull());
    refetched();
    await flushPromises();

    expect(notify).not.toHaveBeenCalled();
    const done = document.body.querySelector('[data-testid="upgrade-done"]');
    expect(done?.textContent).toContain('1.1.0');
    expect(done?.textContent).toContain('電話');
  });

  it('#575 欄位搬到另一個整合：預覽與完成畫面都說明舊值不搬、哪些欄位改讀新欄位，看完才回清單', async () => {
    const click = async (id: string) => { (document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement).click(); await flushPromises(); };
    const moves = [{ code: 'fieldMoved', count: 3, detail: '交付單 · 備註 (甲 → 乙)' }, { code: 'fieldsRewired', count: null, detail: '丙 · 加倍' }];
    const router = await mountPage({ ...PREVIEW, items: [{ ...item('integration:b', 'integrations', '乙', []), impacts: moves }] });
    const lines = ['欄位搬到另一個整合：交付單 · 備註 (甲 → 乙)。3 筆既有記錄的舊值留在原欄位，不會搬到新欄位', '改讀新欄位，既有記錄的結果可能改變：丙 · 加倍'];
    expect([...document.body.querySelectorAll('[data-testid="upgrade-impact"]')].map((e) => e.textContent?.trim())).toEqual(lines);
    api.applyAppUpgrade.mockResolvedValue({ warnings: [], masterNotApplied: [], fieldMoves: moves } as never);
    await click('upgrade-apply');
    await click('upgrade-confirm-ok');
    expect([...document.body.querySelectorAll('[data-testid="upgrade-done-moves"] li')].map((e) => e.textContent?.trim())).toEqual(lines);
    expect(router.currentRoute.value.path).toBe('/system/apps/production/upgrade');
    await click('upgrade-done-close');
    expect(router.currentRoute.value.path).toBe('/system/apps');
  });

  it.each([['all', 'own'], ['own', 'all'], ['department', 'departmentTree']] as const)('#598 附帶權限逐動作顯示範圍：可讀 %s、可編輯 %s', async (read, edit) => {
    const scope = { all: '全部', own: '本人', department: '本部門', departmentTree: '本部門含下級' };
    const grant = (effect: string, s: string | null, grants = true) => ({ groupId: 101, groupName: '生管', effect, grants, scope: s });
    await mountPage({ ...PREVIEW, items: [{ ...item('module:wo', 'modules', '工令', []),
      attachedPermissions: [grant('read', read), grant('edit', edit), grant('transition', null), grant('hidden', null, false)] }] });
    expect([...document.body.querySelectorAll('[data-testid="upgrade-attached"] .q-badge')].map((e) => e.textContent?.trim())).toEqual([
      `生管：可讀（範圍：${scope[read]}）（給權）`, `生管：可編輯（範圍：${scope[edit]}）（給權）`, '生管：可推轉移（給權）', '生管：隱藏',
    ]);
  });

  it('更新完成、主檔權限都有套用：直接回清單', async () => {
    const router = await mountPage();
    api.applyAppUpgrade.mockResolvedValue({ warnings: [], masterNotApplied: [] } as never);
    for (const id of ['upgrade-apply', 'upgrade-confirm-ok']) {
      (document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement).click();
      await flushPromises();
    }
    expect(document.body.querySelector('[data-testid="upgrade-done"]')).toBeNull();
    expect(router.currentRoute.value.path).toBe('/system/apps');
  });
});
