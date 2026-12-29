import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createPinia } from 'pinia';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { TEST_LIMITS } from 'src/stores/test-limits';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ModuleListPage from './ModuleListPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getModules: vi.fn(), createModule: vi.fn(), entities: vi.fn(), getMe: vi.fn(), importTemplate: vi.fn(), getTemplates: vi.fn(), deactivateModule: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

let router: ReturnType<typeof createRouter>;

async function mountPage(modules: unknown[] = [], add = true, edit = true) {
  api.getMe.mockResolvedValue({ designer: { read: true, add, edit, delete: true } } as never);
  api.getTemplates.mockResolvedValue([]);
  api.getModules.mockResolvedValue(modules as never);
  api.entities.mockResolvedValue([{ key: 'test.entity', name: { 'zh-TW': '測試實體' } }]);
  api.createModule.mockResolvedValue({} as never);
  router = createRouter({
    history: createMemoryHistory(),
    routes: [{ path: '/', component: ModuleListPage }, { path: '/system/dynamic-modules/:k', component: { render: () => null } }],
  });
  await router.push('/');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(ModuleListPage))) };
  const pinia = createPinia();
  useIdentityStore(pinia).setSession('amy');
  // 分區上限由 GET /me 提供；刻意用不是 100 的值，證明畫面沒有寫死
  useIdentityStore(pinia).setNameLimits({ ...TEST_LIMITS, moduleSection: 12 });
  const w = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router, i18n, pinia,
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
    },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.body.querySelector(`[data-testid="${id}"]`);
const button = (text: string) => [...document.body.querySelectorAll('button')].find((b) => b.textContent?.includes(text) && !b.dataset.testid?.includes('template'))!;

async function fillExtension(w: Awaited<ReturnType<typeof mountPage>>) {
  (q('new-module') as HTMLElement).click();
  await flushPromises();
  const key = document.body.querySelector('.q-dialog input:not([type=file])') as HTMLInputElement;
  key.value = 'entity-ext';
  key.dispatchEvent(new Event('input'));
  await w.findComponent({ name: 'I18nTextInput' }).vm.$emit('update:modelValue', { 'zh-TW': '實體擴充' });
  await w.findAllComponents({ name: 'QOptionGroup' })[0]!.vm.$emit('update:modelValue', 'extension');
  await flushPromises();
}

