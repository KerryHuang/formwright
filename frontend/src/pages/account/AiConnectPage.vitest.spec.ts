import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createPinia, setActivePinia } from 'pinia';
import { createMemoryHistory, createRouter, RouterView, type Router } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { McpOAuthInspect } from 'src/domain/mcp/mcp-types';
import { leavePage, loginRedirectOf, resumeAfterAccountStep } from 'src/presentation/mcp/ai-connect-ticket';
import { handlePasswordChangeRequired, handleTwoFactorEnrollmentRequired, handleUnauthorized } from 'src/router/auth-guard';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { QueryClient } from '@tanstack/vue-query';
import AiConnectPage from './AiConnectPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { inspectMcpOAuth: vi.fn(), approveMcpOAuth: vi.fn(), denyMcpOAuth: vi.fn() },
}));
vi.mock('src/presentation/mcp/ai-connect-ticket', async (orig) => ({
  ...(await orig<typeof import('src/presentation/mcp/ai-connect-ticket')>()),
  leavePage: vi.fn(),
}));
const api = vi.mocked(dynamicApi);
const leave = vi.mocked(leavePage);

const INFO = (over: Partial<McpOAuthInspect> = {}): McpOAuthInspect => ({
  clientName: 'Claude', clientHost: 'claude.ai', redirectHost: 'claude.ai', loopback: false, userId: 'sales01', displayName: '王小明',
  scopes: ['business.read', 'business.write'], defaultScopes: ['business.read'], defaultExpiresOn: '2027-01-09', maxExpiresOn: '2027-03-10',
  reauthRequired: false, secondFactorRequired: false, existingCount: 0, existingLastUsedUtc: null, activeCount: 0, maxPerUser: 5, ...over,
});

let mounted: ReturnType<typeof mount> | undefined;
async function mountPage(path = '/account/ai-connect#t=TICKET1') {
  const router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/account/ai-connect', component: { template: '<i/>' } }, { path: '/:p(.*)*', component: { template: '<i/>' } }],
  });
  await router.push(path);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AiConnectPage))) };
  mounted = mount(Host, { attachTo: document.body, global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, router] } });
  await flushPromises();
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const click = async (id: string) => { q(id)!.click(); await flushPromises(); };
async function fill(id: string, value: string) {
  const el = (q(id)!.matches('input') ? q(id) : q(id)!.querySelector('input')) as HTMLInputElement;
  el.value = value;
  el.dispatchEvent(new Event('input'));
  await flushPromises();
}

