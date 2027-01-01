import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import { businessOffset, setBusinessOffset } from 'src/domain/dynamic/business-time';
import type { SystemPolicy } from 'src/domain/dynamic/policy-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import PoliciesPage from './PoliciesPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getMe: vi.fn(), getSystemPolicies: vi.fn(), saveSystemPolicy: vi.fn(), getAuthOptions: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const RULES: SystemPolicy = {
  code: 'task.maxRulesPerModule', category: 'task', kind: 'integer', scope: 'module', unit: 'count', min: 1, max: 100, factory: 20, effective: 20,
};
const TIME_ZONE: SystemPolicy = {
  code: 'locale.timeZone', category: 'locale', kind: 'utcOffset', scope: 'system', factory: '+08:00', effective: '+08:00', options: ['+07:00', '+08:00'],
};
const PACKAGE: SystemPolicy = {
  code: 'task.maxRulesPerPackage', category: 'task', kind: 'integer', scope: 'system', unit: 'count', min: 1, max: 500, factory: 50, effective: 50,
};
let mounted: ReturnType<typeof mount> | undefined;
let router: ReturnType<typeof createRouter>;

async function mountPage(over: { isSystemAdmin?: boolean; policies?: SystemPolicy[]; demo?: boolean; twoFactor?: unknown; url?: string } = {}) {
  router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/system/policies', component: { render: () => null } }] });
  await router.push(over.url ?? '/system/policies');
  api.getAuthOptions.mockResolvedValue({ demoLoginEnabled: over.demo ?? false } as never);
  api.getMe.mockResolvedValue({
    userId: 'admin', displayName: 'A', mustChangePassword: false, isSystemAdmin: over.isSystemAdmin ?? true, groups: [],
    designer: { read: true, add: true, edit: true, delete: true }, twoFactor: over.twoFactor ?? null,
  } as never);
  api.getSystemPolicies.mockResolvedValue(over.policies ?? [RULES, PACKAGE]);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(PoliciesPage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify, Dialog: quasar.Dialog } }], i18n, createPinia(), router,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const button = (id: string) => q(id) as HTMLButtonElement;
const wait = () => new Promise((r) => setTimeout(r, 50));
async function click(id: string) {
  q(id)!.click();
  await wait(); await wait(); await flushPromises();
}
/** 對話框最後一個按鈕是確定、第一個是取消。 */
async function answer(ok: boolean) {
  const dialog = [...document.body.querySelectorAll('.q-dialog')].at(-1)!;
  const buttons = [...dialog.querySelectorAll('button')];
  (ok ? buttons.at(-1)! : buttons[0]!).click();
  // 取消要等對話框收起的轉場結束才回呼
  await vi.waitFor(() => expect(dialog.isConnected).toBe(false), { timeout: 2000 });
  await wait(); await flushPromises();
}
const dialogText = () => [...document.body.querySelectorAll('.q-dialog')].map((d) => d.textContent).join('|');
async function select(options: number, value: string) {
  mounted!.findAllComponents(quasar.QSelect).find((c) => (c.props('options') as unknown[] | undefined)?.length === options)!.vm.$emit('update:modelValue', value);
  await flushPromises();
}
async function type(row: string, value: string) {
  const input = q(row)!.querySelector('input') as HTMLInputElement;
  input.value = value;
  input.dispatchEvent(new Event('input'));
  await flushPromises();
  return input;
}