describe('ModuleListPage create dialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('an empty table says so in the UI language, not in Quasar\'s English default', async () => {
    const w = await mountPage([]);
    expect(w.text()).toContain(zhTW.designer.noModules);
    expect(w.text()).not.toContain('No data available');
    w.unmount();
  });

  async function createNamed(w: Awaited<ReturnType<typeof mountPage>>, name: string) {
    (q('new-module') as HTMLElement).click();
    await flushPromises();
    const key = document.body.querySelector('.q-dialog input:not([type=file])') as HTMLInputElement;
    key.value = 'mine';
    key.dispatchEvent(new Event('input'));
    await w.findComponent({ name: 'I18nTextInput' }).vm.$emit('update:modelValue', { 'zh-TW': name });
    await flushPromises();
    button('建立').click();
    await flushPromises();
  }
  const existing = (p: Record<string, unknown>) => ({ id: 1, key: 'inv-ship', programCode: 'P', name: { 'zh-TW': '出貨單' }, status: 'Active', version: 1, ...p });

  it.each([['Active'], ['Inactive'], ['Closed']])('和 %s 的模組同名：照樣建立，並提示選單會加積木包名稱（#141）', async (status) => {
    const w = await mountPage([existing({ status })]);
    const notify = vi.spyOn(w.vm.$q, 'notify');
    await createNamed(w, '出貨單');
    expect(api.createModule).toHaveBeenCalledTimes(1);
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({
      type: 'warning', message: zhTW.designer.duplicateName.replace('{name}', '出貨單'),
      attrs: { 'data-testid': 'module-name-duplicate-hint' },
    }));
    w.unmount();
  });

  it.each([
    ['不同名', { name: { 'zh-TW': '進貨單' } }],
    ['明細模組', { detailOf: 'po' }],
    ['草稿', { status: 'Draft' }],
  ])('%s不提示', async (_label, patch) => {
    const w = await mountPage([existing(patch)]);
    const notify = vi.spyOn(w.vm.$q, 'notify');
    await createNamed(w, '出貨單');
    expect(api.createModule).toHaveBeenCalledTimes(1);
    expect(notify).not.toHaveBeenCalledWith(expect.objectContaining({ type: 'warning' }));
    w.unmount();
  });

  it('create dialog with extension kind requires host entity', async () => {
    const w = await mountPage();
    await fillExtension(w);
    expect(q('host-entity')).not.toBeNull();
    button('建立').click();
    await flushPromises();
    expect(api.createModule).not.toHaveBeenCalled();
    expect(q('host-entity')!.textContent).toContain('請選擇既有實體');
    w.unmount();
  });

  it('submits kind and hostEntityKey', async () => {
    const w = await mountPage();
    await fillExtension(w);
    await w.findAllComponents({ name: 'QSelect' }).find((c) => (c.vm.$el as HTMLElement).closest('[data-testid="host-entity"]'))!
      .vm.$emit('update:modelValue', 'test.entity');
    await flushPromises();
    button('建立').click();
    await flushPromises();
    expect(api.createModule).toHaveBeenCalledWith(expect.objectContaining({ key: 'entity-ext', kind: 'extension', hostEntityKey: 'test.entity' }));
    w.unmount();
  });

  it('standalone sends kind without hostEntityKey', async () => {
    const w = await mountPage();
    (q('new-module') as HTMLElement).click();
    await flushPromises();
    expect(q('host-entity')).toBeNull();
    const key = document.body.querySelector('.q-dialog input:not([type=file])') as HTMLInputElement;
    key.value = 'plain-mod';
    key.dispatchEvent(new Event('input'));
    await w.findComponent({ name: 'I18nTextInput' }).vm.$emit('update:modelValue', { 'zh-TW': '一般' });
    await flushPromises();
    button('建立').click();
    await flushPromises();
    const body = api.createModule.mock.calls[0]![0];
    expect(body.kind).toBe('standalone');
    expect(body).not.toHaveProperty('hostEntityKey');
    w.unmount();
  });

  it('sends section when creating a module; empty input sends no section', async () => {
    const fill = async (w: Awaited<ReturnType<typeof mountPage>>, key: string, section: string) => {
      (q('new-module') as HTMLElement).click();
      await flushPromises();
      const input = document.body.querySelector('.q-dialog input:not([type=file])') as HTMLInputElement;
      input.value = key;
      input.dispatchEvent(new Event('input'));
      await w.findComponent({ name: 'I18nTextInput' }).vm.$emit('update:modelValue', { 'zh-TW': '名' });
      const sec = document.body.querySelector('[data-testid="module-section"] [data-testid="i18n-zh-TW"] input') as HTMLInputElement;
      expect(sec.getAttribute('maxlength')).toBe('12');
      sec.value = section;
      sec.dispatchEvent(new Event('input'));
      await flushPromises();
      button('建立').click();
      await flushPromises();
    };
    const w = await mountPage();
    await fill(w, 'with-sec', '  銷售  ');
    expect(api.createModule.mock.calls[0]![0].section).toEqual({ 'zh-TW': '銷售' });
    w.unmount();
    document.body.innerHTML = '';
    const w2 = await mountPage();
    await fill(w2, 'no-sec', '   ');
    expect(api.createModule.mock.calls[1]![0].section).toBeUndefined();
    w2.unmount();
  });

  it('switching back to standalone after picking a host drops hostEntityKey', async () => {
    const w = await mountPage();
    await fillExtension(w);
    await w.findAllComponents({ name: 'QSelect' }).find((c) => (c.vm.$el as HTMLElement).closest('[data-testid="host-entity"]'))!
      .vm.$emit('update:modelValue', 'test.entity');
    await w.findAllComponents({ name: 'QOptionGroup' })[0]!.vm.$emit('update:modelValue', 'standalone');
    await flushPromises();
    button('建立').click();
    await flushPromises();
    const body = api.createModule.mock.calls[0]![0];
    expect(body.kind).toBe('standalone');
    expect(body).not.toHaveProperty('hostEntityKey');
    w.unmount();
  });
});

