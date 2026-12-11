import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import enUS from 'shared/i18n/en-US/ui.json';
import th from 'shared/i18n/th/ui.json';
import vn from 'shared/i18n/vi/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { http } from 'src/services/api/http';
import MainLayout from './MainLayout.vue';

const USERS = [{ userId: 'admin', displayName: 'admin' }];
const ME = { userId: 'admin', displayName: 'admin', isSystemAdmin: false, groups: [], designer: { read: false, add: false, edit: false, delete: false } };

/** 手機 390、平板 820、筆電 1366、桌機 1920；Quasar 的 md 斷點是 1024，低於它選單是覆蓋式抽屜。 */
async function mountAtWidth(width: number, locale: 'zh-TW' | 'en-US' = 'zh-TW', start = '/') {
  window.innerWidth = width;
  // Quasar 的 Screen 是單例，只在 resize 時重新量測（有 50 毫秒的節流）
  window.dispatchEvent(new Event('resize'));
  await new Promise((r) => setTimeout(r, 80));
  const pinia = createPinia();
  setActivePinia(pinia);
  http.defaults.adapter = async (config) => ({
    data: config.url === '/me' ? ME : config.url === '/users' ? USERS : config.url === '/notifications' ? { items: [], unreadCount: 3 } : config.url === '/me/mcp' ? { enabled: true, canUse: true } : [], status: 200, statusText: 'OK', headers: {}, config,
  });
  const stub = { template: '<i/>' };
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: stub }, { path: '/reports', component: stub }, { path: '/designer', component: stub, meta: { collapseDrawer: true } }, { path: '/designing', component: stub, meta: { designing: true } }] });
  await router.push(start);
  const i18n = createI18n({ legacy: false, locale, messages: { 'zh-TW': zhTW, 'en-US': enUS } });
  const w = mount(MainLayout, {
    attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
  });
  await flushPromises();
  return { w, router };
}

/** 覆蓋式抽屜的遮罩：收合時仍在 DOM 但有 hidden 類別。 */
const backdrop = () => document.querySelector<HTMLElement>('.q-drawer__backdrop');
const drawerOpen = () => { const b = backdrop(); return b !== null && !b.classList.contains('hidden'); };

describe('MainLayout 頂列的 AI 存取權杖入口', () => {
  const original = window.innerWidth;
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { window.innerWidth = original; document.body.innerHTML = ''; });

  it('390px 只剩圖示（帶無障礙標籤），避免頂列擠到橫捲；1366px 顯示文字', async () => {
    const narrow = await mountAtWidth(390);
    const link = narrow.w.get('[data-testid="ai-tokens-link"]');
    expect(link.attributes('aria-label')).toBe(zhTW.aiTokens.entry);
    expect(link.text()).not.toContain(zhTW.aiTokens.entry);
    narrow.w.unmount();
    const wide = await mountAtWidth(1366);
    expect(wide.w.get('[data-testid="ai-tokens-link"]').text()).toContain(zhTW.aiTokens.entry);
    wide.w.unmount();
  });
});

describe('MainLayout 頁首高度變數', () => {
  const original = window.innerWidth;
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { window.innerWidth = original; document.body.innerHTML = ''; document.documentElement.style.removeProperty('--app-header-h'); });

  it('頁首尺寸變動時寫成 --app-header-h，讓固定在頁首下方的標題列跟著移動', async () => {
    const { w } = await mountAtWidth(1366);
    const header = w.findComponent(quasar.QHeader);
    header.findComponent(quasar.QResizeObserver).vm.$emit('resize', { width: 1366, height: 84 });
    expect(document.documentElement.style.getPropertyValue('--app-header-h')).toBe('84px');
    header.findComponent(quasar.QResizeObserver).vm.$emit('resize', { width: 390, height: 50 });
    expect(document.documentElement.style.getPropertyValue('--app-header-h')).toBe('50px');
    w.unmount();
    expect(document.documentElement.style.getPropertyValue('--app-header-h')).toBe('');
  });
});