describe('PoliciesPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => {
    mounted?.unmount();
    document.body.innerHTML = '';
    vi.restoreAllMocks();
    window.innerWidth = 1024;
    window.dispatchEvent(new Event('resize'));
  });

  it('非系統管理員看到禁止頁、不呼叫 getSystemPolicies', async () => {
    await mountPage({ isSystemAdmin: false });
    expect(q('forbidden')).toBeTruthy();
    expect(api.getSystemPolicies).not.toHaveBeenCalled();
  });

  const MIN: SystemPolicy = {
    code: 'auth.passwordMinLength', category: 'auth', kind: 'integer', scope: 'system', unit: 'characters', min: 8, max: 128, factory: 8, effective: 8,
  };
  const notifySpy = () => vi.spyOn(mounted!.vm.$q, 'notify');
  const notified = (spy: ReturnType<typeof notifySpy>) => spy.mock.calls.map((c) => (c[0] as { message: string }).message);
  const echo = () => api.saveSystemPolicy.mockImplementation(async (code, value) => {
    const p = [RULES, PACKAGE, TIME_ZONE].find((x) => x.code === code)!;
    return { ...p, ...(value === null ? {} : { value }), effective: value ?? p.factory } as never;
  });

  it('每列名稱、說明各一次，下面一行目前值／預設值／範圍', async () => {
    await mountPage();
    const row = q('policy-row-task.maxRulesPerModule')!;
    expect(row.textContent!.split('每個模組的任務規則數上限')).toHaveLength(2);
    expect(row.textContent!.split(zhTW.policies.items.task.maxRulesPerModule.help)).toHaveLength(2);
    expect(row.querySelector('input')!.getAttribute('aria-label')).toBe('每個模組的任務規則數上限');
    expect(row.textContent).toContain(`目前值：20／預設值：20／${zhTW.policies.range}：1 到 100`);
    expect(row.textContent).toContain('各模組可另設');
    expect(q('policy-row-task.maxRulesPerPackage')!.textContent).not.toContain('各模組可另設');
  });

  it('說明裡的技術上限來自政策定義的 max，不是寫死的數字（#583）', async () => {
    const approval = (name: string, max: number): SystemPolicy => ({ code: `approval.${name}`, category: 'approval', kind: 'integer', scope: 'module', unit: 'count', min: 1, max, factory: 5, effective: 5 });
    await mountPage({ policies: [approval('maxApprovers', 61), approval('maxCommentLength', 1234), approval('maxManagerLevel', 13), approval('maxAddSignUsers', 23), approval('maxAddSignStages', 27)] });
    const text = (name: string) => q(`policy-row-approval.${name}`)!.textContent!;
    expect(text('maxApprovers')).toContain('技術上限 61 人');
    expect(text('maxCommentLength')).toContain('最多 1234 字');
    expect(text('maxManagerLevel')).toContain('技術上限 13 層');
    expect(text('maxAddSignUsers')).toContain('最多 23 位');
    expect(text('maxAddSignStages')).toContain('最多 27 個');
  });

  it('語系包大小的技術上限以 MB 顯示（#583）', async () => {
    await mountPage({ policies: [{ code: 'locale.packMaxBytes', category: 'locale', kind: 'integer', scope: 'system', unit: 'bytes', min: 1024, max: 7 * 1048576, factory: 1048576, effective: 1048576 }] });
    expect(q('policy-row-locale.packMaxBytes')!.textContent).toContain('技術上限 7 MB');
  });

  describe('依分類分頁（ux1 #140）', () => {
    it('一次只顯示一個分類，預設第一個；點分頁換分類並寫進網址', async () => {
      await mountPage({ policies: [RULES, TIME_ZONE] });
      expect(q('policy-row-task.maxRulesPerModule')).not.toBeNull();
      expect(q('policy-row-locale.timeZone')).toBeNull();
      await click('policy-category-locale');
      expect(q('policy-row-task.maxRulesPerModule')).toBeNull();
      expect(q('policy-row-locale.timeZone')).not.toBeNull();
      expect(router.currentRoute.value.query.category).toBe('locale');
    });

    it('網址帶 ?category= 直接開那一類；不認得的分類回第一類', async () => {
      await mountPage({ policies: [RULES, TIME_ZONE], url: '/system/policies?category=locale' });
      expect(q('policy-row-locale.timeZone')).not.toBeNull();
      expect(q('policy-row-task.maxRulesPerModule')).toBeNull();
      mounted?.unmount();
      document.body.innerHTML = '';
      await mountPage({ policies: [RULES, TIME_ZONE], url: '/system/policies?category=nope' });
      expect(q('policy-row-task.maxRulesPerModule')).not.toBeNull();
    });

    it.each([[1366, true], [820, false]])('寬度 %i：分頁垂直＝%s', async (width, vertical) => {
      window.innerWidth = width;
      window.dispatchEvent(new Event('resize'));
      quasar.Screen.setDebounce(0);
      await mountPage();
      window.dispatchEvent(new Event('resize'));
      await wait();
      const tabs = mounted!.findComponent(quasar.QTabs);
      expect(tabs.props('vertical')).toBe(vertical);
    });

    it('有未存改動時切分類要確認：取消留在原分類、改動還在；放棄才切過去、改動丟掉', async () => {
      await mountPage({ policies: [RULES, TIME_ZONE] });
      await type('policy-row-task.maxRulesPerModule', '30');
      await click('policy-category-locale');
      expect(dialogText()).toContain('這一類有改動還沒儲存，要放棄嗎？');
      await answer(false);
      expect((q('policy-row-task.maxRulesPerModule')!.querySelector('input') as HTMLInputElement).value).toBe('30');
      expect(router.currentRoute.value.query.category).toBeUndefined();
      await click('policy-category-locale');
      await answer(true);
      expect(router.currentRoute.value.query.category).toBe('locale');
      await click('policy-category-task');
      expect((q('policy-row-task.maxRulesPerModule')!.querySelector('input') as HTMLInputElement).value).toBe('20');
      expect(api.saveSystemPolicy).not.toHaveBeenCalled();
    });

    it('清空的欄位也算未存改動', async () => {
      await mountPage({ policies: [RULES, TIME_ZONE] });
      await type('policy-row-task.maxRulesPerModule', '');
      await click('policy-category-locale');
      expect(dialogText()).toContain('這一類有改動還沒儲存');
    });
  });

  describe('一類一個儲存（ux1 #140）', () => {
    it('每列沒有儲存鈕；分類底部一個，沒改動時停用', async () => {
      await mountPage();
      expect(q('policy-save-task.maxRulesPerModule')).toBeNull();
      expect(button('policy-save-task').disabled).toBe(true);
      await type('policy-row-task.maxRulesPerModule', '30');
      expect(button('policy-save-task').disabled).toBe(false);
    });

    it('照順序逐項送出改過的項目，完成後一則「已儲存 2 項」', async () => {
      await mountPage();
      echo();
      const spy = notifySpy();
      await type('policy-row-task.maxRulesPerPackage', '60');
      await type('policy-row-task.maxRulesPerModule', '30');
      await click('policy-save-task');
      expect(api.saveSystemPolicy.mock.calls).toEqual([['task.maxRulesPerModule', 30], ['task.maxRulesPerPackage', 60]]);
      expect(notified(spy)).toEqual(['已儲存 2 項']);
    });

    it('前一項還沒回來不送下一項', async () => {
      await mountPage();
      api.saveSystemPolicy.mockReturnValue(new Promise(() => {}));
      await type('policy-row-task.maxRulesPerModule', '30');
      await type('policy-row-task.maxRulesPerPackage', '60');
      await click('policy-save-task');
      expect(api.saveSystemPolicy).toHaveBeenCalledTimes(1);
      expect(button('policy-save-task').disabled).toBe(true);
    });

    it('某一項失敗：錯誤寫在那一列、其餘照送、草稿保留；修正後只送那一項', async () => {
      await mountPage();
      const spy = notifySpy();
      api.saveSystemPolicy
        .mockRejectedValueOnce({ status: 400, errors: { value: ['必須是 1 到 100 的整數'] } })
        .mockResolvedValueOnce({ ...PACKAGE, value: 60, effective: 60 });
      const input = await type('policy-row-task.maxRulesPerModule', '0');
      // 存成功的那一項重抓清單時已是新值
      api.getSystemPolicies.mockResolvedValue([RULES, { ...PACKAGE, value: 60, effective: 60 }]);
      await type('policy-row-task.maxRulesPerPackage', '60');
      await click('policy-save-task');
      expect(api.saveSystemPolicy).toHaveBeenCalledTimes(2);
      expect(q('policy-error-task.maxRulesPerModule')!.textContent).toContain('必須是 1 到 100 的整數');
      expect(q('policy-error-task.maxRulesPerPackage')).toBeNull();
      expect(input.value).toBe('0');
      expect(notified(spy)).toEqual(['已儲存 1 項，1 項失敗']);
      spy.mockClear();
      api.saveSystemPolicy.mockReset();
      echo();
      await type('policy-row-task.maxRulesPerModule', '30');
      await click('policy-save-task');
      expect(api.saveSystemPolicy.mock.calls).toEqual([['task.maxRulesPerModule', 30]]);
      expect(q('policy-error-task.maxRulesPerModule')).toBeNull();
      expect(notified(spy)).toEqual(['已儲存 1 項']);
    });

    it('清空的欄位不送出看不見的舊值', async () => {
      await mountPage();
      await type('policy-row-task.maxRulesPerModule', '30');
      await type('policy-row-task.maxRulesPerModule', '');
      expect(button('policy-save-task').disabled).toBe(true);
      await click('policy-save-task');
      expect(api.saveSystemPolicy).not.toHaveBeenCalled();
    });

    it('value 為 null 視同沒設：不顯示恢復預設值', async () => {
      await mountPage({ policies: [{ ...RULES, value: null } as unknown as SystemPolicy] });
      expect(q('policy-reset-task.maxRulesPerModule')).toBeNull();
      expect((q('policy-row-task.maxRulesPerModule')!.querySelector('input') as HTMLInputElement).value).toBe('20');
    });

    it('恢復預設值只改草稿，按分類的儲存才送 null', async () => {
      await mountPage({ policies: [RULES, { ...PACKAGE, value: 30, effective: 30 }] });
      expect(q('policy-reset-task.maxRulesPerModule')).toBeNull();
      echo();
      await click('policy-reset-task.maxRulesPerPackage');
      expect(api.saveSystemPolicy).not.toHaveBeenCalled();
      expect((q('policy-row-task.maxRulesPerPackage')!.querySelector('input') as HTMLInputElement).value).toBe('50');
      await click('policy-save-task');
      expect(api.saveSystemPolicy.mock.calls).toEqual([['task.maxRulesPerPackage', null]]);
    });

    it('設的值剛好等於預設值時，恢復預設值仍算改動（清掉設定）', async () => {
      await mountPage({ policies: [{ ...PACKAGE, value: 50 }] });
      echo();
      await type('policy-row-task.maxRulesPerPackage', '');
      await click('policy-reset-task.maxRulesPerPackage');
      expect((q('policy-row-task.maxRulesPerPackage')!.querySelector('input') as HTMLInputElement).value).toBe('50');
      await click('policy-save-task');
      expect(api.saveSystemPolicy.mock.calls).toEqual([['task.maxRulesPerPackage', null]]);
    });

    it('恢復預設值後又改了值，送改後的值', async () => {
      await mountPage({ policies: [{ ...PACKAGE, value: 30, effective: 30 }] });
      echo();
      await click('policy-reset-task.maxRulesPerPackage');
      await type('policy-row-task.maxRulesPerPackage', '70');
      await click('policy-save-task');
      expect(api.saveSystemPolicy.mock.calls).toEqual([['task.maxRulesPerPackage', 70]]);
    });
  });

  it('Demo 站的帳號安全分類唯讀：欄位停用、沒有儲存鈕、寫明原因；其他分類照常（走查 G2）', async () => {
    await mountPage({ demo: true, policies: [RULES, MIN], url: '/system/policies?category=auth' });
    const row = q('policy-row-auth.passwordMinLength')!;
    expect((row.querySelector('input') as HTMLInputElement).disabled).toBe(true);
    expect(q('policy-save-auth')).toBeNull();
    expect(row.textContent).toContain(zhTW.policies.demoAuthReadonly);
    await click('policy-category-task');
    expect(q('policy-save-task')).not.toBeNull();
    expect((q('policy-row-task.maxRulesPerModule')!.querySelector('input') as HTMLInputElement).disabled).toBe(false);
  });

  it('改時區要先確認；取消就停在那一項：前面存的保留、後面的不送（AC-09）', async () => {
    const WEEK: SystemPolicy = { code: 'calendar.weekStart', category: 'locale', kind: 'choice', scope: 'system', factory: 'monday', effective: 'monday', options: ['monday', 'sunday', 'saturday', 'friday'] };
    const FIRST: SystemPolicy = { ...PACKAGE, category: 'locale' };
    await mountPage({ policies: [FIRST, TIME_ZONE, WEEK] });
    echo();
    const spy = notifySpy();
    await type('policy-row-task.maxRulesPerPackage', '60');
    await select(2, '+07:00');
    await select(4, 'sunday');
    try {
      api.getSystemPolicies.mockResolvedValue([{ ...FIRST, value: 60, effective: 60 }, TIME_ZONE, WEEK]);
      await click('policy-save-locale');
      expect(dialogText()).toContain('記錄的日期時間欄位保持原本的絕對時間');
      expect(dialogText()).toContain('系統自記的時間不換算');
      await answer(false);
      expect(api.saveSystemPolicy.mock.calls).toEqual([['task.maxRulesPerPackage', 60]]);
      expect(notified(spy)).toEqual(['已儲存 1 項']);

      api.saveSystemPolicy.mockClear();
      api.saveSystemPolicy.mockImplementation(async (code, value) => ({ ...(code === TIME_ZONE.code ? TIME_ZONE : WEEK), value, effective: value }) as never);
      await click('policy-save-locale');
      await answer(true);
      expect(api.saveSystemPolicy.mock.calls.slice(-2)).toEqual([['locale.timeZone', '+07:00'], ['calendar.weekStart', 'sunday']]);
      expect(businessOffset()).toBe('+07:00');
    } finally {
      setBusinessOffset('+08:00');
    }
  });

  describe('強制雙因素（帳號安全設計 §8.7）', () => {
    const mode = (effective: string): SystemPolicy => ({
      code: 'auth.twoFactorMode', category: 'auth', kind: 'choice', scope: 'system', factory: 'optional', effective, options: ['optional', 'all', 'groups'],
    });
    const admins: SystemPolicy = { code: 'auth.twoFactorRequireAdmins', category: 'auth', kind: 'boolean', scope: 'system', factory: true, effective: false, value: false };
    const grace: SystemPolicy = { code: 'auth.twoFactorGraceDays', category: 'auth', kind: 'integer', scope: 'system', unit: 'days', min: 0, max: 90, factory: 0, effective: 0 };

    it('強制模式下「選用時強制系統管理員」停用、寫「強制時固定包含系統管理員」；選用模式照常', async () => {
      await mountPage({ policies: [mode('all'), admins, grace] });
      expect(q('policy-fixed-auth.twoFactorRequireAdmins')!.textContent).toContain('強制時固定包含系統管理員');
      expect(q('policy-reset-auth.twoFactorRequireAdmins')).toBeNull();
      mounted?.unmount();
      document.body.innerHTML = '';
      await mountPage({ policies: [mode('optional'), admins, grace] });
      expect(q('policy-fixed-auth.twoFactorRequireAdmins')).toBeNull();
      expect(q('policy-reset-auth.twoFactorRequireAdmins')).not.toBeNull();
    });

    it('自己還沒啟用、改成強制且寬限 0：存檔前提示「存檔後你也必須立刻啟用雙因素驗證」，取消不送', async () => {
      await mountPage({ policies: [mode('optional'), admins, grace], twoFactor: { enabled: false, required: false, recoveryCodesLeft: 0 } });
      api.saveSystemPolicy.mockResolvedValue({ ...mode('all'), value: 'all' });
      await select(3, 'all');
      await click('policy-save-auth');
      expect(dialogText()).toContain('存檔後你也必須立刻啟用雙因素驗證');
      await answer(false);
      expect(api.saveSystemPolicy).not.toHaveBeenCalled();
      await click('policy-save-auth');
      await answer(true);
      expect(api.saveSystemPolicy).toHaveBeenCalledWith('auth.twoFactorMode', 'all');
    });
  });
});
