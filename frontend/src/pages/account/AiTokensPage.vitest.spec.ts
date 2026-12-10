import { onlineManager, QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { McpInfo, McpToken } from 'src/domain/mcp/mcp-types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import AiTokensPage from './AiTokensPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getMyMcp: vi.fn(), getMyMcpTokens: vi.fn(), createMcpToken: vi.fn(), revokeMyMcpToken: vi.fn(), getMcpTokenCalls: vi.fn(), getMe: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const INFO: McpInfo = {
  enabled: true, canUse: true, reason: null, scopes: ['business.read', 'business.write'], defaultScopes: ['business.read'], defaultExpiresOn: '2026-12-21', maxExpiresOn: '2027-02-19',
  serverUrl: 'https://fw.example/mcp',
  examples: { claudeCode: "claude mcp add --transport http formwright https://fw.example/mcp --header 'Authorization: Bearer ${FORMWRIGHT_TOKEN}'", codex: '[mcp_servers.formwright]\nurl = "https://fw.example/mcp"' },
  oauth: { available: true },
};
const TOKEN = (over: Partial<McpToken> = {}): McpToken => ({
  id: 1, userId: 'admin', name: '筆電', last4: 'abcd', scopes: ['business.read'], createdUtc: '2026-11-21T00:00:00Z', expiresUtc: '2026-12-21T16:00:00Z',
  expiresOn: '2026-12-21', status: 'active', todayCalls: 3, ...over,
});

let mounted: ReturnType<typeof mount> | undefined;
let queryClient: QueryClient;
const mountPage = async () => {
  setActivePinia(createPinia());
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  queryClient = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(AiTokensPage))) };
  mounted = mount(Host, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], i18n, [VueQueryPlugin, { queryClient }]] },
  });
  await flushPromises();
};
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const click = async (id: string) => { q(id)!.click(); await flushPromises(); };
/** q-dialog 關閉有轉場，節點要等動畫結束才移除。 */
const gone = (id: string) => vi.waitFor(() => expect(q(id)).toBeNull());
async function fill(id: string, value: string) {
  const el = q(id) as HTMLInputElement;
  el.value = value;
  el.dispatchEvent(new Event('input'));
  await flushPromises();
}
const CREATED = { token: 'fwp_SECRETSECRET', item: TOKEN({ id: 2, name: '新的' }) };

