import { onlineManager, QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useThemeStore } from 'src/stores/use-theme-store';
import { resetSessionSettings } from 'src/application/dynamic/session-settings';
import { businessOffset, setBusinessOffset } from 'src/domain/dynamic/business-time';
import { installAuthGuard } from 'src/router/auth-guard';
import { toApiError } from 'src/services/api/http';
import { resetStartupForTests, startLocale } from 'src/i18n/startup';
import LoginPage from './LoginPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getAuthOptions: vi.fn(), getUiMessages: vi.fn(), login: vi.fn(), demoLogin: vi.fn(), twoFactorLogin: vi.fn(), getMe: vi.fn(), getEffectivePolicies: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

let mounted: ReturnType<typeof mount> | undefined;

async function mountPage(options: unknown, redirect?: string) {
  setActivePinia(createPinia());
  api.getAuthOptions.mockResolvedValue(options as never);
  const router = createRouter({
    history: createMemoryHistory(),
    // 同意頁照正式路由表登記：是不是同意頁依匹配到的路由紀錄判斷（mcp4a M3′）
    routes: [{ path: '/login', component: LoginPage }, { path: '/account/ai-connect', component: { template: '<i/>' } }, { path: '/:p(.*)*', component: { template: '<i/>' } }],
  });
  await router.push(redirect ? { path: '/login', query: { redirect } } : '/login');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  queryClient.setQueryData(['stale'], 1);
  const w = mount(LoginPage, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, router, [VueQueryPlugin, { queryClient }]] },
  });
  await flushPromises();
  mounted = w;
  return { w, router, queryClient };
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
async function fill(id: string, value: string) {
  const el = q(id) as HTMLInputElement;
  el.value = value;
  el.dispatchEvent(new Event('input'));
  await flushPromises();
}
async function submit(user = 'Admin', pw = 'secret-pw') {
  await fill('login-user', user);
  await fill('login-password', pw);
  q('login-submit')!.click();
  await flushPromises();
}

/** 共用快取（查詢與 mutation，含 variables、結果與錯誤）序列化後的全文。 */
const cacheText = (qc: QueryClient) => JSON.stringify([
  qc.getQueryCache().getAll().map((x) => x.state),
  qc.getMutationCache().getAll().map((x) => x.state),
]);
/** 離頁後把快取裡留著的 mutation 用它的 variables 再跑一次（模擬 MutationCache 保留的 mutationFn 閉包被叫用）。 */
async function rerunLeftover(qc: QueryClient) {
  const m = qc.getMutationCache().getAll().at(-1)!;
  mounted!.unmount();
  mounted = undefined;
  await Promise.resolve(m.state.variables).then(m.options.mutationFn as (v: unknown) => Promise<unknown>).catch(() => undefined);
}

const off = { demoLoginEnabled: false, demoGenerating: false, demoAccounts: [] };
const on = { demoLoginEnabled: true, demoGenerating: false, demoAccounts: [{ userId: 'sales01', displayName: '業務一', groups: ['業務', '庫存查詢組'] }, { userId: 'floor01', displayName: '現場一', groups: [] as string[] }] };