describe('AiConnectPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    sessionStorage.clear();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.inspectMcpOAuth.mockResolvedValue(INFO());
    api.approveMcpOAuth.mockResolvedValue({ redirectUrl: 'https://claude.ai/api/cb?code=c&state=s' });
    api.denyMcpOAuth.mockResolvedValue({ redirectUrl: 'https://claude.ai/api/cb?error=access_denied' });
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('inspects the ticket from the hash and shows who connects, where it returns and which scopes', async () => {
    await mountPage();
    expect(api.inspectMcpOAuth).toHaveBeenCalledWith('TICKET1');
    expect(q('ai-connect-title')!.textContent).toContain('Claude');
    expect(q('ai-connect-source')!.querySelectorAll('code')).toHaveLength(2);
    expect(q('ai-connect-identity')!.textContent).toContain('王小明（sales01）');
    expect(q('ai-connect-loopback')).toBeNull();
    expect(q('ai-connect-password')).toBeNull();
    expect(q('ai-connect-existing')).toBeNull();
  });

  it('a client name with markup is shown as text, never as HTML', async () => {
    api.inspectMcpOAuth.mockResolvedValue(INFO({ clientName: '<b>Evil</b><img src=x>' }));
    await mountPage();
    const title = q('ai-connect-title')!;
    expect(title.textContent).toContain('<b>Evil</b><img src=x>');
    expect(title.querySelector('b, img')).toBeNull();
  });

  it('AC-17: a loopback return address shows the warning', async () => {
    api.inspectMcpOAuth.mockResolvedValue(INFO({ redirectHost: '127.0.0.1', loopback: true }));
    await mountPage();
    expect(q('ai-connect-loopback')!.textContent).toContain('你電腦上的程式');
  });

  it('approve sends the chosen scopes, expiry and no password when sign-in is recent, then leaves to the AI service', async () => {
    await mountPage();
    await click('ai-connect-approve');
    expect(api.approveMcpOAuth).toHaveBeenCalledWith({ ticket: 'TICKET1', scopes: ['business.read'], expiresOn: '2027-01-09', revokeExisting: true });
    expect(leave).toHaveBeenCalledWith('https://claude.ai/api/cb?code=c&state=s');
  });

  it('asks for the password (and code with 2FA) only when re-authentication is required', async () => {
    api.inspectMcpOAuth.mockResolvedValue(INFO({ reauthRequired: true, secondFactorRequired: true }));
    await mountPage();
    expect(q('ai-connect-password')).not.toBeNull();
    expect(q('ai-connect-code')).not.toBeNull();
    await fill('ai-connect-password', 'pw');
    await fill('ai-connect-code', ' 123456 ');
    await click('ai-connect-approve');
    expect(api.approveMcpOAuth).toHaveBeenCalledWith(expect.objectContaining({ password: 'pw', code: '123456' }));
  });

  it('shows the existing connection and lets the user keep it', async () => {
    api.inspectMcpOAuth.mockResolvedValue(INFO({ existingCount: 2, existingLastUsedUtc: null }));
    await mountPage();
    expect(q('ai-connect-existing')!.textContent).toContain('2 個連線');
    await click('ai-connect-revoke-existing');
    await click('ai-connect-approve');
    expect(api.approveMcpOAuth).toHaveBeenCalledWith(expect.objectContaining({ revokeExisting: false }));
  });

  it('a rejected approve shows the backend message and stays on the page', async () => {
    api.approveMcpOAuth.mockRejectedValue({ status: 409, code: 'tokenLimitReached', message: '每人最多 5 個' });
    await mountPage();
    await click('ai-connect-approve');
    expect(q('ai-connect-error')!.textContent).toContain('每人最多 5 個');
    expect(leave).not.toHaveBeenCalled();
  });

  it('S1: 填表期間超過剛登入時限，收到需要重新驗證時重新 inspect、保留已選範圍與到期日、顯示密碼欄', async () => {
    await mountPage();
    await click('ai-connect-scope-business.write');
    api.approveMcpOAuth.mockRejectedValueOnce({ status: 400, code: 'reauthFailed', errors: { password: ['請輸入目前密碼'] } });
    api.inspectMcpOAuth.mockResolvedValue(INFO({ reauthRequired: true }));
    await click('ai-connect-approve');
    expect(api.inspectMcpOAuth).toHaveBeenCalledTimes(2);
    expect(q('ai-connect-password')).not.toBeNull();
    expect(q('ai-connect-error')!.textContent).toContain('請輸入目前密碼');
    await fill('ai-connect-password', 'pw');
    await click('ai-connect-approve');
    expect(api.approveMcpOAuth).toHaveBeenLastCalledWith({
      ticket: 'TICKET1', scopes: ['business.read', 'business.write'], expiresOn: '2027-01-09', revokeExisting: true, password: 'pw',
    });
    expect(leave).toHaveBeenCalled();
  });

  it('S1: 已經在要求驗證時密碼錯誤只顯示訊息，不重新 inspect', async () => {
    api.inspectMcpOAuth.mockResolvedValue(INFO({ reauthRequired: true }));
    await mountPage();
    api.approveMcpOAuth.mockRejectedValueOnce({ status: 400, code: 'reauthFailed', errors: { password: ['密碼不正確'] } });
    await fill('ai-connect-password', 'wrong');
    await click('ai-connect-approve');
    expect(api.inspectMcpOAuth).toHaveBeenCalledTimes(1);
    expect(q('ai-connect-error')!.textContent).toContain('密碼不正確');
  });

  it('deny leaves with access_denied', async () => {
    await mountPage();
    await click('ai-connect-deny');
    expect(api.denyMcpOAuth).toHaveBeenCalledWith('TICKET1');
    expect(leave).toHaveBeenCalledWith('https://claude.ai/api/cb?error=access_denied');
  });

  it('a blocked user sees the reason with the host and a button back to the AI service', async () => {
    api.inspectMcpOAuth.mockResolvedValue({ blocked: 'clientNotAllowed', host: 'chat.example' });
    await mountPage();
    expect(q('ai-connect-reason')!.textContent).toContain('chat.example');
    expect(q('ai-connect-approve')).toBeNull();
    await click('ai-connect-back');
    expect(api.denyMcpOAuth).toHaveBeenCalledWith('TICKET1');
  });

  it('an error from the authorize endpoint is shown without calling the API and without a way back', async () => {
    await mountPage('/account/ai-connect#error=redirectUriInvalid');
    expect(api.inspectMcpOAuth).not.toHaveBeenCalled();
    expect(q('ai-connect-reason')!.textContent).toContain('導回網址不被允許');
    expect(q('ai-connect-back')).toBeNull();
  });

  it('an expired or used ticket shows the expiry reason', async () => {
    api.inspectMcpOAuth.mockRejectedValue({ status: 400, code: 'oauthRequestExpired', message: 'x' });
    await mountPage();
    expect(q('ai-connect-reason')!.textContent).toContain('已過期或無效');
  });

  it('an unknown reason falls back to the generic text', async () => {
    await mountPage('/account/ai-connect#error=somethingNew');
    expect(q('ai-connect-reason')!.textContent).toContain('目前無法連線');
  });

  it('reads the ticket stashed before login when the URL has no hash', async () => {
    sessionStorage.setItem('fw.aiConnect.hash', '#t=STASHED');
    await mountPage('/account/ai-connect');
    expect(api.inspectMcpOAuth).toHaveBeenCalledWith('STASHED');
  });
});