describe('AiTokensPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    onlineManager.setOnline(true);
    api.getMyMcp.mockResolvedValue(INFO);
    api.getMyMcpTokens.mockResolvedValue([TOKEN()]);
    api.getMcpTokenCalls.mockResolvedValue([]);
    api.getMe.mockResolvedValue({ userId: 'sales01', twoFactor: { enabled: false, required: false, recoveryCodesLeft: 0 } } as never);
  });
  afterEach(() => { mounted?.unmount(); document.body.innerHTML = ''; });

  it('shows the token id on the card so it matches the id in ops incident titles', async () => {
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ id: 12 })]);
    await mountPage();
    expect(q('ai-token-12')!.querySelector('[data-testid="ai-token-id"]')!.textContent).toBe('#12');
  });

  it('a connector grant shows the connector tag and where it returns to instead of the last four characters', async () => {
    api.getMyMcpTokens.mockResolvedValue([
      TOKEN({ id: 1 }),
      TOKEN({ id: 2, name: 'Claude', last4: '', kind: 'oauth', redirectHost: 'claude.ai', status: 'revoked', revokeReason: 'replaced' }),
    ]);
    await mountPage();
    const personal = q('ai-token-1')!;
    expect(personal.querySelector('[data-testid="ai-connector-tag"]')).toBeNull();
    expect(personal.querySelector('[data-testid="ai-token-source"]')!.textContent).toContain('abcd');
    const connector = q('ai-token-2')!;
    expect(connector.querySelector('[data-testid="ai-connector-tag"]')!.textContent).toContain('連接器');
    expect(connector.querySelector('[data-testid="ai-token-source"]')!.textContent).toContain('來自 claude.ai');
    expect(connector.textContent).toContain('被新的連線取代');
  });

  const ids = (section: string) => [...q(`ai-section-${section}`)!.querySelectorAll('[data-testid^="ai-token-"].q-card')].map((e) => e.getAttribute('data-testid'));

  it('AC-33 splits the page into connectors and access tokens, each listing only its own kind', async () => {
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ id: 1 }), TOKEN({ id: 2, name: 'Claude', last4: '', kind: 'oauth', redirectHost: 'claude.ai' })]);
    await mountPage();
    expect(q('ai-section-connectors')!.textContent).toContain('AI 服務連接器');
    expect(q('ai-section-personal')!.textContent).toContain('存取權杖');
    expect(ids('connectors')).toEqual(['ai-token-2']);
    expect(ids('personal')).toEqual(['ai-token-1']);
    expect(q('ai-section-personal')!.querySelector('[data-testid="ai-create"]')).not.toBeNull();
    // 連接器區排在上面
    expect(q('ai-section-connectors')!.compareDocumentPosition(q('ai-section-personal')!) & Node.DOCUMENT_POSITION_FOLLOWING).toBeTruthy();
  });

  it('AC-33 tells how to connect with the server URL and copies it', async () => {
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    await mountPage();
    expect(q('ai-connect-howto')!.textContent).toContain('在 Claude 或 ChatGPT 新增自訂連接器，伺服器網址填 https://fw.example/mcp');
    expect(q('ai-connect-blocked')).toBeNull();
    await click('ai-connect-copy');
    expect(writeText).toHaveBeenCalledWith('https://fw.example/mcp');
    expect(q('ai-connect-copy')!.textContent).toContain('已複製');
  });

  it('says so when the server URL cannot be copied automatically', async () => {
    Object.defineProperty(navigator, 'clipboard', { value: { writeText: vi.fn().mockRejectedValue(new Error('denied')) }, configurable: true });
    await mountPage();
    await click('ai-connect-copy');
    expect(q('ai-connect-copy-failed')).not.toBeNull();
  });

  it.each([
    ['noPublicHttpsUrl', '沒有 https 公開網址'],
    ['publicUrlHasPath', '公開網址帶有路徑'],
    ['disabled', '系統管理員沒有開放 AI 服務連接器'],
    ['policyInvalid', 'AI 連線設定有誤'],
    ['brandNew', '目前不能使用 AI 服務連接器'],
  ])('AC-33 shows why connectors are unavailable (%s) instead of the connect instructions', async (reason, text) => {
    api.getMyMcp.mockResolvedValue({ ...INFO, oauth: { available: false, reason: reason as never } });
    await mountPage();
    expect(q('ai-connect-blocked')!.textContent).toContain(text);
    expect(q('ai-connect-howto')).toBeNull();
    expect(q('ai-connect-copy')).toBeNull();
    // 個人權杖不受影響
    expect(q('ai-create')!.hasAttribute('disabled')).toBe(false);
  });

  it('gives no connect instructions to someone who cannot use AI connections, or when the server sends no connector status', async () => {
    api.getMyMcp.mockResolvedValue({ ...INFO, canUse: false, reason: 'notAllowed' });
    await mountPage();
    expect(q('ai-connect-howto')).toBeNull();
    expect(q('ai-connect-blocked')!.textContent).toContain('原因見本頁上方');
    mounted!.unmount();
    document.body.innerHTML = '';
    const { oauth: _, ...legacy } = INFO;
    api.getMyMcp.mockResolvedValue(legacy);
    await mountPage();
    expect(q('ai-connect-howto')).toBeNull();
    expect(q('ai-connect-blocked')).not.toBeNull();
  });

  it('AC-35 shows the two Demo connector cards, one active and one replaced', async () => {
    api.getMyMcp.mockResolvedValue({ ...INFO, canUse: false, reason: 'accountBlocked', oauth: { available: false, reason: 'disabled' } });
    api.getMyMcpTokens.mockResolvedValue([
      TOKEN({ id: 7, userId: 'sales01', name: 'Claude', last4: '', kind: 'oauth', redirectHost: 'claude.ai' }),
      TOKEN({ id: 6, userId: 'sales01', name: 'ChatGPT', last4: '', kind: 'oauth', redirectHost: 'chatgpt.com', status: 'revoked', revokeReason: 'replaced' }),
    ]);
    await mountPage();
    expect(ids('connectors')).toEqual(['ai-token-7', 'ai-token-6']);
    expect(q('ai-token-7')!.textContent).toContain('有效');
    expect(q('ai-token-7')!.textContent).toContain('來自 claude.ai');
    expect(q('ai-token-6')!.textContent).toContain('已撤銷（被新的連線取代）');
    expect(q('ai-empty-personal')).not.toBeNull();
    expect(q('ai-empty-connectors')).toBeNull();
  });

  it('lists tokens with status, expiry and today calls', async () => {
    await mountPage();
    const card = q('ai-token-1')!;
    expect(card.textContent).toContain('筆電');
    expect(card.textContent).toContain('2026-12-21');
    expect(card.textContent).toContain('有效');
    expect(card.textContent).toContain('3');
    expect(q('ai-reason')).toBeNull();
  });

  it.each([
    ['disabled', '系統管理員已關閉 AI 連線'],
    ['notAllowed', '你不在可使用 AI 連線的對象內'],
    ['policyInvalid', '政策設定有誤或無法讀取'],
    ['demoSite', 'Demo 站不開放 AI 連線'],
    ['accountBlocked', '這個帳號不能使用 AI 連線'],
  ] as const)('shows the %s reason, disables create, and still lists existing tokens', async (reason, text) => {
    api.getMyMcp.mockResolvedValue({ ...INFO, canUse: false, reason });
    await mountPage();
    expect(q('ai-reason')!.textContent).toContain(text);
    expect(q('ai-create')!.hasAttribute('disabled')).toBe(true);
    expect(q('ai-token-1')).not.toBeNull();
  });

  it('keeps create disabled until the info has been read', async () => {
    api.getMyMcp.mockReturnValue(new Promise(() => {}));
    await mountPage();
    expect(q('ai-create')!.hasAttribute('disabled')).toBe(true);
  });

  it('shows revoked tokens with the reason, and offers no revoke', async () => {
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ status: 'revoked', revokeReason: 'passwordReset' })]);
    await mountPage();
    expect(q('ai-token-1')!.textContent).toContain('已撤銷（管理員重設密碼）');
    expect(q('ai-revoke-1')).toBeNull();
  });

  it('expands a token to show its recent calls', async () => {
    api.getMcpTokenCalls.mockResolvedValue([{ id: 9, action: 'mcp.tool.call', tool: 'list_records', occurredUtc: '2026-11-21T02:00:00Z', result: 'success' }]);
    await mountPage();
    expect(api.getMcpTokenCalls).not.toHaveBeenCalled();
    await click('ai-expand-1');
    expect(api.getMcpTokenCalls).toHaveBeenCalledWith(1);
    expect(q('ai-calls-1')!.textContent).toContain('list_records');
  });

  it('asks about the connector, not a token, when revoking a connector', async () => {
    api.revokeMyMcpToken.mockResolvedValue(undefined);
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ id: 2, name: 'Claude', last4: '', kind: 'oauth', redirectHost: 'claude.ai' })]);
    await mountPage();
    await click('ai-revoke-2');
    const dialog = q('ai-revoke-confirm')!.textContent;
    expect(dialog).toContain('撤銷連接器「Claude」？');
    expect(dialog).toContain('撤銷後，這個 AI 服務會立刻連不上，下次使用要重新連線，而且無法復原。');
    expect(dialog).not.toContain('權杖');
    await click('ai-revoke-confirm-yes');
    expect(api.revokeMyMcpToken).toHaveBeenCalledWith(2);
  });

  it('revokes only after the confirmation', async () => {
    api.revokeMyMcpToken.mockResolvedValue(undefined);
    await mountPage();
    await click('ai-revoke-1');
    expect(api.revokeMyMcpToken).not.toHaveBeenCalled();
    expect(q('ai-revoke-confirm')!.textContent).toContain('撤銷權杖「筆電」？');
    expect(q('ai-revoke-confirm')!.textContent).toContain('使用這把權杖的 AI 工具會立刻連不上');
    await click('ai-revoke-confirm-yes');
    expect(api.revokeMyMcpToken).toHaveBeenCalledWith(1);
  });

  it('creates a token with the API defaults and shows the plaintext once with connection examples', async () => {
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    expect((q('ai-expires') as HTMLInputElement).value).toBe(INFO.defaultExpiresOn);
    expect(q('ai-scopes')!.textContent).toContain('讀取業務資料');
    expect(document.body.textContent).toContain(INFO.maxExpiresOn);
    await fill('ai-name', '新的');
    await fill('ai-password', 'pw-123456');
    await click('ai-submit');
    expect(api.createMcpToken).toHaveBeenCalledWith({ name: '新的', scopes: ['business.read'], expiresOn: INFO.defaultExpiresOn, password: 'pw-123456' });
    expect(q('ai-secret')!.textContent).toContain('fwp_SECRETSECRET');
    expect(q('ai-example-claude')!.textContent).toContain('claude mcp add --transport http formwright https://fw.example/mcp');
    expect(q('ai-example-codex')!.textContent).toContain('[mcp_servers.formwright]');
    expect(q('ai-example-env')!.textContent).toContain('FORMWRIGHT_TOKEN');
    // 明文與密碼都不留在查詢與 mutation 快取
    const cache = JSON.stringify([queryClient.getMutationCache().getAll().map((m) => m.state.variables)]);
    expect(cache).not.toContain('pw-123456');
  });

  it('asks for the authenticator code when the account has two-factor on (account security design §8.9)', async () => {
    api.getMe.mockResolvedValue({ userId: 'sales01', twoFactor: { enabled: true, required: false, recoveryCodesLeft: 10 } } as never);
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    await fill('ai-name', '新的');
    await fill('ai-password', 'pw-123456');
    await fill('ai-code', ' 123456 ');
    await click('ai-submit');
    expect(api.createMcpToken).toHaveBeenCalledWith({
      name: '新的', scopes: ['business.read'], expiresOn: INFO.defaultExpiresOn, password: 'pw-123456', code: '123456',
    });
    expect(JSON.stringify(queryClient.getMutationCache().getAll().map((m) => m.state.variables))).not.toContain('123456');
  });

  it('no code field without two-factor', async () => {
    await mountPage();
    await click('ai-create');
    expect(q('ai-code')).toBeNull();
  });

  it('asks before closing the one-time screen, and closing wipes the plaintext', async () => {
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    await fill('ai-name', '新的');
    await fill('ai-password', 'pw-123456');
    await click('ai-submit');
    await click('ai-secret-close');
    expect(q('ai-close-confirm')).not.toBeNull();
    expect(q('ai-secret')!.textContent).toContain('fwp_SECRETSECRET');
    await click('ai-close-keep');
    await gone('ai-close-confirm');
    expect(q('ai-secret')).not.toBeNull();
    await click('ai-secret-close');
    await click('ai-close-anyway');
    await gone('ai-secret');
    expect(document.body.textContent).not.toContain('fwp_SECRETSECRET');
    // reset() 只解除訂閱，含明文的 mutation 由 gcTime 0 的 setTimeout 移出快取；畫面是同步消失的，所以這裡要等快取清掉
    await vi.waitFor(() => expect(JSON.stringify(queryClient.getMutationCache().getAll().map((m) => m.state.data))).not.toContain('fwp_'));
  });

  const esc = async () => {
    // Quasar 的 Esc 要 keydown 再 keyup（都掛在 window）才算一次
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', keyCode: 27 }));
    window.dispatchEvent(new KeyboardEvent('keyup', { key: 'Escape', keyCode: 27 }));
    await flushPromises();
  };

  it('Esc closes the form screen directly (nothing to lose yet)', async () => {
    await mountPage();
    await click('ai-create');
    expect(q('ai-dialog')).not.toBeNull();
    await esc();
    await gone('ai-dialog');
  });

  it('Esc on the one-time screen asks first and keeps the plaintext', async () => {
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    await fill('ai-name', 'x');
    await fill('ai-password', 'p');
    await click('ai-submit');
    await esc();
    expect(q('ai-close-confirm')).not.toBeNull();
    expect(q('ai-secret')!.textContent).toContain('fwp_SECRETSECRET');
  });

  it('sends null for an empty or half-typed expiry so the server answers with its own message', async () => {
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    await fill('ai-name', 'x');
    await fill('ai-password', 'p');
    await fill('ai-expires', '2026-1');
    await click('ai-submit');
    expect(api.createMcpToken.mock.calls[0]![0]).toMatchObject({ expiresOn: null });
  });

  it('checks only the API default scopes when the dialog opens; write must be ticked explicitly', async () => {
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    expect(q('ai-scope-business.read')!.getAttribute('aria-checked')).toBe('true');
    expect(q('ai-scope-business.write')!.getAttribute('aria-checked')).toBe('false');
    expect(q('ai-scope-business.write')!.textContent).toContain('新增與修改業務資料');
    await click('ai-scope-business.write');
    await fill('ai-name', '可寫');
    await fill('ai-password', 'pw-123456');
    await click('ai-submit');
    expect(api.createMcpToken.mock.calls[0]![0]).toMatchObject({ scopes: ['business.read', 'business.write'] });
  });

  it('labels the scope checkbox with the plain-language text, the code only as a caption', async () => {
    await mountPage();
    await click('ai-create');
    expect(q('ai-scope-business.read')!.getAttribute('aria-label') ?? q('ai-scope-business.read')!.textContent).toContain('讀取業務資料');
  });

  it('offers the design read scope only when me/mcp lists it, unticked by default, and sends it once ticked', async () => {
    api.getMyMcp.mockResolvedValue({ ...INFO, scopes: ['business.read', 'business.write', 'design.read'] });
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    const design = q('ai-scope-design.read')!;
    expect(design.getAttribute('aria-checked')).toBe('false');
    expect(design.textContent).toContain('讀取模組設計：查看模組、欄位、規則、檢視與報表的定義（唯讀）');
    expect(q('ai-scope-design.write')).toBeNull();
    await click('ai-scope-design.read');
    await fill('ai-name', '設計');
    await fill('ai-password', 'pw-123456');
    await click('ai-submit');
    expect(api.createMcpToken.mock.calls[0]![0]).toMatchObject({ scopes: ['business.read', 'design.read'] });
  });

  it('offers the design write scope when me/mcp lists it, unticked, with the needs-read hint, and sends both once ticked (mcp3 §10)', async () => {
    api.getMyMcp.mockResolvedValue({ ...INFO, scopes: ['business.read', 'business.write', 'design.read', 'design.write'] });
    api.createMcpToken.mockResolvedValue(CREATED);
    await mountPage();
    await click('ai-create');
    const write = q('ai-scope-design.write')!;
    expect(write.getAttribute('aria-checked')).toBe('false');
    expect(write.textContent).toContain('修改模組設計：建立草稿模組，新增與修改區塊、欄位、選項、規則、檢視、報表；刪除欄位與模組要你確認');
    expect(q('ai-scope-hint-design.write')!.textContent).toContain('要同時勾選「讀取模組設計」');
    expect(q('ai-scope-hint-design.read')).toBeNull();
    await click('ai-scope-design.read');
    await click('ai-scope-design.write');
    await fill('ai-name', '設計寫入');
    await fill('ai-password', 'pw-123456');
    await click('ai-submit');
    expect(api.createMcpToken.mock.calls[0]![0]).toMatchObject({ scopes: ['business.read', 'design.read', 'design.write'] });
  });

  it('labels a design write token in the token list with the plain-language scope text', async () => {
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ scopes: ['design.read', 'design.write'] })]);
    await mountPage();
    expect(q('ai-token-1')!.textContent).toContain('修改模組設計');
  });

  it('shows no design scope checkbox when me/mcp does not list it (policy off or no designer rights)', async () => {
    await mountPage();
    await click('ai-create');
    expect(q('ai-scope-business.read')).not.toBeNull();
    expect(q('ai-scope-design.read')).toBeNull();
  });

  it('labels a design read token in the token list with the plain-language scope text', async () => {
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ scopes: ['business.read', 'design.read'] })]);
    await mountPage();
    expect(q('ai-token-1')!.textContent).toContain('讀取模組設計');
  });

  it('shows an error when me/mcp cannot be read', async () => {
    api.getMyMcp.mockRejectedValue({ status: 500 });
    await mountPage();
    expect(q('ai-info-error')).not.toBeNull();
  });

  it('falls back to a generic text for an unknown reason and for a revoked token without a reason', async () => {
    api.getMyMcp.mockResolvedValue({ ...INFO, canUse: false, reason: 'brandNew' as never });
    api.getMyMcpTokens.mockResolvedValue([TOKEN({ status: 'revoked' })]);
    await mountPage();
    expect(q('ai-reason')!.textContent).not.toContain('aiTokens.');
    expect(q('ai-token-1')!.textContent).toContain('已撤銷');
    expect(q('ai-token-1')!.textContent).not.toContain('（）');
  });

  it('copies the plaintext', async () => {
    api.createMcpToken.mockResolvedValue(CREATED);
    const writeText = vi.fn().mockResolvedValue(undefined);
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true });
    await mountPage();
    await click('ai-create');
    await fill('ai-name', 'x');
    await fill('ai-password', 'p');
    await click('ai-submit');
    await click('ai-copy');
    expect(writeText).toHaveBeenCalledWith('fwp_SECRETSECRET');
  });

  it('shows the server message when creation is rejected and keeps the dialog', async () => {
    api.createMcpToken.mockRejectedValue({ status: 400, errors: { password: ['密碼不正確'] } });
    await mountPage();
    await click('ai-create');
    await fill('ai-name', 'x');
    await fill('ai-password', 'bad');
    await click('ai-submit');
    expect(q('ai-create-error')!.textContent).toContain('密碼不正確');
    expect(q('ai-secret')).toBeNull();
  });
  it('hints under the write scope that it needs read, and shows the server 400 when only write is sent', async () => {
    api.createMcpToken.mockRejectedValue({ status: 400, errors: { scopes: ['勾選寫入範圍時，也要勾選同一類的讀取範圍'] } });
    await mountPage();
    await click('ai-create');
    expect(q('ai-scope-hint-business.write')!.textContent).toContain('同時勾選');
    expect(q('ai-scope-hint-business.read')).toBeNull();
    await click('ai-scope-business.read');
    await click('ai-scope-business.write');
    await fill('ai-name', '只寫');
    await fill('ai-password', 'pw-123456');
    await click('ai-submit');
    expect(api.createMcpToken.mock.calls[0]![0]).toMatchObject({ scopes: ['business.write'] });
    expect(q('ai-create-error')!.textContent).toContain('也要勾選同一類的讀取範圍');
    expect(q('ai-secret')).toBeNull();
  });
});