describe('LoginPage', () => {
  beforeEach(() => { vi.clearAllMocks(); });
  afterEach(() => mounted?.unmount());

  it('標題列有品牌圖示、產品名與一句說明（#141）', async () => {
    await mountPage(off);
    const brand = q('login-brand')!;
    expect(brand.textContent).toContain('Formwright');
    expect(brand.textContent).toContain(zhTW.auth.tagline);
    expect(brand.querySelector('svg')).not.toBeNull();
  });

  it('有客戶 Logo：換成 Logo 與公司名稱，表匠退到小字；載入失敗退回表匠標誌（階段 5 設計 §11.2）', async () => {
    await mountPage(off);
    expect(q('login-powered-by')).toBeNull();
    const theme = useThemeStore();
    theme.applyAnonymous({ mode: 'light', style: 'airy', siteName: '示範科技', brand: { hasLogoLight: true, hasLogoDark: true, version: 'v1' } });
    await flushPromises();
    const brand = q('login-brand')!;
    expect(brand.querySelector('h1')!.textContent).toBe('示範科技');
    expect(q('company-logo')!.getAttribute('src')).toContain('variant=light');
    expect(q('login-powered-by')!.textContent).toBe('由表匠提供');
    expect(brand.textContent).not.toContain(zhTW.auth.tagline);

    q('company-logo')!.dispatchEvent(new Event('error'));
    await flushPromises();
    expect(q('login-brand')!.querySelector('h1')!.textContent).toBe('Formwright');
    expect(q('company-logo')).toBeNull();
  });

  it('T-V40e 深色模式沒有深色版 Logo：用淺色版加白底板', async () => {
    await mountPage(off);
    const theme = useThemeStore();
    theme.applyAnonymous({ mode: 'dark', style: 'airy', brand: { hasLogoLight: true, hasLogoDark: false, version: 'v1' } });
    await flushPromises();
    expect(q('company-logo')!.getAttribute('src')).toContain('variant=light');
    expect(q('company-logo')!.classList).toContain('company-logo-plate');
    expect(q('company-logo')!.getAttribute('alt')).toBe(zhTW.auth.companyLogo);
    theme.applyAnonymous({ mode: 'dark', style: 'airy', brand: { hasLogoLight: true, hasLogoDark: true, version: 'v2' } });
    await flushPromises();
    expect(q('company-logo')!.getAttribute('src')).toContain('variant=dark');
    expect(q('company-logo')!.classList).not.toContain('company-logo-plate');
  });

  it('Demo 帳號按鈕等寬格線，第二行是群組名稱；沒有群組只顯示名稱（#141）', async () => {
    await mountPage(on);
    const first = q('demo-account-sales01')!;
    expect(first.textContent).toContain('業務一');
    expect(q('demo-account-groups-sales01')!.textContent).toBe(['業務', '庫存查詢組'].join(zhTW.common.listSeparator));
    expect(q('demo-account-groups-floor01')).toBeNull();
    expect(first.classList).toContain('full-width');
    expect([...first.parentElement!.classList]).toEqual(expect.arrayContaining(['col-12', 'col-sm-6']));
  });

  it('failure shows the backend message and stays on the page', async () => {
    const { router } = await mountPage(off, '/dynamic/order');
    api.login.mockRejectedValue({ status: 401, message: '帳號或密碼錯誤，或帳號暫時無法登入' });
    await submit();
    expect(q('login-error')!.textContent).toContain('帳號或密碼錯誤，或帳號暫時無法登入');
    expect(router.currentRoute.value.path).toBe('/login');
    expect(useIdentityStore().userId).toBe('');
  });

  it('伺服器沒有給語系化訊息的失敗（500 的 ProblemDetails 英文標題）顯示「登入失敗」', async () => {
    await mountPage(off);
    api.login.mockRejectedValue({ status: 500, message: 'An error occurred while processing your request.' });
    await submit();
    expect(q('login-error')!.textContent).toBe(zhTW.auth.loginFailed);
  });

  it('真正斷線顯示網路錯誤；其他沒有回應的例外顯示「登入失敗」', async () => {
    await mountPage(off);
    api.login.mockRejectedValue({ status: 0, code: 'network', message: zhTW.common.networkError });
    await submit();
    expect(q('login-error')!.textContent).toBe(zhTW.common.networkError);
    api.login.mockRejectedValue({ status: 0, message: 'x is not a function' });
    await submit();
    expect(q('login-error')!.textContent).toBe(zhTW.auth.loginFailed);
  });

  it('success clears the cache, sets the session and goes to redirect', async () => {
    const { router, queryClient } = await mountPage(off, '/dynamic/order');
    api.login.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: false });
    await submit();
    expect(api.login).toHaveBeenCalledWith({ userId: 'Admin', password: 'secret-pw' });
    expect(useIdentityStore().userId).toBe('admin');
    expect(queryClient.getQueryData(['stale'])).toBeUndefined();
    expect(router.currentRoute.value.fullPath).toBe('/dynamic/order');
  });

  it('登入成功後（不重新整理）導到首頁，營運時區已設定', async () => {
    setActivePinia(createPinia());
    resetSessionSettings();
    api.getAuthOptions.mockResolvedValue(off as never);
    api.getMe.mockRejectedValue({ status: 401 });
    api.getEffectivePolicies.mockResolvedValue({ locales: [], values: { 'locale.timeZone': '+07:00' } });
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/login', component: LoginPage, meta: { public: true } }, { path: '/:p(.*)*', component: { template: '<i/>' } }],
    });
    installAuthGuard(router);
    await router.push('/login');
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    mounted = mount(LoginPage, {
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, router, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(api.getEffectivePolicies).not.toHaveBeenCalled();
    api.login.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: false });
    try {
      await submit();
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/');
      expect(api.getEffectivePolicies).toHaveBeenCalledTimes(1);
      expect(businessOffset()).toBe('+07:00');
    } finally {
      setBusinessOffset('+08:00');
    }
  });

  it('an external redirect is ignored', async () => {
    const { router } = await mountPage(off, '//evil.example');
    api.login.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: false });
    await submit();
    expect(router.currentRoute.value.fullPath).toBe('/');
  });

  it('mustChangePassword goes to /change-password', async () => {
    const { router } = await mountPage(off, '/dynamic/order');
    api.login.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: true });
    await submit();
    expect(useIdentityStore().mustChangePassword).toBe(true);
    expect(router.currentRoute.value.path).toBe('/change-password');
  });

  it('mustChangePassword from the AI connect page carries the consent page on to /change-password (mcp4 §7.1)', async () => {
    const { router } = await mountPage(off, '/account/ai-connect');
    api.login.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: true });
    await submit();
    expect(router.currentRoute.value.path).toBe('/change-password');
    expect(router.currentRoute.value.query.redirect).toBe('/account/ai-connect');
  });

  it('demo mode lists accounts and one click calls demo-login', async () => {
    const { router } = await mountPage(on);
    api.demoLogin.mockResolvedValue({ userId: 'sales01', displayName: '業務一', mustChangePassword: false });
    expect(q('demo-account-sales01')!.textContent).toContain('業務一');
    expect(q('demo-account-floor01')).not.toBeNull();
    q('demo-account-sales01')!.click();
    await flushPromises();
    expect(api.demoLogin).toHaveBeenCalledWith('sales01');
    expect(useIdentityStore().userId).toBe('sales01');
    expect(router.currentRoute.value.path).toBe('/');
  });

  it('demo login syncs isDemoAccount from /me before navigating away', async () => {
    const { router } = await mountPage(on, '/change-password');
    api.demoLogin.mockResolvedValue({ userId: 'sales01', displayName: '業務一', mustChangePassword: false });
    api.getMe.mockResolvedValue({ userId: 'sales01', isDemoAccount: true } as never);
    let flagWhenLeaving: boolean | undefined;
    router.beforeEach((to) => { if (to.path !== '/login') flagWhenLeaving = useIdentityStore().isDemoAccount; });
    q('demo-account-sales01')!.click();
    await flushPromises();
    expect(flagWhenLeaving).toBe(true);
  });

  it('demoGenerating shows the hint together with the admin account the backend still lists', async () => {
    await mountPage({ ...on, demoGenerating: true, demoAccounts: [{ userId: 'admin', displayName: '系統管理員', groups: [] }] });
    expect(q('demo-generating')!.textContent).toContain(zhTW.auth.demoGenerating);
    expect(q('demo-account-admin')!.textContent).toContain('系統管理員');
  });

  it('demo disabled shows no account list', async () => {
    await mountPage(off);
    expect(q('demo-accounts')).toBeNull();
    expect(q('demo-generating')).toBeNull();
  });

  it('has a language switcher on the login page', async () => {
    await mountPage(off);
    expect(q('locale-open')).not.toBeNull();
  });
  describe('密碼不留在共用快取', () => {
    it('登入請求進行中與成功後，共用快取都不含明文密碼', async () => {
      const { queryClient } = await mountPage(off);
      let resolve!: (u: never) => void;
      api.login.mockReturnValue(new Promise((r) => { resolve = r; }));
      await submit('Admin', 's3cret-ok');
      expect(api.login).toHaveBeenCalledWith({ userId: 'Admin', password: 's3cret-ok' });
      // 成功時 useStartSession 會 qc.clear()，所以要在請求進行中查
      expect(cacheText(queryClient)).not.toContain('s3cret-ok');
      resolve({ userId: 'admin', displayName: 'A', mustChangePassword: false } as never);
      await flushPromises();
      expect(cacheText(queryClient)).not.toContain('s3cret-ok');
    });

    it('登入失敗後共用快取不含明文密碼（密碼欄保留，可修正後重送）', async () => {
      const { queryClient } = await mountPage(off);
      api.login.mockRejectedValue({ status: 401, message: 'x' });
      await submit('Admin', 's3cret-fail');
      expect(api.login).toHaveBeenCalledWith({ userId: 'Admin', password: 's3cret-fail' });
      expect(cacheText(queryClient)).not.toContain('s3cret-fail');
      expect((q('login-password') as HTMLInputElement).value).toBe('s3cret-fail');
    });

    it('失敗後離頁，快取裡留著的 mutation 再執行也讀不到密碼', async () => {
      const { queryClient } = await mountPage(off);
      api.login.mockRejectedValue({ status: 401, message: 'x' });
      await submit('Admin', 's3cret-left');
      await rerunLeftover(queryClient);
      // 綁在當次提交的密碼已取用；再執行就中止，不改送空密碼
      expect(api.login).toHaveBeenCalledTimes(1);
    });

    it('離線時送出不排隊，送的是當次的帳密；之後改欄位、恢復連線也不補送', async () => {
      await mountPage(off);
      api.login.mockRejectedValue({ status: 0, code: 'network', message: 'x' });
      onlineManager.setOnline(false);
      try {
        await submit('Admin', 's3cret-first');
        await fill('login-user', 'Other');
        await fill('login-password', 's3cret-second');
        onlineManager.setOnline(true);
        await flushPromises();
        expect(api.login.mock.calls).toEqual([[{ userId: 'Admin', password: 's3cret-first' }]]);
      } finally { onlineManager.setOnline(true); }
    });

    it('離線送出後離頁，恢復連線也不再送出', async () => {
      await mountPage(off);
      api.login.mockRejectedValue({ status: 0, code: 'network', message: 'x' });
      onlineManager.setOnline(false);
      try {
        await submit('Admin', 's3cret-gone');
        mounted!.unmount();
        mounted = undefined;
        onlineManager.setOnline(true);
        await flushPromises();
        expect(api.login).toHaveBeenCalledTimes(1);
      } finally { onlineManager.setOnline(true); }
    });
  });
});