// #284：同意頁讀完暫存就刪，之後被 403／401 導走時 route.hash 是空的，要靠頁面還握著的憑證重新暫存
describe('AiConnectPage 離開去完成帳號要求再回來（#284）', () => {
  const STASH = 'fw.aiConnect.hash';
  const PATH = '/account/ai-connect';
  beforeEach(() => {
    vi.clearAllMocks();
    sessionStorage.clear();
    setActivePinia(createPinia());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.inspectMcpOAuth.mockResolvedValue(INFO());
    api.approveMcpOAuth.mockResolvedValue({ redirectUrl: 'https://claude.ai/api/cb?code=c&state=s' });
  });
  afterEach(() => { mounted?.unmount(); mounted = undefined; document.body.innerHTML = ''; });

  /** 真正的路由切換：同意頁掛在 router-view 上，被導走時會卸載、回來時重新掛載。 */
  async function mountApp(): Promise<Router> {
    const page = { template: '<i/>' };
    const router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: PATH, component: { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AiConnectPage))) } },
        { path: '/:p(.*)*', component: page },
      ],
    });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    mounted = mount({ render: () => h(RouterView) }, { attachTo: document.body, global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, router] } });
    return router;
  }
  /** 未登入開同意連結：憑證暫存、redirect 只帶路徑；登入後回同意頁（hash 為空）。 */
  async function openThroughLogin(router: Router) {
    await router.push(loginRedirectOf(router.resolve(`${PATH}#t=TICKET1`)));
    await flushPromises();
    expect(api.inspectMcpOAuth).toHaveBeenLastCalledWith('TICKET1');
    expect(router.currentRoute.value.hash).toBe('');
    expect(sessionStorage.getItem(STASH)).toBeNull();
  }

  it.each([
    ['twoFactorEnrollmentRequired', handleTwoFactorEnrollmentRequired, '/account/two-factor-setup'],
    ['passwordChangeRequired', handlePasswordChangeRequired, '/change-password'],
    ['401', (r: Router) => handleUnauthorized(r, new QueryClient()), '/login'],
  ])('按允許收到 %s，完成後回同意頁仍是同一張憑證', async (_name, handler, stepPath) => {
    const router = await mountApp();
    await openThroughLogin(router);
    useIdentityStore().setSession('sales01', false);
    // 同 http.ts 攔截器：先呼叫 handler，再把錯誤丟給呼叫端
    api.approveMcpOAuth.mockImplementationOnce(async () => { handler(router); throw { status: 403 }; });
    await click('ai-connect-approve');
    expect(router.currentRoute.value.path).toBe(stepPath);
    expect(router.currentRoute.value.fullPath).not.toContain('TICKET1');
    api.inspectMcpOAuth.mockClear();

    await router.replace(resumeAfterAccountStep(router.currentRoute.value.query.redirect));
    await flushPromises();
    expect(api.inspectMcpOAuth).toHaveBeenCalledWith('TICKET1');
    expect(sessionStorage.getItem(STASH)).toBeNull();
  });

  it('沒有使用中的憑證時 403 handler 不寫入暫存', async () => {
    const router = await mountApp();
    await router.push(PATH);
    await flushPromises();
    handleTwoFactorEnrollmentRequired(router);
    await flushPromises();
    expect(sessionStorage.getItem(STASH)).toBeNull();
  });

  it('憑證已用掉（允許成功）之後的 403 不再把它寫回暫存', async () => {
    const router = await mountApp();
    await openThroughLogin(router);
    await click('ai-connect-approve');
    expect(leave).toHaveBeenCalled();
    handleTwoFactorEnrollmentRequired(router);
    await flushPromises();
    expect(sessionStorage.getItem(STASH)).toBeNull();
  });

  it('離開同意頁後不再握著憑證：之後導去同意頁（無 hash）的暫存不會被舊憑證填入', async () => {
    const router = await mountApp();
    await openThroughLogin(router);
    await router.push('/account/ai-tokens');
    await flushPromises();
    expect(loginRedirectOf(router.resolve(PATH))).toBe(PATH);
    expect(sessionStorage.getItem(STASH)).toBeNull();
  });
});