describe('ModuleListPage 顯示代碼（ux1 #140）', () => {
  const modules = [{ id: 1, key: 'purchase-order', programCode: 'DYN00042', name: { 'zh-TW': '採購單' }, status: 'Active', version: 1 }];
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    localStorage.clear();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  const headers = () => [...document.body.querySelectorAll('th')].map((h) => h.textContent!.trim());

  it('預設關：沒有代碼欄與程式代碼欄；打開後都顯示並記住', async () => {
    const w = await mountPage(modules);
    expect(headers()).not.toContain(zhTW.designer.key);
    expect(headers()).not.toContain(zhTW.designer.programCode);
    expect(document.body.textContent).not.toContain('purchase-order');
    expect(document.body.textContent).not.toContain('DYN00042');
    (q('show-codes') as HTMLElement).click();
    await flushPromises();
    expect(headers()).toEqual(expect.arrayContaining([zhTW.designer.key, zhTW.designer.programCode]));
    expect(document.body.textContent).toContain('purchase-order');
    expect(document.body.textContent).toContain('DYN00042');
    expect(localStorage.getItem('formwright:designer-show-codes:amy')).toBe('true');
    w.unmount();
  });

  it('代碼與程式代碼用等寬字（.code），表格與手機卡片都是（#138）', async () => {
    localStorage.setItem('formwright:designer-show-codes:amy', 'true');
    const w = await mountPage(modules);
    const classOf = (text: string) => [...document.body.querySelectorAll('td, .q-item__label')]
      .filter((e) => e.textContent!.trim() === text).map((e) => e.classList.contains('code'));
    for (const text of ['purchase-order', 'DYN00042']) expect(classOf(text), text).toEqual([true]);
    expect(classOf('採購單')).toEqual([false]);
    window.innerWidth = 390;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 150));
    await flushPromises();
    for (const text of ['purchase-order', 'DYN00042']) expect(classOf(text), text).toEqual([true]);
    window.innerWidth = 1366;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 150));
    w.unmount();
  });

  it('另一頁打開過（同一個儲存值）進清單就是開的', async () => {
    localStorage.setItem('formwright:designer-show-codes:amy', 'true');
    const w = await mountPage(modules);
    expect(headers()).toContain(zhTW.designer.programCode);
    w.unmount();
  });
});

describe('ModuleListPage 同名模組加積木包名稱（ux1 #140）', () => {
  const base = { programCode: 'P', status: 'Active', version: 1 };
  const app = (zh: string) => ({ 'zh-TW': zh });
  const modules = [
    { ...base, id: 1, key: 'sales-order', name: { 'zh-TW': '訂單' }, appName: app('銷售') },
    { ...base, id: 2, key: 'inv-order', name: { 'zh-TW': '訂單' }, appName: app('進銷存') },
    { ...base, id: 3, key: 'my-order', name: { 'zh-TW': '訂單' } },
    { ...base, id: 4, key: 'mes-wo', name: { 'zh-TW': '工單' }, appName: app('生產') },
  ];
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    localStorage.clear();
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => {
    window.innerWidth = 1024;
    window.dispatchEvent(new Event('resize'));
  });
  const hint = (k: string) => q(`app-name-${k}`)?.textContent?.trim();
  const expectHints = () => {
    expect(hint('sales-order')).toBe('銷售');
    expect(hint('inv-order')).toBe('進銷存');
    expect(hint('my-order')).toBeUndefined();
    expect(hint('mes-wo')).toBeUndefined();
  };

  it('表格：同名的各自顯示積木包名稱；不重名、不屬於積木包的不顯示', async () => {
    const w = await mountPage(modules);
    expectHints();
    w.unmount();
  });

  it('手機卡片同一套規則', async () => {
    window.innerWidth = 390;
    window.dispatchEvent(new Event('resize'));
    quasar.Screen.setDebounce(0);
    const w = await mountPage(modules);
    expect(q('module-card-sales-order')).not.toBeNull();
    expectHints();
    w.unmount();
  });
});

describe('ModuleListPage detail marker', () => {
  it('detail module shows detailOf marker', async () => {
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    const base = { programCode: 'P', status: 'Active', version: 1 };
    const w = await mountPage([
      { ...base, id: 1, key: 'order', name: { 'zh-TW': '訂單' } },
      { ...base, id: 2, key: 'order-line', name: { 'zh-TW': '訂單明細' }, detailOf: 'order' },
    ]);
    const text = (k: string) => document.body.querySelector(`[data-testid="detail-of-${k}"]`)?.textContent;
    expect(text('order-line')).toBe('明細：訂單');
    expect(text('order')).toBeUndefined();
    w.unmount();
  });
});