describe('LoginPage 首屏共用啟動那次 auth/options（i4b 計畫判斷 12）', () => {
  beforeEach(() => { vi.clearAllMocks(); resetStartupForTests(); localStorage.clear(); });
  afterEach(() => { mounted?.unmount(); mounted = undefined; vi.useRealTimers(); });

  async function boot() {
    setActivePinia(createPinia());
    resetSessionSettings();
    api.getMe.mockRejectedValue({ status: 401 });
    api.getUiMessages.mockResolvedValue({ hash: '', messages: {} });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', fallbackLocale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    await startLocale(i18n);
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [{ path: '/login', component: LoginPage, meta: { public: true } }, { path: '/:p(.*)*', component: { template: '<i/>' } }],
    });
    installAuthGuard(router);
    await router.push('/login');
    mounted = mount(LoginPage, {
      attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, router, [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
    });
    await flushPromises();
  }
  const generating = { ...off, demoLoginEnabled: true, demoGenerating: true, defaultLocale: 'zh-TW', enabledLocales: ['zh-TW'], locales: [] };

  it('boot＋guard＋登入頁：auth/options 1 次、/me 1 次；產生中每 2 秒輪詢是新請求', async () => {
    vi.useFakeTimers();
    api.getAuthOptions.mockResolvedValueOnce(generating as never)
      .mockResolvedValueOnce({ ...generating, demoGenerating: false, demoAccounts: [{ userId: 'sales01', displayName: '業務一', groups: [] }] } as never);
    await boot();
    expect(api.getAuthOptions).toHaveBeenCalledTimes(1);
    expect(api.getMe).toHaveBeenCalledTimes(1);
    expect(q('demo-generating')).not.toBeNull();
    await vi.advanceTimersByTimeAsync(2000);
    await flushPromises();
    expect(api.getAuthOptions).toHaveBeenCalledTimes(2);
    expect(q('demo-account-sales01')).not.toBeNull();
    expect(api.getMe).toHaveBeenCalledTimes(1);
  });

  it('啟動那次失敗：登入頁自己發 1 次，不被鎖住', async () => {
    api.getAuthOptions.mockRejectedValueOnce(new Error('down')).mockResolvedValue({ ...on, defaultLocale: 'zh-TW', enabledLocales: ['zh-TW'], locales: [] } as never);
    await boot();
    expect(api.getAuthOptions).toHaveBeenCalledTimes(2);
    expect(q('demo-account-sales01')).not.toBeNull();
  });

  describe('second step (two-factor, account security design §8.3)', () => {
    it('correct password with 2FA shows the code step without starting a session; correct code signs in', async () => {
      const { router } = await mountPage(off, '/dynamic/order');
      api.login.mockResolvedValue({ twoFactorRequired: true } as never);
      await submit();
      expect(q('login-second-step')).not.toBeNull();
      expect(q('login-password')).toBeNull();
      expect(api.getMe).not.toHaveBeenCalled();
      expect(router.currentRoute.value.path).toBe('/login');
      // 政策天數是 0（或舊伺服器沒給）時不顯示「記住這台裝置」（§8.5）
      expect(q('login-remember')).toBeNull();

      api.twoFactorLogin.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: false });
      api.getMe.mockResolvedValue({ isDemoAccount: false } as never);
      await fill('login-code', ' 123456 ');
      q('login-second-submit')!.click();
      await flushPromises();
      expect(api.twoFactorLogin).toHaveBeenCalledWith({ code: '123456' });
      expect(router.currentRoute.value.fullPath).toBe('/dynamic/order');
    });

    it('記住這台裝置：顯示政策天數，勾了才送 rememberDevice 與瀏覽器／作業系統標籤（§8.5）', async () => {
      await mountPage({ ...off, rememberDeviceDays: 30 });
      api.login.mockResolvedValue({ twoFactorRequired: true } as never);
      await submit();
      expect(q('login-remember')!.textContent).toContain('記住這台裝置 30 天');
      api.twoFactorLogin.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: false });
      api.getMe.mockResolvedValue({ isDemoAccount: false } as never);
      q('login-remember')!.click();
      await flushPromises();
      await fill('login-code', '123456');
      q('login-second-submit')!.click();
      await flushPromises();
      expect(api.twoFactorLogin).toHaveBeenCalledWith({ code: '123456', rememberDevice: true, deviceLabel: expect.stringMatching(/／/) });
    });

    it('登入後 /me 說要強制綁定 → 導到強制綁定頁（§8.7）', async () => {
      const { router } = await mountPage(off);
      installAuthGuard(router);
      api.login.mockResolvedValue({ userId: 'admin', displayName: 'A', mustChangePassword: false } as never);
      api.getMe.mockResolvedValue({ userId: 'admin', mustChangePassword: false, isDemoAccount: false, twoFactorEnrollmentRequired: true } as never);
      await submit();
      await flushPromises();
      expect(useIdentityStore().twoFactorEnrollmentRequired).toBe(true);
      expect(router.currentRoute.value.path).toBe('/account/two-factor-setup');
      expect(api.getEffectivePolicies).not.toHaveBeenCalled();
    });

    it('can switch to a recovery code; wrong code shows the localized 400 message and stays', async () => {
      await mountPage(off);
      api.login.mockResolvedValue({ twoFactorRequired: true } as never);
      await submit();
      q('login-toggle-recovery')!.click();
      await flushPromises();
      // 實際的 400 形狀（走查 G1）：訊息在 errors.code、沒有 message／title，經 toApiError 轉成 ApiError
      api.twoFactorLogin.mockRejectedValue(toApiError({ response: { status: 400, data: { code: 'twoFactorWrong', errors: { code: ['驗證碼錯誤或已過期'] } } } }));
      await fill('login-recovery', 'abcd-efgh-ijkl-mnop');
      q('login-second-submit')!.click();
      await flushPromises();
      expect(api.twoFactorLogin).toHaveBeenCalledWith({ recoveryCode: 'abcd-efgh-ijkl-mnop' });
      expect(q('login-error')!.textContent).toContain('驗證碼錯誤或已過期');
      expect(q('login-second-step')).not.toBeNull();
    });

    it('expired ticket goes back to the password step with the message', async () => {
      await mountPage(off);
      api.login.mockResolvedValue({ twoFactorRequired: true } as never);
      await submit();
      api.twoFactorLogin.mockRejectedValue(toApiError({ response: { status: 400, data: { code: 'twoFactorExpired', errors: { code: ['驗證已逾時，請重新輸入密碼'] } } } }));
      await fill('login-code', '000000');
      q('login-second-submit')!.click();
      await flushPromises();
      expect(q('login-second-step')).toBeNull();
      expect(q('login-password')).not.toBeNull();
      expect(q('login-error')!.textContent).toContain('重新輸入密碼');
    });

    it('demo mfa01 shows the current code and a recovery code hint', async () => {
      await mountPage(on);
      api.demoLogin.mockResolvedValue({ twoFactorRequired: true, demoHint: { code: '654321', recoveryCode: 'OMPQ-P7NN-EINB-ARSN' } } as never);
      q('demo-account-sales01')!.click();
      await flushPromises();
      expect(q('login-demo-hint')!.textContent).toContain('654321');
      expect(q('login-demo-hint')!.textContent).toContain('OMPQ-P7NN-EINB-ARSN');
      expect(q('demo-accounts')).toBeNull();
    });
  });
});
