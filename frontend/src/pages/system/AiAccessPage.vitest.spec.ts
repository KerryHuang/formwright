import { onlineManager, QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { McpToken } from 'src/domain/mcp/mcp-types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import AiAccessPage from './AiAccessPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getMyMcp: vi.fn(), getMe: vi.fn(), getUsers: vi.fn(), getAdminMcpTokens: vi.fn(), adminRevokeMcpToken: vi.fn(), adminRevokeAllMcpTokens: vi.fn() },
}));
const api = vi.mocked(dynamicApi);
Element.prototype.scrollTo = () => {}; // jsdom 沒有 scrollTo，Quasar 選單開啟時會捲到目前選項

const TOKEN = (id: number, userId: string, over: Partial<McpToken> = {}): McpToken => ({
  id, userId, name: `權杖${id}`, last4: 'abcd', scopes: ['business.read'], createdUtc: '2026-11-21T00:00:00Z', expiresUtc: '2026-12-21T16:00:00Z',
  expiresOn: '2026-12-21', status: 'active', todayCalls: 0, ...over,
});
let mounted: ReturnType<typeof mount> | undefined;
let router: ReturnType<typeof createRouter>;

async function mountPage(isSystemAdmin = true, path = '/system/ai-access') {
  api.getMe.mockResolvedValue({ userId: 'admin', displayName: 'A', isSystemAdmin, groups: [], designer: { read: true, add: true, edit: true, delete: true } } as never);
  api.getUsers.mockResolvedValue([{ userId: 'admin', displayName: '管理員' }, { userId: 'amy', displayName: '艾美' }]);
  router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/system/ai-access', component: { template: '<i/>' } }, { path: '/:p(.*)*', component: { template: '<i/>' } }] });
  await router.push(path);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AiAccessPage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, createPinia(), router,
      [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
  await flushPromises();
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
/** 開 q-select 的選單並點選項。 */
async function pick(id: string, label: string) {
  (q(id)!.closest('.q-field')!.querySelector('.q-field__control') as HTMLElement).click();
  await flushPromises();
  const item = [...document.body.querySelectorAll('.q-menu .q-item')].find((i) => i.textContent?.includes(label)) as HTMLElement;
  item.click();
  await flushPromises();
}
const click = async (id: string) => { q(id)!.click(); await flushPromises(); };

describe('AiAccessPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    onlineManager.setOnline(true);
    api.getMyMcp.mockResolvedValue({ oauth: { available: true } } as never);
    api.getAdminMcpTokens.mockResolvedValue([TOKEN(1, 'amy'), TOKEN(2, 'admin', { status: 'revoked', revokeReason: 'admin' })]);
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('non-admins see the forbidden notice and no token request is made', async () => {
    await mountPage(false);
    expect(q('forbidden')).not.toBeNull();
    expect(api.getAdminMcpTokens).not.toHaveBeenCalled();
  });

  it('shows each token id on its card so the id in ops incident titles can be found', async () => {
    await mountPage();
    expect(q('ai-admin-token-1')!.querySelector('[data-testid="ai-token-id"]')!.textContent).toBe('#1');
    expect(q('ai-admin-token-2')!.querySelector('[data-testid="ai-token-id"]')!.textContent).toBe('#2');
  });

  it('lists everyone\'s tokens with the owner name; only active tokens can be revoked', async () => {
    await mountPage();
    expect(api.getAdminMcpTokens).toHaveBeenCalledWith({});
    expect(q('ai-admin-token-1')!.textContent).toContain('艾美');
    expect(q('ai-admin-token-1')!.textContent).toContain('權杖1');
    expect(q('ai-admin-token-2')!.textContent).toContain('已撤銷（管理員撤銷）');
    expect(q('ai-admin-revoke-1')).not.toBeNull();
    expect(q('ai-admin-revoke-2')).toBeNull();
  });

  it('a connector grant shows the connector tag and its return host', async () => {
    api.getAdminMcpTokens.mockResolvedValue([TOKEN(1, 'amy'), TOKEN(3, 'amy', { name: 'ChatGPT', last4: '', kind: 'oauth', redirectHost: 'chatgpt.com' })]);
    await mountPage();
    expect(q('ai-admin-token-1')!.querySelector('[data-testid="ai-connector-tag"]')).toBeNull();
    const card = q('ai-admin-token-3')!;
    expect(card.querySelector('[data-testid="ai-connector-tag"]')!.textContent).toContain('連接器');
    expect(card.querySelector('[data-testid="ai-token-source"]')!.textContent).toContain('來自 chatgpt.com');
  });

  it('filters by user and status through the API', async () => {
    await mountPage();
    await pick('ai-admin-filter-user', '艾美');
    await pick('ai-admin-filter-status', '有效');
    expect(api.getAdminMcpTokens).toHaveBeenLastCalledWith({ userId: 'amy', status: 'active' });
  });

  it('revokes one token only after the confirmation', async () => {
    api.adminRevokeMcpToken.mockResolvedValue(undefined);
    await mountPage();
    await click('ai-admin-revoke-1');
    expect(api.adminRevokeMcpToken).not.toHaveBeenCalled();
    expect(q('ai-admin-revoke-confirm')!.textContent).toContain('艾美');
    await click('ai-admin-revoke-confirm-yes');
    expect(api.adminRevokeMcpToken).toHaveBeenCalledWith(1);
  });

  it('revokes all of one person\'s tokens after the confirmation and reports the count', async () => {
    api.adminRevokeAllMcpTokens.mockResolvedValue({ revoked: 2 });
    await mountPage();
    await click('ai-admin-revoke-all-1');
    expect(api.adminRevokeAllMcpTokens).not.toHaveBeenCalled();
    expect(q('ai-admin-revoke-all-confirm')!.textContent).toContain('艾美');
    await click('ai-admin-revoke-all-confirm-yes');
    expect(api.adminRevokeAllMcpTokens).toHaveBeenCalledWith('amy');
    expect(q('ai-admin-revoked')!.textContent).toContain('2');
  });

  it('the help tab covers data leaving to AI providers, limiting groups and marking sensitive fields, and links to policies and the audit log', async () => {
    await mountPage(true, '/system/ai-access?tab=help');
    const help = q('ai-admin-help')!;
    expect(help.textContent).toContain('AI 服務商');
    expect(help.textContent).toContain('限定使用對象');
    expect(help.textContent).toContain('不提供給 AI 工具');
    expect(help.querySelector('a[href="/system/policies"]')).not.toBeNull();
    expect(help.querySelector('a[href="/system/audit?channel=mcp"]')).not.toBeNull();
  });

  it('AC-34 filters by type: all, access tokens, connectors', async () => {
    await mountPage();
    (q('ai-admin-filter-kind')!.closest('.q-field')!.querySelector('.q-field__control') as HTMLElement).click();
    await flushPromises();
    expect([...document.body.querySelectorAll('.q-menu .q-item')].map((i) => i.textContent?.trim())).toEqual(['全部', '存取權杖', '連接器']);
    document.body.querySelectorAll<HTMLElement>('.q-menu .q-item')[2]!.click();
    await flushPromises();
    expect(api.getAdminMcpTokens).toHaveBeenLastCalledWith({ kind: 'oauth' });
    await pick('ai-admin-filter-kind', '存取權杖');
    expect(api.getAdminMcpTokens).toHaveBeenLastCalledWith({ kind: 'personal' });
    await pick('ai-admin-filter-kind', '全部');
    expect(api.getAdminMcpTokens).toHaveBeenLastCalledWith({});
  });

  it('AC-34 the help tab explains connectors and shows that they are available', async () => {
    api.getMyMcp.mockResolvedValue({ oauth: { available: true } } as never);
    await mountPage(true, '/system/ai-access?tab=help');
    const section = q('ai-admin-help-connectors')!;
    expect(section.textContent).toContain('refresh token 直到授權到期日');
    expect(section.textContent).toContain('允許的 AI 服務網域');
    expect(section.textContent).toContain('預設不允許');
    expect(q('ai-admin-connector-status')!.textContent).toContain('可以使用');
  });

  it.each([
    ['noPublicHttpsUrl', '沒有設定 https 公開網址'],
    ['publicUrlHasPath', '帶有路徑'],
    ['disabled', '沒有打開'],
    ['policyInvalid', '政策設定有誤或無法讀取'],
  ])('AC-34 the help tab shows why connectors are unavailable (%s)', async (reason, text) => {
    api.getMyMcp.mockResolvedValue({ oauth: { available: false, reason } } as never);
    await mountPage(true, '/system/ai-access?tab=help');
    expect(q('ai-admin-connector-status')!.textContent).toContain('不能使用');
    expect(q('ai-admin-connector-status')!.textContent).toContain(text);
  });

  it('the help tab shows an error instead of a status when it cannot be read', async () => {
    api.getMyMcp.mockRejectedValue({ status: 500 });
    await mountPage(true, '/system/ai-access?tab=help');
    expect(q('ai-admin-connector-error')).not.toBeNull();
    expect(q('ai-admin-connector-status')).toBeNull();
  });

  it('remembers the tab in the URL', async () => {
    await mountPage();
    await click('ai-admin-tab-help');
    expect(router.currentRoute.value.query.tab).toBe('help');
  });
});
