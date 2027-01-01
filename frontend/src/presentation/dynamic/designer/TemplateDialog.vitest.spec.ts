import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { dynamicApi, type TemplateSummary } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import TemplateDialog from './TemplateDialog.vue';

const notified = vi.hoisted(() => vi.fn());
vi.mock('quasar', async (orig) => {
  const actual = await orig<typeof import('quasar')>();
  return {
    ...actual,
    useQuasar: () => {
      const q = actual.useQuasar();
      return Object.create(q, { notify: { value: (o: unknown) => { notified(o); return (q.notify as (o: unknown) => unknown)(o); } } });
    },
  };
});

vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getTemplates: vi.fn(), instantiateTemplate: vi.fn(), getMe: vi.fn(), getModules: vi.fn() } }));
const api = vi.mocked(dynamicApi);

const f = (code: string, extra: object = {}) => ({ code, label: { 'zh-TW': code }, type: 'text', locked: false, dependsOn: [], ...extra });
const templates: TemplateSummary[] = [{
  key: 'sales', name: { 'zh-TW': '銷售' }, description: { 'zh-TW': '訂單與明細' }, source: 'builtIn',
  modules: [
    { code: 'order', key: 'order', name: { 'zh-TW': '訂單' }, fields: [
      f('no', { locked: true }), f('subtotal'), f('taxRate'), f('tax', { dependsOn: ['order.subtotal', 'order.taxRate'] }),
    ] },
    { code: 'line', key: 'order-line', name: { 'zh-TW': '明細' }, detailOf: 'order', fields: [f('order', { locked: true }), f('qty')] },
  ],
}, { key: 'other', name: { 'zh-TW': '其他' }, source: 'imported', modules: [] }];

let router: ReturnType<typeof createRouter>;
async function mountDialog(permissionAdmin = true) {
  api.getTemplates.mockResolvedValue(templates);
  api.getMe.mockResolvedValue({ designer: { read: true, add: true, edit: true, delete: true }, permissionAdmin } as never);
  router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { render: () => null } }, { path: '/system/dynamic-modules/:k', component: { render: () => null } }] });
  await router.push('/');
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const pinia = createPinia();
  setActivePinia(pinia);
  const w = mount(TemplateDialog, {
    props: { modelValue: true }, attachTo: document.body,
    global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], router, i18n, pinia,
      [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.body.querySelector(`[data-testid="${CSS.escape(id)}"]`) as HTMLElement | null;
const click = async (id: string) => { q(id)!.click(); await flushPromises(); };

describe('TemplateDialog', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    api.getModules.mockResolvedValue([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  it('step 1 lists templates with name, description and source', async () => {
    const w = await mountDialog();
    expect(q('template-sales')!.textContent).toContain('銷售');
    expect(q('template-sales')!.textContent).toContain('訂單與明細');
    expect(q('template-sales')!.textContent).toContain('內建');
    expect(q('template-other')!.textContent).toContain('已匯入');
    w.unmount();
  });

  it('step 2 shows a card per module; locked fields are disabled; submit sends unchecked qualified names', async () => {
    const w = await mountDialog();
    await click('template-sales');
    expect(q('module-card-order')).not.toBeNull();
    expect(q('module-card-line')!.textContent).toContain('明細（訂單）');
    expect((q('module-key-order') as HTMLInputElement).value).toBe('order');
    expect(q('field-order.no')!.getAttribute('aria-disabled')).toBe('true');
    await click('field-order.taxRate');
    expect(q('field-order.tax')!.getAttribute('aria-checked')).toBe('false');
    expect(q('field-order.subtotal')!.getAttribute('aria-checked')).toBe('true');
    await click('field-line.qty');
    api.instantiateTemplate.mockResolvedValue({ modules: [{ code: 'order', key: 'order', id: 1 }, { code: 'line', key: 'order-line', id: 2 }], warnings: ['群組「x」不存在，已略過它的權限建議'] });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await click('template-create');
    expect(api.instantiateTemplate).toHaveBeenCalledWith('sales', {
      modules: [
        { code: 'order', key: 'order', name: { 'zh-TW': '訂單' } },
        { code: 'line', key: 'order-line', name: { 'zh-TW': '明細' } },
      ],
      excludeFields: ['order.taxRate', 'order.tax', 'line.qty'],
    });
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message: '群組「x」不存在，已略過它的權限建議' }));
    expect(router.currentRoute.value.path).toBe('/system/dynamic-modules/order');
    w.unmount();
  });

  it('PAX-35 沒有權限設定時顯示「權限建議會略過」，有就不顯示；成功後照常顯示 warnings', async () => {
    let w = await mountDialog(true);
    expect(q('template-permissions-skipped')).toBeNull();
    w.unmount();
    document.body.innerHTML = '';
    w = await mountDialog(false);
    expect(q('template-permissions-skipped')!.textContent!.trim()).toBe('範本的權限建議會略過，建好後請權限設定者到權限分頁授權');
    await click('template-sales');
    expect(q('template-permissions-skipped')).not.toBeNull();
    api.instantiateTemplate.mockResolvedValue({ modules: [{ code: 'order', key: 'order', id: 1 }], warnings: ['沒有權限設定，已略過範本的權限建議'] });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await click('template-create');
    expect(notify).toHaveBeenCalledWith(expect.objectContaining({ type: 'warning', message: '沒有權限設定，已略過範本的權限建議' }));
    w.unmount();
  });

  it('shows prefixed 400 errors and 409 messages at the top', async () => {
    const w = await mountDialog();
    await click('template-sales');
    api.instantiateTemplate.mockRejectedValueOnce({ status: 400, errors: { 'order.no.Config.Format': ['格式不正確'] } });
    await click('template-create');
    expect(q('template-error')!.textContent).toContain('格式不正確');
    api.instantiateTemplate.mockRejectedValueOnce({ status: 409, message: '模組「line」：模組代碼已存在' });
    await click('template-create');
    expect(q('template-error')!.textContent).toContain('模組「line」：模組代碼已存在');
    expect(router.currentRoute.value.path).toBe('/');
    w.unmount();
  });

  const hints = (calls: unknown[][]) => (calls.map((c) => c[0]) as { message: string; attrs?: Record<string, string> }[])
    .filter((o) => o.attrs?.['data-testid'] === 'module-name-duplicate-hint').map((o) => o.message);
  const existing = (name: string, extra: object = {}) => ({ name: { 'zh-TW': name }, status: 'Active', ...extra });
  const hint = (name: string) => zhTW.designer.duplicateName.replace('{name}', name);

  it('填的名稱和既有模組同名：照常建立，建好後提示撞名；明細模組不提示（#159）', async () => {
    api.getModules.mockResolvedValue([existing('訂單'), existing('明細')] as never);
    const w = await mountDialog();
    await click('template-sales');
    api.instantiateTemplate.mockResolvedValue({ modules: [{ code: 'order', key: 'order-2', id: 1 }], warnings: [] });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await click('template-create');
    expect(api.instantiateTemplate).toHaveBeenCalled();
    expect(hints(notify.mock.calls)).toEqual([hint('訂單')]);
    w.unmount();
  });

  it('沒有同名就不提示；草稿與明細的既有模組不算（#159）', async () => {
    api.getModules.mockResolvedValue([existing('客戶'), existing('訂單', { status: 'Draft' }), existing('訂單', { detailOf: 'x' })] as never);
    const w = await mountDialog();
    await click('template-sales');
    api.instantiateTemplate.mockResolvedValue({ modules: [{ code: 'order', key: 'order', id: 1 }], warnings: [] });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await click('template-create');
    expect(hints(notify.mock.calls)).toEqual([]);
    w.unmount();
  });

  it('建立失敗不提示撞名（#159）', async () => {
    api.getModules.mockResolvedValue([existing('訂單')] as never);
    const w = await mountDialog();
    await click('template-sales');
    api.instantiateTemplate.mockRejectedValueOnce({ status: 409, message: '模組代碼已存在' });
    const notify = vi.spyOn(quasar.Notify, 'create');
    await click('template-create');
    expect(hints(notify.mock.calls)).toEqual([]);
    w.unmount();
  });

  it('模組卡片標題：預設寫模組名稱，打開「顯示代碼」寫範本代碼；必填的代碼欄照常顯示（ux1 #140）', async () => {
    const w = await mountDialog();
    await click('template-sales');
    const title = () => q('module-card-order')!.querySelector('.text-subtitle2')!.textContent!.trim();
    expect(title()).toBe('訂單');
    expect((q('module-key-order') as HTMLInputElement).value).toBe('order');
    useDesignerCodesStore().show = true;
    await flushPromises();
    expect(title()).toBe('order');
    expect(q('module-card-order')!.querySelector('.text-subtitle2 .code')!.textContent).toBe('order');
    w.unmount();
  });
});