describe('MainLayout 響應式選單', () => {
  const original = window.innerWidth;
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { window.innerWidth = original; document.body.innerHTML = ''; });

  it.each([[390], [820]])('%ipx（手機、平板）：預設收合，有帶無障礙標籤的 ☰ 鈕', async (width) => {
    const { w } = await mountAtWidth(width);
    expect(drawerOpen()).toBe(false);
    const toggle = w.find('[data-testid="menu-toggle"]');
    expect(toggle.exists()).toBe(true);
    expect(toggle.attributes('aria-label')).toBe(zhTW.menu.toggle);
    w.unmount();
  });

  it.each([[1366], [1920]])('%ipx（筆電、桌機）：選單常駐、沒有遮罩，☰ 鈕切換縮成圖示列', async (width) => {
    localStorage.removeItem('menu.mini');
    const { w } = await mountAtWidth(width);
    expect(w.find('.q-drawer--standard').exists()).toBe(true);
    expect(w.find('.q-drawer--mini').exists()).toBe(false);
    expect(drawerOpen()).toBe(false);
    const toggle = w.get('[data-testid="menu-toggle"]');
    expect(toggle.attributes('aria-expanded')).toBe('true');
    await toggle.trigger('click');
    expect(w.find('.q-drawer--mini').exists()).toBe(true);
    expect(toggle.attributes('aria-expanded')).toBe('false');
    expect(drawerOpen()).toBe(false);
    // 縮起來時文字仍在 DOM（視覺隱藏），項目保有可讀名稱
    expect(w.get('[data-testid="reports-menu"]').text()).toContain(zhTW.menu.myReports);
    await toggle.trigger('click');
    expect(w.find('.q-drawer--mini').exists()).toBe(false);
    w.unmount();
  });

  it('縮成圖示列記在瀏覽器，重新載入維持；手機寬度不受影響', async () => {
    localStorage.removeItem('menu.mini');
    const first = await mountAtWidth(1366);
    await first.w.get('[data-testid="menu-toggle"]').trigger('click');
    first.w.unmount();
    const again = await mountAtWidth(1366);
    expect(again.w.find('.q-drawer--mini').exists()).toBe(true);
    again.w.unmount();
    const phone = await mountAtWidth(390);
    await phone.w.get('[data-testid="menu-toggle"]').trigger('click');
    expect(drawerOpen()).toBe(true);
    expect(phone.w.find('.q-drawer--mini').exists()).toBe(false);
    phone.w.unmount();
    localStorage.removeItem('menu.mini');
  });

  // jsdom 不排版，量不到 scrollWidth；改驗會撐寬頁首的東西：鈴鐺只有圖示（沒有文字標籤），badge 浮在圖示上不佔寬
  it.each([[390], [820], [1366], [1920]])('%ipx：頁首有通知鈴鐺，只有圖示，未讀數是浮動 badge', async (width) => {
    const { w } = await mountAtWidth(width);
    const bell = w.get('[data-testid="notification-bell"]');
    expect(bell.text()).toBe('notifications3');
    expect(bell.classes()).toContain('q-btn--round');
    expect(bell.get('[data-testid="notification-badge"]').classes()).toContain('q-badge--floating');
    expect(bell.attributes('aria-label')).toBe(zhTW.notifications.title);
    w.unmount();
  });

  it('390px 英文介面：「帳號安全」只有圖示，帶 aria-label 與 tooltip，不擠壓品牌名', async () => {
    const { w } = await mountAtWidth(390, 'en-US');
    const link = w.get('[data-testid="account-security-link"]');
    expect(link.text()).not.toContain(enUS.accountSecurity.title);
    expect(link.attributes('aria-label')).toBe(enUS.accountSecurity.title);
    expect(link.findComponent(quasar.QTooltip).exists()).toBe(true);
    w.unmount();
  });

  it('1366px 英文介面：「帳號安全」維持文字', async () => {
    const { w } = await mountAtWidth(1366, 'en-US');
    expect(w.get('[data-testid="account-security-link"]').text()).toContain(enUS.accountSecurity.title);
    w.unmount();
  });

  it('☰ 鈕開啟覆蓋式抽屜；點選項目後關閉', async () => {
    const { w, router } = await mountAtWidth(390);
    await w.find('[data-testid="menu-toggle"]').trigger('click');
    expect(drawerOpen()).toBe(true);
    await w.find('[data-testid="reports-menu"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/reports');
    expect(drawerOpen()).toBe(false);
    w.unmount();
  });

  it('點目前所在頁的項目（不會換路由）也關閉', async () => {
    const { w } = await mountAtWidth(390);
    await w.find('[data-testid="menu-toggle"]').trigger('click');
    await w.find('[data-testid="home-menu"]').trigger('click');
    await flushPromises();
    expect(drawerOpen()).toBe(false);
    w.unmount();
  });

  it('點遮罩關閉', async () => {
    const { w } = await mountAtWidth(390);
    await w.find('[data-testid="menu-toggle"]').trigger('click');
    backdrop()!.click();
    await flushPromises();
    expect(drawerOpen()).toBe(false);
    w.unmount();
  });

  it('按 Esc 關閉', async () => {
    const { w } = await mountAtWidth(820);
    await w.find('[data-testid="menu-toggle"]').trigger('click');
    expect(drawerOpen()).toBe(true);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    await flushPromises();
    expect(drawerOpen()).toBe(false);
    w.unmount();
  });

  it('無障礙標籤隨語系：英文版也有', async () => {
    const { w } = await mountAtWidth(390, 'en-US');
    expect(w.find('[data-testid="menu-toggle"]').attributes('aria-label')).toBe(enUS.menu.toggle);
    w.unmount();
  });

  it.each([[820], [1366]])('%ipx：路由 meta collapseDrawer 時選單預設收起、關掉滑動開啟、有 ☰ 鈕；離開後恢復原行為', async (width) => {
    const { w, router } = await mountAtWidth(width, 'zh-TW', '/designer');
    expect(drawerOpen()).toBe(false);
    expect(w.find('[data-testid="menu-toggle"]').exists()).toBe(true);
    const drawer = w.findComponent(quasar.QDrawer);
    expect(drawer.props('modelValue')).toBe(false);
    expect(drawer.props('noSwipeOpen')).toBe(true);
    expect(drawer.props('showIfAbove')).toBe(false);
    await router.push('/');
    await flushPromises();
    expect(drawer.props('noSwipeOpen')).toBe(false);
    if (width >= 1024) {
      expect(drawer.props('modelValue')).toBe(true);
      expect(drawer.props('mini')).toBe(false);
    } else expect(drawerOpen()).toBe(false);
    w.unmount();
  });
});

describe('MainLayout 設計中頂條（#138）', () => {
  const original = window.innerWidth;
  beforeEach(() => { vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} }); });
  afterEach(() => { window.innerWidth = original; document.body.innerHTML = ''; });
  const banner = () => document.querySelector('.q-header [data-testid="designing-banner"]');

  it.each([390, 1366])('%ipx：路由帶 designing 時頁首下方顯示「設計中」，離開就沒有', async (width) => {
    const { w, router } = await mountAtWidth(width);
    expect(banner()).toBeNull();
    await router.push('/designing');
    await flushPromises();
    expect(banner()?.textContent?.trim()).toBe('設計中');
    await router.push('/reports');
    await flushPromises();
    expect(banner()).toBeNull();
    w.unmount();
  });

  it('跟著語言', async () => {
    const { w } = await mountAtWidth(1366, 'en-US', '/designing');
    expect(banner()?.textContent?.trim()).toBe('Designing');
    w.unmount();
  });

  it('四語都有 designer.designingBanner', () => {
    expect([zhTW, enUS, th, vn].map((m) => (m.designer as Record<string, unknown>).designingBanner))
      .toEqual(['設計中', 'Designing', 'กำลังออกแบบ', 'Đang thiết kế']);
  });
});
