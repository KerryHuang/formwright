import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import enUS from 'shared/i18n/en-US/ui.json';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import ListPage from 'src/pages/dynamic/ListPage.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { http } from 'src/services/api/http';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useThemeStore } from 'src/stores/use-theme-store';
import { BUILTIN_LOCALES } from 'src/i18n/locale';
import { setLocaleInfos } from 'src/i18n/locale-settings';
import MainLayout from './MainLayout.vue';

vi.mock('src/services/api/dynamic-api', async (importOriginal) => ({
  dynamicApi: {
    ...(await importOriginal<typeof import('src/services/api/dynamic-api')>()).dynamicApi,
    getModuleSchema: vi.fn(), getViews: vi.fn(), getPagedRecords: vi.fn(),
  },
}));
const api = vi.mocked(dynamicApi);

const USERS = ['admin', 'sales01'].map((userId) => ({ userId, displayName: userId }));
const me = (designerRead: boolean) => ({
  userId: 'admin', displayName: 'admin', isSystemAdmin: false, groups: [],
  designer: { read: designerRead, add: false, edit: false, delete: false },
});
const adminMe = (isSystemAdmin: boolean) => ({ ...me(false), isSystemAdmin });

describe('MainLayout menu', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('同名模組下方顯示積木包名稱小字，不同名的沒有（#141）', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('admin');
    const menu = [
      { key: 'inv-ship', name: { 'zh-TW': '出貨單' }, appName: { 'zh-TW': '進銷存' } },
      { key: 'mes-ship', name: { 'zh-TW': '出貨單' }, appName: { 'zh-TW': 'MES 生產製造' } },
      { key: 'mine', name: { 'zh-TW': '出貨單' } },
      { key: 'inv-item', name: { 'zh-TW': '品項' }, appName: { 'zh-TW': '進銷存' } },
    ];
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(true) : config.url === '/menu' ? menu : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }, { path: '/dynamic/:moduleKey', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    const caption = (key: string) => {
      const c = w.findAll('.q-drawer .q-item').find((i) => i.attributes('href') === `/dynamic/${key}`)!.find('.q-item__label--caption');
      return c.exists() ? c.text() : undefined;
    };
    expect(caption('inv-ship')).toBe('進銷存');
    expect(caption('mes-ship')).toBe('MES 生產製造');
    expect(caption('mine')).toBeUndefined();
    expect(caption('inv-item')).toBeUndefined();
  });

  it('refetches the menu after the session changes user', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('admin');
    const seen: string[] = [];
    http.defaults.adapter = async (config) => {
      const user = useIdentityStore().userId;
      let data: unknown = [];
      if (config.url === '/users') data = USERS;
      else if (config.url === '/me') data = me(true);
      else if (config.url === '/notifications') data = { items: [], unreadCount: 0 };
      else if (config.url === '/policies/effective') data = { values: { 'locale.timeZone': '+08:00' } };
      else if (config.url === '/me/mcp') data = { enabled: false, canUse: false, reason: 'demoSite' };
      else { seen.push(user); data = [{ key: 'm', name: { 'zh-TW': `menu-${user}` } }]; }
      return { data, status: 200, statusText: 'OK', headers: {}, config };
    };
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const queryClient = new QueryClient();
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient }]] },
    });
    await flushPromises();
    expect(seen).toEqual(['admin']);
    expect(w.text()).toContain('menu-admin');

    useIdentityStore().setSession('sales01');
    queryClient.clear();
    await flushPromises();
    expect(seen).toEqual(['admin', 'sales01']);
    expect(w.text()).toContain('menu-sales01');
  });

  it.each([[true], [false]])('demo-data menu follows designer.read (%s)', async (read) => {
    const pinia = createPinia();
    setActivePinia(pinia);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(read) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(w.find('[data-testid="demo-data-menu"]').exists()).toBe(read);
  });

  it.each([[true], [false]])('系統管理員（%s）才在語言選單看到試看項目（i4b 判斷 17）', async (isAdmin) => {
    const pinia = createPinia();
    setActivePinia(pinia);
    setLocaleInfos([...BUILTIN_LOCALES, { code: 'ja', nativeName: '日本語', quasarLang: 'ja', fallbackCode: 'en-US', uiHash: 'J' }]);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? adminMe(isAdmin) : config.url === '/users' ? USERS : [],
      status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    try {
      const w = mount(MainLayout, {
        attachTo: document.body,
        global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
      });
      await flushPromises();
      (document.body.querySelector('[data-testid="locale-open"]') as HTMLElement).click();
      await flushPromises();
      expect(document.body.querySelector('[data-testid="locale-preview-ja"]') !== null).toBe(isAdmin);
      w.unmount();
    } finally {
      setLocaleInfos(BUILTIN_LOCALES);
    }
  });

  it('has a language switcher in the top bar', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(true) : config.url === '/users' ? USERS : [],
      status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(w.find('[data-testid="locale-open"]').exists()).toBe(true);
  });

  it('every menu entry shows an icon, including system links and modules without one', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(true) : config.url === '/users' ? USERS : [{ key: 'm', name: { 'zh-TW': 'no-icon-module' } }],
      status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(w.find('[data-testid="demo-data-menu"] .q-icon').text()).toBe('dataset');
    const moduleItem = w.findAll('.q-item').find((i) => i.text().includes('no-icon-module'));
    expect(moduleItem?.find('.q-icon').text()).toBe('apps');
  });

  it('menu shows reports to every signed-in user, without designer or admin rights', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(false) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(w.find('[data-testid="reports-menu"]').exists()).toBe(true);
    expect(w.find('[data-testid="reports-menu"]').text()).toContain('我的報表');
  });

  it('groups menu items by section, unsectioned under 自訂功能 first, sections sorted by name', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    const item = (key: string, section?: string) => ({ key, name: { 'zh-TW': `item-${key}` }, ...(section ? { section: { 'zh-TW': section } } : {}) });
    http.defaults.adapter = async (config) => {
      const data = config.url === '/me' ? me(false) : config.url === '/users' ? USERS
        : [item('a', 'Zeta'), item('b'), item('c', 'Alpha'), item('d', 'Zeta'), item('e')];
      return { data, status: 200, statusText: 'OK', headers: {}, config };
    };
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    const text = w.find('.q-drawer').text();
    const order = ['自訂功能', 'item-b', 'item-e', 'Alpha', 'item-c', 'Zeta', 'item-a', 'item-d'].map((s) => text.indexOf(s));
    expect(order.every((i) => i >= 0)).toBe(true);
    expect(order).toEqual([...order].sort((x, y) => x - y));
    expect(w.findAll('.q-item__label--header').map((h) => h.text())).toEqual(['自訂功能', 'Alpha', 'Zeta', '報表']);
  });

  it('titles menu sections in the current locale; same zh-TW section from different apps stays one group', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    const master = { 'zh-TW': '主檔', 'en-US': 'Master data', th: 'ข้อมูลหลัก', vi: 'Dữ liệu chủ' };
    http.defaults.adapter = async (config) => {
      const data = config.url === '/me' ? me(false) : config.url === '/users' ? USERS
        : [{ key: 'partner', name: { 'zh-TW': '往來對象' }, section: master }, { key: 'contact', name: { 'zh-TW': '聯絡人' }, section: master },
          { key: 'legacy', name: { 'zh-TW': '舊模組' }, section: { 'zh-TW': '庫存' } }];
      return { data, status: 200, statusText: 'OK', headers: {}, config };
    };
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'en-US', fallbackLocale: 'zh-TW', messages: { 'zh-TW': zhTW, 'en-US': enUS } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    expect(w.findAll('.q-item__label--header').map((h) => h.text())).toEqual(['Master data', '庫存', enUS.menu.reports]);
  });

  describe('首頁入口', () => {
    async function mountAt(path: string) {
      const pinia = createPinia();
      setActivePinia(pinia);
      useIdentityStore().setSession('admin');
      http.defaults.adapter = async (config) => ({
        data: config.url === '/me' ? me(false) : config.url === '/users' ? USERS
          : config.url === '/menu' ? [{ key: 'po', name: { 'zh-TW': '採購單' } }] : [],
        status: 200, statusText: 'OK', headers: {}, config,
      });
      const stub = { template: '<i/>' };
      const router = createRouter({
        history: createMemoryHistory(),
        routes: [
          { path: '/', component: stub }, { path: '/dynamic/:moduleKey', component: stub }, { path: '/dynamic/:moduleKey/new', component: stub },
          { path: '/dynamic/:moduleKey/:id(\\d+)', component: stub }, { path: '/dynamic/:moduleKey/:id(\\d+)/edit', component: stub },
          { path: '/reports', component: stub }, { path: '/reports/:id(\\d+)', component: stub },
        ],
      });
      await router.push(path);
      const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
      const w = mount(MainLayout, {
        global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
      });
      await flushPromises();
      return { w, router };
    }

    it('側邊選單最上方是首頁，產品名也連回首頁', async () => {
      const { w } = await mountAt('/');
      const first = w.find('.q-drawer .q-item');
      expect(first.attributes('data-testid')).toBe('home-menu');
      expect(first.text()).toContain(zhTW.menu.home);
      expect(first.attributes('href')).toBe('/');
      expect(w.find('[data-testid="brand"]').attributes('href')).toBe('/');
    });

    it('只有在首頁時首頁項目是作用中，進模組後不是', async () => {
      const { w, router } = await mountAt('/');
      expect(w.find('[data-testid="home-menu"]').classes()).toContain('q-router-link--active');
      await router.push('/reports');
      await flushPromises();
      expect(w.find('[data-testid="home-menu"]').classes()).not.toContain('q-router-link--active');
    });

    it.each(['/dynamic/po', '/dynamic/po/795', '/dynamic/po/new', '/dynamic/po/795/edit'])('在 %s 時側欄的該模組項目是作用中', async (path) => {
      const { w } = await mountAt(path);
      const item = w.findAll('.q-drawer .q-item').find((i) => i.attributes('href') === '/dynamic/po')!;
      expect(item.classes()).toContain('q-router-link--active');
      expect(w.find('[data-testid="home-menu"]').classes()).not.toContain('q-router-link--active');
    });

    it('看單張報表時「我的報表」是作用中', async () => {
      const { w } = await mountAt('/reports/5');
      expect(w.find('[data-testid="reports-menu"]').classes()).toContain('q-router-link--active');
    });
  });

  it('refetches views and re-picks the default view after the session changes user', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('admin');
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(true) : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const text = (label: string) => ({ 'zh-TW': label });
    api.getModuleSchema.mockResolvedValue({
      key: 'm', programCode: 'DYN_M', name: text('模組'), titleFieldKey: 'f_1', version: 1, rules: [], permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
      blocks: [{ id: 1, label: text('區'), collapsed: false, columns: 2, fields: ['標題', '甲'].map((l, i) => ({
        id: i + 1, key: `f_${i + 1}`, type: 'text' as const, label: text(l), options: [],
        config: { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true },
      })) }],
    });
    api.getPagedRecords.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
    const userView = (name: string) => ({
      id: 1, name: text(name), shared: false, isOwner: true, columns: [2], sort: [], isDefault: true, staleFieldIds: [],
    });
    api.getViews.mockImplementation(async () => [userView(`view-${useIdentityStore().userId}`)]);
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/dynamic/:moduleKey', component: ListPage }] });
    await router.push('/dynamic/m');
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const queryClient = new QueryClient();
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient }]] },
    });
    await flushPromises();
    expect(w.text()).toContain('view-admin');

    useIdentityStore().setSession('sales01');
    queryClient.clear();
    await flushPromises();
    expect(api.getViews).toHaveBeenCalledTimes(2);
    expect(w.text()).toContain('view-sales01');
    expect(w.text()).not.toContain('view-admin');
  });

  it('users menu follows isSystemAdmin and disappears when me is refetched without it', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    let isAdmin = true;
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? adminMe(isAdmin) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const queryClient = new QueryClient();
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient }]] },
    });
    await flushPromises();
    expect(w.find('[data-testid="users-menu"]').exists()).toBe(true);
    expect(w.find('[data-testid="designer-menu"]').exists()).toBe(false);
    expect(w.text()).toContain(zhTW.menu.system);
    isAdmin = false;
    await queryClient.invalidateQueries({ queryKey: ['me'] });
    await flushPromises();
    expect(w.find('[data-testid="users-menu"]').exists()).toBe(false);
    expect(w.text()).not.toContain(zhTW.menu.system);
  });

  it('identity.users follows /users after invalidating ["users"]', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    let list = USERS;
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(false) : config.url === '/users' ? list : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const queryClient = new QueryClient();
    mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient }]] },
    });
    await flushPromises();
    expect(useIdentityStore().users.map((u) => u.userId)).toEqual(['admin', 'sales01']);
    list = [...USERS, { userId: 'new01', displayName: 'new01' }];
    await queryClient.invalidateQueries({ queryKey: ['users'] });
    await flushPromises();
    expect(useIdentityStore().users.map((u) => u.userId)).toEqual(['admin', 'sales01', 'new01']);
  });

  it('MainLayout hides the designer menu without designer read', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    let designerRead = false;
    http.defaults.adapter = async (config) => {
      const data = config.url === '/me' ? me(designerRead) : config.url === '/users' ? USERS : [];
      return { data, status: 200, statusText: 'OK', headers: {}, config };
    };
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const mountIt = async () => {
      const w = mount(MainLayout, {
        global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
      });
      await flushPromises();
      return w;
    };
    const hidden = await mountIt();
    expect(hidden.text()).not.toContain(zhTW.menu.dynamicModules);
    expect(hidden.text()).not.toContain(zhTW.menu.system);
    designerRead = true;
    const shown = await mountIt();
    expect(shown.text()).toContain(zhTW.menu.dynamicModules);
    expect(shown.text()).toContain(zhTW.menu.system);
    expect(shown.find('.q-toolbar__title').text()).toBe('Formwright');
  });

  it('頁首有客戶 Logo 時換成 Logo 與公司名稱，沒有就維持表匠（階段 5 設計 §11.2）', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('admin');
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(false) : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    const link = () => w.find('[data-testid="brand"]');
    const theme = useThemeStore();
    theme.applyAnonymous({ mode: 'light', style: 'airy', siteName: '示範科技', brand: { hasLogoLight: false, hasLogoDark: true, primaryColor: '#0E7C66', version: 'v0' } });
    await flushPromises();
    expect(link().text()).toBe('Formwright');
    expect(link().attributes('aria-label')).toBe('Formwright');

    theme.applyAnonymous({ mode: 'light', style: 'airy', siteName: '示範科技', brand: { hasLogoLight: true, hasLogoDark: false, version: 'v1' } });
    await flushPromises();
    expect(link().text()).toBe('示範科技');
    expect(link().attributes('aria-label')).toBe('示範科技');
    expect(link().find('img').attributes('src')).toBe('/api/v3/dynamic/brand/logo?variant=light&v=v1');
    expect(link().find('svg').exists()).toBe(false);

    // 沒填公司名稱：提示與報讀用「公司 Logo」，不唸成平台名稱
    theme.applyAnonymous({ mode: 'light', style: 'airy', brand: { hasLogoLight: true, hasLogoDark: false, version: 'v1' } });
    await flushPromises();
    expect(link().attributes('aria-label')).toBe(zhTW.auth.companyLogo);
    expect(link().attributes('title')).toBe(zhTW.auth.companyLogo);

    // 深色頁首：深色圖壞了先退回淺色圖加底板，淺色圖也壞了才退回表匠（S3）
    theme.applyAnonymous({ mode: 'dark', style: 'airy', siteName: '示範科技', brand: { hasLogoLight: true, hasLogoDark: true, version: 'v2' } });
    theme.topbarDark = true;
    await flushPromises();
    const src = () => link().find('img').attributes('src');
    expect(src()).toContain('variant=dark');
    await link().find('img').trigger('error');
    expect(src()).toContain('variant=light');
    expect(link().find('img').classes()).toContain('company-logo-plate');
    await link().find('img').trigger('error');
    expect(link().text()).toBe('Formwright');
    expect(link().attributes('aria-label')).toBe('Formwright');
    expect(link().find('svg').exists()).toBe(true);
  });

  describe('account area', () => {
    const logoutSetup = async (meExtra: Record<string, unknown> = {}) => {
      const pinia = createPinia();
      setActivePinia(pinia);
      useIdentityStore().setSession('admin');
      const calls: string[] = [];
      http.defaults.adapter = async (config) => {
        calls.push(`${config.method} ${config.url}`);
        const data = config.url === '/me' ? { ...me(false), displayName: '管理員小明', ...meExtra } : config.url === '/users' ? USERS : [];
        return { data, status: 200, statusText: 'OK', headers: {}, config };
      };
      const router = createRouter({
        history: createMemoryHistory(),
        routes: [{ path: '/', component: { template: '<i/>' } }, { path: '/login', component: { template: '<i/>' } }, { path: '/change-password', component: { template: '<i/>' } }, { path: '/account/security', component: { template: '<i/>' } }],
      });
      await router.push('/');
      const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
      const queryClient = new QueryClient();
      const w = mount(MainLayout, {
        attachTo: document.body,
        global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient }]] },
      });
      await flushPromises();
      return { w, router, queryClient, calls };
    };

    it('has no identity select; shows the user name, account security and logout', async () => {
      const { w } = await logoutSetup();
      expect(w.find('[data-testid="identity-select"]').exists()).toBe(false);
      expect(w.find('[data-testid="current-user"]').text()).toContain('管理員小明');
      expect(w.find('[data-testid="account-security-link"]').exists()).toBe(true);
      expect(w.find('[data-testid="logout"]').exists()).toBe(true);
      w.unmount();
    });

    it('hides the account security link for demo accounts', async () => {
      const { w } = await logoutSetup({ isDemoAccount: true });
      expect(w.find('[data-testid="logout"]').exists()).toBe(true);
      expect(w.find('[data-testid="account-security-link"]').exists()).toBe(false);
      w.unmount();
    });

    it('account security link (replaces change-password) goes to /account/security', async () => {
      const { w, router } = await logoutSetup();
      await w.find('[data-testid="account-security-link"]').trigger('click');
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/account/security');
      w.unmount();
    });

    it('logout calls the API, clears cache and store, and goes to /login', async () => {
      const { w, router, queryClient, calls } = await logoutSetup();
      queryClient.setQueryData(['stale'], 1);
      await w.find('[data-testid="logout"]').trigger('click');
      await flushPromises();
      expect(calls).toContain('post /auth/logout');
      expect(queryClient.getQueryData(['stale'])).toBeUndefined();
      expect(useIdentityStore().userId).toBe('');
      expect(router.currentRoute.value.path).toBe('/login');
      w.unmount();
    });

    it('logout failure keeps the session, the cache and the page, and shows an error', async () => {
      const { w, router, queryClient } = await logoutSetup();
      const ok = http.defaults.adapter as (c: never) => Promise<unknown>;
      http.defaults.adapter = (async (config: { url?: string }) => {
        if (config.url === '/auth/logout') return Promise.reject({ config, message: 'Network Error' });
        return ok(config as never);
      }) as never;
      queryClient.setQueryData(['stale'], 1);
      await w.find('[data-testid="logout"]').trigger('click');
      await flushPromises();
      expect(useIdentityStore().userId).toBe('admin');
      expect(queryClient.getQueryData(['stale'])).toBe(1);
      expect(router.currentRoute.value.path).toBe('/');
      expect(w.find('[data-testid="logout-error"]').text()).toContain(zhTW.auth.logoutFailed);
      w.unmount();
    });
  });
  describe('外觀', () => {
    it.each([[true], [false]])('外觀預設選單只有系統管理員看得到（%s）', async (isAdmin) => {
      const pinia = createPinia();
      setActivePinia(pinia);
      http.defaults.adapter = async (config) => ({
        data: config.url === '/me' ? adminMe(isAdmin) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
      });
      const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
      const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
      const w = mount(MainLayout, {
        global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
      });
      await flushPromises();
      expect(w.find('[data-testid="appearance-menu"]').exists()).toBe(isAdmin);
      if (isAdmin) expect(w.find('[data-testid="appearance-menu"]').text()).toContain('外觀預設');
    });

    function mountLayout() {
      const pinia = createPinia();
      setActivePinia(pinia);
      http.defaults.adapter = async (config) => ({
        data: config.url === '/me' ? me(false) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
      });
      const router = createRouter({
        history: createMemoryHistory(),
        routes: [{ path: '/', component: { template: '<i/>' } }, { path: '/system/users', component: { template: '<i/>' } }],
      });
      const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
      return mount(MainLayout, {
        attachTo: document.body,
        global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
      });
    }

    it('右上角有外觀入口，點了開啟對話框', async () => {
      const w = mountLayout();
      await flushPromises();
      expect(w.find('[data-testid="theme-open"]').text()).toContain('外觀');
      expect(document.body.querySelector('[data-testid="theme-close"]')).toBeNull();
      await w.find('[data-testid="theme-open"]').trigger('click');
      await flushPromises();
      expect(document.body.querySelector('[data-testid="theme-close"]')).not.toBeNull();
      w.unmount();
      document.body.innerHTML = '';
    });

    it('只有 enterprise 顯示麵包屑', async () => {
      const w = mountLayout();
      await w.vm.$router.push('/system/users');
      await flushPromises();
      useThemeStore().applyAnonymous({ mode: 'light', style: 'workbench' });
      await flushPromises();
      expect(w.find('[data-testid="breadcrumb"]').exists()).toBe(false);
      useThemeStore().applyAnonymous({ mode: 'light', style: 'enterprise' });
      await flushPromises();
      expect(w.find('[data-testid="breadcrumb"]').text()).toContain('系統管理');
      expect(w.find('[data-testid="breadcrumb"]').text()).toContain('使用者');
      expect(w.find('[data-testid="breadcrumb"] a').exists()).toBe(false);
      w.unmount();
      document.body.innerHTML = '';
    });

    it('邊欄寬度跟著風格變', async () => {
      const w = mountLayout();
      await flushPromises();
      const width = () => (w.find('.q-drawer').element as HTMLElement).style.getPropertyValue('--q-drawer-width');
      expect(width()).toBe('196px');
      useThemeStore().applyAnonymous({ mode: 'light', style: 'industrial' });
      await flushPromises();
      expect(width()).toBe('186px');
      w.unmount();
      document.body.innerHTML = '';
    });
  });

  it('menu has the approvals entry right after My tasks', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(false) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    const item = w.get('[data-testid="approvals-menu"]');
    expect(item.text()).toContain('簽核');
    expect(item.attributes('href')).toBe('/approvals');
    expect(w.get('[data-testid="my-tasks-menu"]').element.nextElementSibling).toBe(item.element);
    w.unmount();
  });

  it('MainLayout menu says Tasks and sits right after Home', async () => {
    const pinia = createPinia();
    setActivePinia(pinia);
    http.defaults.adapter = async (config) => ({
      data: config.url === '/me' ? me(false) : config.url === '/users' ? USERS : [], status: 200, statusText: 'OK', headers: {}, config,
    });
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    const item = w.get('[data-testid="my-tasks-menu"]');
    expect(item.text()).toContain('任務');
    expect(item.text()).not.toContain('我的任務');
    expect(item.attributes('href')).toBe('/tasks');
    expect(w.get('[data-testid="home-menu"]').element.nextElementSibling).toBe(item.element);
    w.unmount();
  });
});