describe('TemplateDialog 送出後立刻離開 (#612)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    api.getModules.mockResolvedValue([]);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });

  type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
  const OK = { modules: [{ code: 'order', key: 'order', id: 1 }], warnings: ['群組「x」不存在'] };
  async function leaveWhileCreating(how: 'route' | 'close') {
    let done!: Pending;
    api.instantiateTemplate.mockImplementation(() => new Promise((resolve, reject) => { done = { resolve, reject }; }) as never);
    const w = await mountDialog();
    await click('template-sales');
    await click('template-create');
    if (how === 'route') await router.push('/system/dynamic-modules/elsewhere');
    w.unmount();   // 換頁，或按關閉後父層把對話框拿掉
    return { done, at: router.currentRoute.value.path };
  }
  const only = () => {
    expect(notified).toHaveBeenCalledTimes(1);
    return notified.mock.calls[0]![0] as { type: string; message: string; caption?: string; timeout: number };
  };

  it.each(['route', 'close'] as const)('成功（%s）：不導頁，通知說從哪個範本建好與要注意的事', async (how) => {
    const { done, at } = await leaveWhileCreating(how);
    done.resolve(OK);
    await flushPromises();
    expect(router.currentRoute.value.path).toBe(at);
    const note = only();
    expect(note).toMatchObject({ type: 'warning', timeout: 0 });
    expect(note.message).toBe('已從範本「銷售」建立模組，請檢查後再啟用');
    expect(note.caption).toBe('群組「x」不存在');
  });

  it('失敗：通知說是哪個範本沒建成與原因', async () => {
    const { done } = await leaveWhileCreating('route');
    done.reject(Object.assign(new Error('代號已被使用'), { status: 409 }));
    await flushPromises();
    const note = only();
    expect(note).toMatchObject({ type: 'negative', timeout: 0 });
    expect(note.message).toBe('從範本「銷售」建立模組沒有成功');
    expect(note.caption).toBe('代號已被使用');
  });

  it.each([
    ['登出或 401 後', false],
    ['換帳號後', true],
  ])('%s：不顯示', async (_, again) => {
    for (const ok of [true, false]) {
      const { done } = await leaveWhileCreating('route');
      useIdentityStore().clear();
      if (again) useIdentityStore().setSession('bob');
      if (ok) done.resolve(OK);
      else done.reject(Object.assign(new Error('x'), { status: 500 }));
      await flushPromises();
    }
    expect(notified).not.toHaveBeenCalled();
  });
});