describe('ModuleListPage templates', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  const pickFile = async (text: string) => {
    const input = q('import-template-input') as HTMLInputElement;
    const file = new File([text], 't.json', { type: 'application/json' });
    Object.defineProperty(input, 'files', { value: [file], configurable: true });
    input.dispatchEvent(new Event('change'));
    await flushPromises();
  };

  it('hides both template buttons without designer Add', async () => {
    const w = await mountPage([], false);
    expect(q('from-template')).toBeNull();
    expect(q('import-template')).toBeNull();
    w.unmount();
  });

  it('designer Add without Edit shows import only: from-template replays edit commands and would get 403', async () => {
    const w = await mountPage([], true, false);
    expect(q('import-template')).not.toBeNull();
    expect(q('from-template')).toBeNull();
    w.unmount();
  });

  it('shows them with designer Add and Edit, and from-template opens the dialog', async () => {
    const w = await mountPage();
    expect(q('import-template')).not.toBeNull();
    (q('from-template') as HTMLElement).click();
    await flushPromises();
    expect(api.getTemplates).toHaveBeenCalled();
    expect(document.body.textContent).toContain(zhTW.designer.template.choose);
    w.unmount();
  });

  it('imports the chosen file text and notifies the template name', async () => {
    const w = await mountPage();
    api.importTemplate.mockResolvedValue({ key: 'k', name: { 'zh-TW': '我的範本' }, source: 'imported', modules: [] });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await pickFile('{"key":"k"}');
    expect(api.importTemplate).toHaveBeenCalledWith('{"key":"k"}');
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'positive', message: '已匯入範本：我的範本' }));
    w.unmount();
  });

  // #592 驗收 4
  it('超過上限的範本不讀不送，直接說明上限', async () => {
    const w = await mountPage();
    useIdentityStore(w.vm.$.appContext.config.globalProperties.$pinia).setNameLimits({ ...TEST_LIMITS, templateBytes: 1024 });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await pickFile('x'.repeat(1025));
    expect(api.importTemplate).not.toHaveBeenCalled();
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'negative', message: '「t.json」超過大小上限（1 KB）' }));
    w.unmount();
  });

  it('lists the template validation messages on 400', async () => {
    const w = await mountPage();
    api.importTemplate.mockRejectedValue({ status: 400, errors: { template: ['缺少 key', '模組重複'] } });
    await pickFile('{}');
    const box = q('import-errors')!;
    expect(box.textContent).toContain('缺少 key');
    expect(box.textContent).toContain('模組重複');
    w.unmount();
  });
});

describe('ModuleListPage row click', () => {
  const base = { programCode: 'P', status: 'Active', version: 1 };
  it('the row is clickable and opens the designer; the action cell does not', async () => {
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    document.body.innerHTML = '';
    api.deactivateModule.mockResolvedValue({} as never);
    const w = await mountPage([{ ...base, id: 1, key: 'order', name: { 'zh-TW': '訂單' } }]);
    const tr = document.body.querySelector('tbody tr') as HTMLElement;
    expect(tr.classList.contains('row-clickable')).toBe(true);
    (tr.querySelector('td:last-child button:last-child') as HTMLElement).click();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/');
    (tr.querySelector('td') as HTMLElement).click();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/system/dynamic-modules/order');
    w.unmount();
  });
});

describe('ModuleListPage on a phone', () => {
  const base = { programCode: 'P', status: 'Active', version: 1 };
  const modules = [
    { ...base, id: 1, key: 'order', name: { 'zh-TW': '訂單' } },
    { ...base, id: 2, key: 'order-line', name: { 'zh-TW': '訂單明細' }, detailOf: 'order' },
  ];
  const resize = async (width: number) => {
    window.innerWidth = width;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 150));
    await flushPromises();
  };
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => resize(1366));

  it('renders cards with the detail badge and labelled values; wide screens keep the table', async () => {
    localStorage.setItem('formwright:designer-show-codes:amy', 'true');
    const w = await mountPage(modules);
    await resize(390);
    expect(document.body.querySelector('table')).toBeNull();
    const card = q('module-card-order-line')!;
    expect(card.textContent).toContain('訂單明細');
    expect(q('detail-of-order-line')!.textContent).toBe('明細：訂單');
    expect(card.textContent).toContain(zhTW.designer.key);
    expect(card.textContent).toContain('order-line');
    expect(card.textContent).toContain(zhTW.designer.moduleStatus.Active);
    await resize(820);
    expect(document.body.querySelector('table')).not.toBeNull();
    expect(q('module-card-order')).toBeNull();
    w.unmount();
  });

  it('the card opens the designer by click or keyboard; the row menu does not and offers activate / deactivate', async () => {
    api.deactivateModule.mockResolvedValue({} as never);
    const w = await mountPage(modules);
    await resize(390);
    expect(q('module-card-order')!.getAttribute('tabindex')).toBe('0');
    (q('module-more-order') as HTMLElement).click();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/');
    expect(document.body.querySelector('.q-menu')!.textContent).toContain(zhTW.designer.activate);
    const off = [...document.body.querySelectorAll('.q-menu .q-item')].find((i) => i.textContent!.includes(zhTW.designer.deactivate)) as HTMLElement;
    off.click();
    await flushPromises();
    expect(api.deactivateModule).toHaveBeenCalledWith('order');
    expect(router.currentRoute.value.path).toBe('/');
    q('module-card-order')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter', bubbles: true }));
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/system/dynamic-modules/order');
    w.unmount();
  });
});