describe('AI access entry', () => {
  beforeEach(() => {
    setActivePinia(createPinia());
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  const mountWith = async (info: Record<string, unknown>, tokens: unknown[] = []) => {
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('admin');
    const calls: string[] = [];
    http.defaults.adapter = async (config) => {
      calls.push(String(config.url));
      const data = config.url === '/me' ? me(false) : config.url === '/users' ? USERS : config.url === '/me/mcp' ? info : config.url === '/me/mcp/tokens' ? tokens : [];
      return { data, status: 200, statusText: 'OK', headers: {}, config };
    };
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(MainLayout, {
      global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar }], pinia, router, i18n, [VueQueryPlugin, { queryClient: new QueryClient() }]] },
    });
    await flushPromises();
    return { w, calls };
  };
  const link = (w: ReturnType<typeof mount>) => w.find('[data-testid="ai-tokens-link"]');

  it('shows next to account security when the user can use MCP, and goes to /account/ai-tokens', async () => {
    const { w } = await mountWith({ enabled: true, canUse: true });
    expect(link(w).exists()).toBe(true);
    expect(link(w).attributes('href')).toBe('/account/ai-tokens');
    w.unmount();
  });

  it('is hidden when MCP is off and the user has no tokens (and then asks for the token list)', async () => {
    const { w, calls } = await mountWith({ enabled: false, canUse: false, reason: 'disabled' });
    expect(link(w).exists()).toBe(false);
    expect(calls).toContain('/me/mcp/tokens');
    w.unmount();
  });

  it.each(['disabled', 'notAllowed', 'policyInvalid'])('stays reachable with reason %s when the user already has tokens', async (reason) => {
    const { w } = await mountWith({ enabled: false, canUse: false, reason }, [{ id: 1 }]);
    expect(link(w).exists()).toBe(true);
    w.unmount();
  });

  it.each(['demoSite', 'accountBlocked'])('shows on the demo site (reason %s) so the state can be explained', async (reason) => {
    const { w, calls } = await mountWith({ enabled: true, canUse: false, reason });
    expect(link(w).exists()).toBe(true);
    expect(calls).not.toContain('/me/mcp/tokens');
    w.unmount();
  });
});
