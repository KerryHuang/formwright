import { QueryClient, useQuery, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, RouterView, type Router } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { ModuleSchema } from 'src/domain/dynamic/types';
import DynamicForm from 'src/presentation/dynamic/components/DynamicForm.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import DetailPage from './DetailPage.vue';
import FormPage from './FormPage.vue';

// 單據頁送出後換到另一筆、離開、又回來（#622）：頁面照實際版面掛在 router-view 上，換記錄會沿用同一個元件。
// 導覽進行中、登出、關框、結果頁打不開這些共通情境在 presentation/dynamic/send-and-leave.vitest.spec.ts。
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
vi.mock('src/services/api/dynamic-api', () => {
  const fns: Record<string, unknown> = {};
  return { dynamicApi: new Proxy(fns, { get: (t, k: string) => (t[k] ??= vi.fn(async () => null)) }) };
});
const api = vi.mocked(dynamicApi);

const config = { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true };
const schema = {
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [], tasksEnabled: false, canCopy: true,
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config },
    { id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, config,
      options: [{ value: 'opt_11', label: { 'zh-TW': '已確認' }, active: true }, { value: 'opt_12', label: { 'zh-TW': '變更中' }, active: true }] },
    { id: 7, key: 'f_7', type: 'reference', label: { 'zh-TW': '來源單' }, options: [], config, reference: { kind: 'module', lightUrl: '/modules/m/light' } },
  ] }],
  details: [{ moduleKey: 'line', name: { 'zh-TW': '品項明細' }, parentFieldId: 9, parentFieldKey: 'f_9', titleFieldKey: 'f_10', rules: [],
    fields: [{ id: 10, key: 'f_10', type: 'text', label: { 'zh-TW': '品項' }, options: [], config }] }],
  workflow: { statusFieldKey: 'f_5', initialState: 'opt_11', states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: false, amending: true }], transitions: [{ from: 'opt_11', to: 'opt_12' }] },
} as unknown as ModuleSchema;
const record = (id: number) => ({
  id, moduleKey: 'm', title: `記錄${id}`, values: { f_1: `記錄${id}`, f_5: 'opt_11' }, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: `rv${id}`, references: {}, hostKey: null, details: {},
});

type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
type Note = { type: string; message: string; caption?: string; timeout?: number };
/** 每次呼叫各自暫緩，依序放進陣列。 */
const hold = (mock: unknown) => {
  const all: Pending[] = [];
  (mock as ReturnType<typeof vi.fn>).mockImplementation(() => new Promise((resolve, reject) => { all.push({ resolve, reject }); }));
  return all;
};
const $ = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const click = async (id: string) => { $(id)!.click(); await flushPromises(); };
const dialogButton = (text: string) => [...document.body.querySelectorAll<HTMLElement>('.q-dialog button')].find((b) => b.textContent!.trim() === text);
const input = () => document.body.querySelector<HTMLInputElement>('form.dynamic-form input')!;
const type = async (v: string) => { input().value = v; input().dispatchEvent(new Event('input')); await flushPromises(); };
const submitOnce = () => { document.body.querySelector('form.dynamic-form')!.dispatchEvent(new Event('submit', { cancelable: true })); };
const notes = () => notified.mock.calls.map((c) => c[0] as Note);
const refused = (status: number, extra: object = {}) => Object.assign(new Error('伺服器說不行'), { status, ...extra });

describe('單據頁送出後換記錄或離開（#622）', () => {
  let w: ReturnType<typeof mount>;
  let router: Router;
  let client: QueryClient;
  const unrelated = vi.fn(async () => 'x');
  /** 某個網址的導覽停在 guard，由測試放行、擋下或拋錯（懶載入的檔案抓不到）。 */
  const gates = new Map<string, () => Promise<boolean>>();
  const gate = (path: string) => {
    const nav = {} as { go: () => void; block: () => void; break: () => void; started: boolean };
    gates.set(path, () => new Promise((resolve, reject) => {
      Object.assign(nav, { started: true, go: () => resolve(true), block: () => resolve(false), break: () => reject(new Error('chunk')) });
    }));
    return nav;
  };

  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    api.getModuleSchema.mockResolvedValue(schema);
    api.getRecord.mockImplementation(async (id) => record(id) as never);
    api.related.mockResolvedValue([]);
    api.recordHistory.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
    api.getRecordConversions.mockResolvedValue([]);
    api.getRecordEffects.mockResolvedValue({ items: [], hiddenCount: 0 });
  });
  afterEach(() => { w.unmount(); document.body.innerHTML = ''; });

  async function open(path: string, cached: string[] = []) {
    const Plain = { render: () => h('div') };
    router = createRouter({
      history: createMemoryHistory(),
      routes: [
        { path: '/dynamic/:moduleKey/new', component: FormPage }, { path: '/dynamic/:moduleKey/:id(\\d+)', component: DetailPage },
        { path: '/dynamic/:moduleKey/:id(\\d+)/edit', component: FormPage }, { path: '/:p(.*)*', component: Plain },
      ],
    });
    await router.push(path);
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('amy');
    client = new QueryClient({ defaultOptions: { queries: { retry: false, refetchOnWindowFocus: false } } });
    // 版面上和單據無關、一直在用的查詢（其他頁的草稿靠它的資料）
    const Layout = {
      setup() {
        useQuery({ queryKey: ['mail-settings'], queryFn: unrelated });
        return () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(RouterView)));
      },
    };
    w = mount(Layout, {
      attachTo: document.body,
      global: {
        plugins: [pinia, [quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router,
          createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: client }]],
      },
    });
    await flushPromises();
    gates.clear();
    router.beforeEach((to) => gates.get(to.path)?.() ?? true); // 正式程式的導覽追蹤也裝在其他 guard 之前
    for (const p of cached) { await go(p); }
    if (cached.length) await go(path);
  }
  const go = async (path: string) => { await router.push(path); await flushPromises(); };

  interface Action { name: string; path: (id: number) => string; mock: () => unknown; send: () => Promise<void>; keyOf: (call: unknown[]) => unknown }
  const ACTIONS: Action[] = [
    { name: '複製', path: (id) => `/dynamic/m/${id}`, mock: () => api.copyRecord, send: () => click('record-copy'), keyOf: (c) => c[1] },
    {
      name: '刪除', path: (id) => `/dynamic/m/${id}`, mock: () => api.deleteRecord, keyOf: (c) => c[2],
      send: async () => { await click('record-delete'); dialogButton(zhTW.dynamic.delete)!.click(); await flushPromises(); },
    },
    {
      name: '修訂', path: (id) => `/dynamic/m/${id}`, mock: () => api.updateRecord, keyOf: (c) => c[4],
      send: async () => { if (!$('amend-confirm')) await click('amend-opt_12'); await click('amend-confirm'); },
    },
    {
      name: '編輯', path: (id) => `/dynamic/m/${id}/edit`, mock: () => api.updateRecord, keyOf: (c) => c[4],
      send: async () => {
        const before = (api.updateRecord as ReturnType<typeof vi.fn>).mock.calls.length;
        await type('改過');
        submitOnce();
        await vi.waitFor(() => expect(api.updateRecord).toHaveBeenCalledTimes(before + 1));
      },
    },
  ];
  const CREATE: Action = {
    name: '新增', path: (id) => (id === 5 ? '/dynamic/m/new' : '/dynamic/n/new'), mock: () => api.createRecord, keyOf: (c) => c[4],
    send: async () => { await type('改過'); await submitValidated(); },
  };
  const form = () => w.findComponent(DynamicForm);
  /** 送出並等到表單驗證真的跑完（DynamicForm 交出內容），不靠固定等待。 */
  const submitValidated = async () => {
    const before = form().emitted('submit')?.length ?? 0;
    submitOnce();
    await vi.waitFor(() => expect(form().emitted('submit')).toHaveLength(before + 1));
    await flushPromises();
  };
  const calls = (a: Action) => (a.mock() as ReturnType<typeof vi.fn>).mock.calls.length;
  const busy = (a: Action) => {
    const id = { 複製: 'record-copy', 刪除: 'record-delete', 修訂: 'amend-opt_12' }[a.name] ?? 'form-save';
    return !!$(id)?.querySelector('.q-spinner');
  };
  /** 再送一次：不管畫面停用沒有，都直接走到送出的函式。 */
  const resend = async (a: Action) => {
    if (a.name === '新增' || a.name === '編輯') {
      await type('改過');
      await submitValidated();
    } else if (a.name === '複製') await click('record-copy');
    else {
      if (!(a.name === '刪除' ? dialogButton(zhTW.dynamic.delete) : $('amend-confirm'))) await click(a.name === '刪除' ? 'record-delete' : 'amend-opt_12');
      (a.name === '刪除' ? dialogButton(zhTW.dynamic.delete) : $('amend-confirm'))?.click();
      await flushPromises();
    }
  };
  const keysOf = (a: Action) => (a.mock() as ReturnType<typeof vi.fn>).mock.calls.map(a.keyOf);

  describe.each(ACTIONS)('$name', (a) => {
    it('冪等鍵換記錄就換：A 回應遺失，B 不沿用；同一筆重送沿用', async () => {
      await open(a.path(5), [a.path(6)]);
      (a.mock() as ReturnType<typeof vi.fn>).mockRejectedValue(refused(0));
      await a.send();
      await flushPromises();
      await a.send();
      await flushPromises();
      await go(a.path(6));
      await a.send();
      await flushPromises();
      const [first, again, other] = keysOf(a);
      expect(first).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(again).toBe(first);
      expect(other).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(other).not.toBe(first);
    });

    it('A 的 422 晚到：只淘汰 A 的鍵，B 重送仍用自己的', async () => {
      await open(a.path(5), [a.path(6)]);
      const sent = hold(a.mock());
      await a.send();
      await go(a.path(6));
      await a.send();
      sent[1]!.reject(refused(0));
      await flushPromises();
      sent[0]!.reject(refused(422));
      await flushPromises();
      await a.send();
      const keys = keysOf(a);
      expect(keys).toHaveLength(3);
      expect(keys[2]).toBe(keys[1]);
      sent[2]!.reject(refused(0));
      await flushPromises();
      await go(a.path(5));
      await a.send();
      expect(keysOf(a)[3]).not.toBe(keys[0]);
    });

    it('換到 B 才失敗：通知說是 A，B 的畫面不動；回到 A 也還是用通知說', async () => {
      await open(a.path(5), [a.path(6)]);
      const sent = hold(a.mock());
      await a.send();
      await go(a.path(6));
      await go(a.path(5));
      notified.mockClear();
      sent[0]!.reject(refused(500));
      await flushPromises();
      expect(notes()).toEqual([expect.objectContaining({ type: 'negative', message: expect.stringContaining('「記錄5」'), caption: '伺服器說不行', timeout: 0 })]);
    });

    it('離開到別的頁面（元件已卸載）才成功：通知，不把人帶走，只重抓單據相關的查詢', async () => {
      await open(a.path(5));
      const sent = hold(a.mock());
      await a.send();
      await go('/other');
      unrelated.mockClear();
      notified.mockClear();
      sent[0]!.resolve(a.name === '複製' ? record(9) : record(5));
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/other');
      expect(notes()).toEqual([expect.objectContaining({ type: 'positive', message: expect.stringContaining('「記錄5」'), timeout: 0 })]);
      expect(unrelated).not.toHaveBeenCalled();
    });
  });

  describe('對話框跟著記錄走', () => {
    const DIALOGS = [
      ['刪除確認', () => click('record-delete'), () => dialogButton(zhTW.dynamic.delete)],
      ['變更原因', () => click('amend-opt_12'), () => $('amend-confirm')],
    ] as const;
    it.each(DIALOGS.flatMap(([name, show, shown]) => [[name, '有快取', true, show, shown], [name, '沒有快取', false, show, shown]] as const))(
      '%s開著就換到另一筆（%s）：收掉，不在新單據上重開', async (_n, _c, cached, show, shown) => {
        await open('/dynamic/m/5', cached ? ['/dynamic/m/6'] : []);
        await show();
        expect(shown()).toBeTruthy();
        await go('/dynamic/m/6');
        await vi.waitFor(() => expect(document.body.querySelector('.q-dialog')).toBeNull());
      });

    it.each([['刪除', ACTIONS[1]!, () => click('record-delete'), () => dialogButton(zhTW.dynamic.delete)], ['修訂', ACTIONS[2]!, () => click('amend-opt_12'), () => $('amend-confirm')]] as const)(
      '%s：A 的結果晚到，不關掉 B 上開著的框', async (_, a, show, shown) => {
        for (const ok of [true, false]) {
          await open('/dynamic/m/5', ['/dynamic/m/6']);
          const sent = hold(a.mock());
          await a.send();
          await go('/dynamic/m/6');
          await vi.waitFor(() => expect(document.body.querySelector('.q-dialog')).toBeNull());
          await show();
          if (ok) sent[0]!.resolve(record(5)); else sent[0]!.reject(refused(409));
          await flushPromises();
          expect(shown()).toBeTruthy();
          expect(router.currentRoute.value.path).toBe('/dynamic/m/6');
          w.unmount();
          document.body.innerHTML = '';
        }
      });
  });

  describe('編輯與新增的表單', () => {
    it('A 的欄位錯誤晚到：B 的表單不出現錯誤、打到一半的字還在；通知寫出欄位名稱，明細欄位也寫', async () => {
      await open('/dynamic/m/5/edit', ['/dynamic/m/6/edit']);
      const sent = hold(api.updateRecord);
      await ACTIONS[3]!.send();
      await go('/dynamic/m/6/edit');
      await type('B 打到一半');
      api.getModuleSchema.mockClear();
      notified.mockClear();
      sent[0]!.reject(refused(400, { message: '', errors: { f_1: ['長度不能超過 5 個字'], 'details.line[0].f_10': ['必填'], _record: ['整筆的錯'] } }));
      await flushPromises();
      expect(input().value).toBe('B 打到一半');
      expect(document.body.querySelector('form')!.textContent).not.toContain('長度不能超過');
      expect($('record-error')).toBeNull();
      expect(api.getModuleSchema).not.toHaveBeenCalled();
      expect(notes()).toHaveLength(1);
      expect(notes()[0]!.caption!.split('\n')).toEqual(['標題：長度不能超過 5 個字', '品項明細 品項：必填', '整筆的錯']);
    });

    it('A 成功晚到：B 打到一半的字還在、B 不重抓；清單下次打開會是新的', async () => {
      await open('/dynamic/m/5/edit', ['/dynamic/m/6/edit']);
      client.setQueryData(['records', 'm', {}], { items: [] });
      const sent = hold(api.updateRecord);
      await ACTIONS[3]!.send();
      await go('/dynamic/m/6/edit');
      await type('B 打到一半');
      api.getRecord.mockClear();
      sent[0]!.resolve(record(5));
      await flushPromises();
      expect(input().value).toBe('B 打到一半');
      expect(api.getRecord).not.toHaveBeenCalled();
      expect(client.getQueryState(['records', 'm', {}])!.isInvalidated).toBe(true);
      expect(client.getQueryState(['record', 5])!.isInvalidated).toBe(true);
    });

    it('別人先改過（409 stale）才離開：通知說資料已被修改，不帶「重新載入」鈕', async () => {
      await open('/dynamic/m/5/edit');
      const sent = hold(api.updateRecord);
      await ACTIONS[3]!.send();
      await go('/other');
      sent[0]!.reject(refused(409, { code: 'stale' }));
      await flushPromises();
      expect(notes()).toEqual([expect.objectContaining({ message: '「記錄5」的變更沒有儲存', caption: zhTW.dynamic.stale })]);
      expect(notes()[0]).not.toHaveProperty('actions');
    });

    it.each([['/dynamic/m/new', 'createRecord'], ['/dynamic/m/5/edit', 'updateRecord']] as const)('%s 連續送出兩次：只送一個請求', async (path, fn) => {
      await open(path);
      const sent = hold(api[fn]);
      await type('新的');
      submitOnce();
      submitOnce();
      await vi.waitFor(() => expect(form().emitted('submit')).toHaveLength(2));
      await flushPromises();
      expect(sent).toHaveLength(1);
    });

    it('新增成功、結果頁還在載入：再按儲存不會多建一筆', async () => {
      await open('/dynamic/m/new');
      let release!: () => void;
      router.beforeEach((to) => (to.path === '/dynamic/m/9' ? new Promise<boolean>((r) => { release = () => r(true); }) : true));
      api.createRecord.mockResolvedValue(record(9) as never);
      await type('新的');
      submitOnce();
      await vi.waitFor(() => expect(release).toBeTypeOf('function'));
      await submitValidated(); // 第二次驗證真的跑完、內容已經交給頁面
      expect(form().emitted('submit')).toHaveLength(2);
      expect(api.createRecord).toHaveBeenCalledTimes(1);
      release();
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/dynamic/m/9');
    });

    it('失敗留在原頁：修正後可以再存，帶去單據頁', async () => {
      await open('/dynamic/m/5/edit');
      api.updateRecord.mockRejectedValueOnce(refused(500)).mockResolvedValueOnce(record(5) as never);
      await ACTIONS[3]!.send();
      await flushPromises();
      submitOnce();
      await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/dynamic/m/5'));
      expect(api.updateRecord).toHaveBeenCalledTimes(2);
    });

    it('A 還在送，B 照樣可以存', async () => {
      await open('/dynamic/m/5/edit', ['/dynamic/m/6/edit']);
      hold(api.updateRecord);
      await ACTIONS[3]!.send();
      await go('/dynamic/m/6/edit');
      await ACTIONS[3]!.send();
      expect(api.updateRecord.mock.calls.map((c) => c[0])).toEqual([5, 6]);
    });

    it('換到另一個模組的新增頁：冪等鍵換新', async () => {
      await open('/dynamic/m/new');
      api.createRecord.mockRejectedValue(refused(0));
      for (const path of ['/dynamic/m/new', '/dynamic/n/new']) {
        await go(path);
        const before = api.createRecord.mock.calls.length;
        await type('新的');
        submitOnce();
        await vi.waitFor(() => expect(api.createRecord).toHaveBeenCalledTimes(before + 1));
        await flushPromises();
      }
      const [a, b] = api.createRecord.mock.calls.map((c) => c[4]);
      for (const key of [a, b]) expect(key).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(b).not.toBe(a);
    });
  });

  describe('送出後又回到同一筆', () => {
    it.each([['離開又回來', true], ['只是關掉確認框', false]])('刪除成功（%s）：顯示找不到，不留著已刪除的內容', async (_, away) => {
      await open('/dynamic/m/5');
      const sent = hold(api.deleteRecord);
      await ACTIONS[1]!.send();
      if (away) { await go('/other'); await go('/dynamic/m/5'); } else {
        dialogButton(zhTW.dynamic.cancel)!.click();
        await vi.waitFor(() => expect(document.body.querySelector('.q-dialog')).toBeNull());
      }
      expect($('record-delete')).not.toBeNull();
      api.getRecord.mockRejectedValue(refused(404));
      sent[0]!.resolve(null);
      await flushPromises();
      expect($('record-delete')).toBeNull();
      expect(router.currentRoute.value.path).toBe('/dynamic/m/5');
      expect(notes()).toEqual([expect.objectContaining({ message: '「記錄5」已刪除' })]);
    });

    it('留在原頁刪除成功：帶去清單，不先閃過找不到', async () => {
      await open('/dynamic/m/5');
      const sent = hold(api.deleteRecord);
      await ACTIONS[1]!.send();
      api.getRecord.mockClear();
      sent[0]!.resolve(null);
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/dynamic/m');
      expect(api.getRecord).not.toHaveBeenCalled();
      expect(client.getQueryState(['record', 5])).toBeUndefined();
    });

    it.each([403, 404, 409])('刪除離開後回 %s：重抓送出的那一筆，不重抓目前這一筆', async (status) => {
      await open('/dynamic/m/5', ['/dynamic/m/6']);
      const sent = hold(api.deleteRecord);
      await ACTIONS[1]!.send();
      await go('/dynamic/m/6');
      api.getRecord.mockClear();
      sent[0]!.reject(refused(status));
      await flushPromises();
      expect(api.getRecord).not.toHaveBeenCalled();
      expect(client.getQueryState(['record', 5])!.isInvalidated).toBe(true);
    });
  });

  // 進行中的操作按「動作＋來源」登記，從按下到導頁或通知處理完才解除（第二輪必修 1、2）
  describe.each([CREATE, ...ACTIONS])('進行中：$name', (a) => {
    it.each([['換到另一筆', (): string => a.path(6)], ['離開單據頁', (): string => '/other']] as const)('%s再回來，第一次還沒回應：看得到送出中，再送不會多一個請求；沒成功後可以再送', async (_, away) => {
      await open(a.path(5), [a.path(6)]);
      const sent = hold(a.mock());
      await a.send();
      expect(busy(a)).toBe(true);
      await go(away());
      await go(a.path(5));
      expect(busy(a)).toBe(true);
      await resend(a);
      expect(calls(a)).toBe(1);
      sent[0]!.reject(refused(0));
      await flushPromises();
      expect(busy(a)).toBe(false);
      await resend(a);
      expect(calls(a)).toBe(2);
      // 第一次可能其實成功了：內容相同就沿用同一把鍵，伺服器回放，不會多一筆
      const [first, second] = keysOf(a);
      expect(first).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(second).toBe(first);
    });

    it('已經成功、使用者自己的導覽還沒定：不會再送一次；導覽被擋下就照常處理', async () => {
      await open(a.path(5));
      const sent = hold(a.mock());
      await a.send();
      const slow = gate('/slow');
      void router.push('/slow');
      await flushPromises();
      expect(slow.started).toBe(true);
      sent[0]!.resolve(record(a.name === '複製' || a.name === '新增' ? 9 : 5));
      await flushPromises();
      expect(busy(a)).toBe(true);
      await resend(a);
      expect(calls(a)).toBe(1);
      slow.block();
      await flushPromises();
      const to = { 刪除: '/dynamic/m', 複製: '/dynamic/m/9', 新增: '/dynamic/m/9' }[a.name] ?? '/dynamic/m/5';
      await vi.waitFor(() => expect(router.currentRoute.value.path).toBe(to));
      expect(calls(a)).toBe(1);
    });

    it('同一瞬間連按兩下：只送一個請求', async () => {
      await open(a.path(5));
      const sent = hold(a.mock());
      if (a.name === '新增' || a.name === '編輯') {
        await type('改過');
        submitOnce();
        submitOnce();
        await vi.waitFor(() => expect(form().emitted('submit')).toHaveLength(2));
      } else {
        if (a.name !== '複製') await click(a.name === '刪除' ? 'record-delete' : 'amend-opt_12');
        const button = { 複製: () => $('record-copy'), 刪除: () => dialogButton(zhTW.dynamic.delete), 修訂: () => $('amend-confirm') }[a.name]!()!;
        button.click();
        button.click();
      }
      await flushPromises();
      expect(sent).toHaveLength(1);
    });
  });

  // 冪等鍵跟著實際送出的內容走（第二輪既有 1；契約見 2026-11-08-events-ledger-design.md §3.2）
  describe('內容相同沿用同一把鍵，不同就換', () => {
    const emitSubmit = async (values: object, details: object = {}) => { form().vm.$emit('submit', values, details); await flushPromises(); };
    const patchRecord = async (extra: object) => { client.setQueryData(['record', 5], { ...record(5), ...extra }); await flushPromises(); };
    const amend = async (reason: string) => {
      if (!$('amend-confirm')) await click('amend-opt_12');
      const box = document.body.querySelector<HTMLTextAreaElement>('[data-testid="amend-dialog"] textarea')!;
      box.value = reason;
      box.dispatchEvent(new Event('input'));
      await flushPromises();
      await click('amend-confirm');
    };
    const remove = ACTIONS[1]!;
    const line = (v: string) => ({ line: [{ values: { f_10: v } }] });
    // [名稱, 網址, 動作, 原內容, 改過的內容]
    const CASES: [string, string, Action, () => Promise<void>, () => Promise<void>][] = [
      ['新增改一個欄位', '/dynamic/m/new', CREATE, () => emitSubmit({ f_1: '甲' }), () => emitSubmit({ f_1: '乙' })],
      ['新增改明細', '/dynamic/m/new', CREATE, () => emitSubmit({ f_1: '甲' }, line('一')), () => emitSubmit({ f_1: '甲' }, line('二'))],
      ['編輯改一個欄位', '/dynamic/m/5/edit', ACTIONS[3]!, () => emitSubmit({ f_1: '甲' }), () => emitSubmit({ f_1: '乙' })],
      ['編輯改明細', '/dynamic/m/5/edit', ACTIONS[3]!, () => emitSubmit({}, line('一')), () => emitSubmit({}, line('二'))],
      ['編輯重新載入到別的版本', '/dynamic/m/5/edit', ACTIONS[3]!, async () => { await patchRecord({}); await emitSubmit({ f_1: '甲' }); }, async () => { await patchRecord({ rowVersion: 'rv5b' }); await emitSubmit({ f_1: '甲' }); }],
      ['修訂改原因', '/dynamic/m/5', ACTIONS[2]!, () => amend('少算一項'), () => amend('客戶改量')],
      ['修訂換版本', '/dynamic/m/5', ACTIONS[2]!, async () => { await patchRecord({}); await amend('原因'); }, async () => { await patchRecord({ rowVersion: 'rv5b' }); await amend('原因'); }],
      ['刪除換版本', '/dynamic/m/5', remove, async () => { await patchRecord({}); await remove.send(); }, async () => { await patchRecord({ rowVersion: 'rv5b' }); await remove.send(); }],
    ];
    it.each(CASES)('%s：不同內容用不同的鍵，改回來又是原來那把', async (_, path, a, same, changed) => {
      await open(path);
      (a.mock() as ReturnType<typeof vi.fn>).mockRejectedValue(refused(0));
      for (const send of [same, same, changed, same]) await send();
      const keys = keysOf(a);
      expect(keys).toHaveLength(4);
      for (const k of keys) expect(k).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(keys[1]).toBe(keys[0]);
      expect(keys[2]).not.toBe(keys[0]);
      expect(keys[3]).toBe(keys[0]);
    });

    it('擴充模組換掉依附對象：換新的鍵', async () => {
      api.getModuleSchema.mockResolvedValue({ ...schema, kind: 'extension', hostEntityKey: 'test.entity' } as never);
      await open('/dynamic/m/new');
      api.createRecord.mockRejectedValue(refused(0));
      for (const host of ['EQ-1', 'EQ-1', 'EQ-2']) {
        w.findComponent({ name: 'PopupSelect' }).vm.$emit('update:modelValue', host);
        await flushPromises();
        await emitSubmit({ f_1: '甲' });
      }
      expect(api.createRecord.mock.calls.map((c) => c[2])).toEqual(['EQ-1', 'EQ-1', 'EQ-2']);
      const keys = keysOf(CREATE);
      expect(keys[1]).toBe(keys[0]);
      expect(keys[2]).not.toBe(keys[0]);
    });

    it('成功以後再建一筆內容相同的：換新的鍵，不會拿到上一筆的結果', async () => {
      await open('/dynamic/m/new');
      api.createRecord.mockResolvedValue(record(9) as never);
      await emitSubmit({ f_1: '甲' });
      await go('/dynamic/m/new');
      await emitSubmit({ f_1: '甲' });
      const [first, second] = keysOf(CREATE);
      expect(second).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(second).not.toBe(first);
    });
  });

  describe('刪除成功後，還有畫面在用那一筆（第二輪必修 4、5）', () => {
    const removed = (status: number) => api.getRecord.mockImplementation(async (id) => { if (id === 5) throw refused(status); return record(id) as never; });

    it('清單頁打不開：留在原頁但顯示找不到，不留著已刪除的內容與按鈕', async () => {
      await open('/dynamic/m/5');
      const list = gate('/dynamic/m');
      const sent = hold(api.deleteRecord);
      await ACTIONS[1]!.send();
      removed(404);
      sent[0]!.resolve(null);
      await flushPromises();
      list.break();
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/dynamic/m/5');
      expect(notes().filter((n) => n.type === 'negative')).toEqual([expect.objectContaining({ message: expect.stringContaining('無法開啟') })]);
      for (const id of ['record-delete', 'record-copy', 'record-edit', 'record-title']) expect($(id)).toBeNull();
      expect(document.body.textContent).not.toContain('記錄5');
      expect((client.getQueryState(['record', 5])!.error as { status?: number } | null)?.status).toBe(404);
    });

    it.each([[404, zhTW.dynamic.reference.missing], [403, zhTW.dynamic.reference.restricted]] as const)('關掉確認框、進到帶這一筆的新增頁才刪除成功（重抓 %s）：參照顯示「%s」，不留舊標題', async (status, text) => {
      await open('/dynamic/m/5');
      const sent = hold(api.deleteRecord);
      await ACTIONS[1]!.send();
      await go('/dynamic/m/new?prefill=f_7:5');
      const shown = () => document.body.querySelector<HTMLInputElement>('[data-testid="popup-input"]')!.value;
      expect(shown()).toBe('記錄5');
      removed(status);
      sent[0]!.resolve(null);
      await flushPromises();
      expect(shown()).toBe(text);
    });

    it('清單頁還在載入就改去帶這一筆的新增頁：參照也顯示已失效，新頁面的查詢沒有被拿掉', async () => {
      await open('/dynamic/m/5');
      const list = gate('/dynamic/m');
      const sent = hold(api.deleteRecord);
      await ACTIONS[1]!.send();
      removed(404);
      sent[0]!.resolve(null);
      await flushPromises();
      void router.push('/dynamic/m/new?prefill=f_7:5');
      list.go();
      await flushPromises();
      expect(router.currentRoute.value.path).toBe('/dynamic/m/new');
      expect(document.body.querySelector<HTMLInputElement>('[data-testid="popup-input"]')!.value).toBe(zhTW.dynamic.reference.missing);
      expect(client.getQueryState(['record', 5])).toBeDefined();
      expect(notes().map((n) => n.message)).toContain('「記錄5」已刪除');
    });

    it('參照讀取只是暫時失敗（500）：照舊顯示已知的標題', async () => {
      await open('/dynamic/m/new?prefill=f_7:5');
      removed(500);
      await client.invalidateQueries({ queryKey: ['record', 5] });
      await flushPromises();
      expect(document.body.querySelector<HTMLInputElement>('[data-testid="popup-input"]')!.value).toBe('記錄5');
    });
  });

  // 同一條規則的另外兩個送出點：框收掉重開是新的元件，也要看得到上一次還在送
  describe.each([
    ['轉單', 'convert-open-q2o', 'convert-submit', 'convert-cancel', () => api.convertRecord],
    ['沖銷', 'reverse-open', 'reverse-confirm', 'reverse-cancel', () => api.reverseRecord],
  ] as const)('進行中：%s', (_, openId, submitId, cancelId, mock) => {
    const arrange = async () => {
      api.getModuleSchema.mockResolvedValue({ ...schema, ledger: {} } as never);
      api.getRecordLedger.mockResolvedValue({ reversible: true } as never);
      api.getConversionInputs.mockResolvedValue([]);
      api.getRecordConversions.mockResolvedValue([{ key: 'q2o', name: { 'zh-TW': '轉' }, targetModuleKey: 'order', targetName: { 'zh-TW': '訂單' }, allowed: true, targets: [], tolerancePercent: 0 }] as never);
      await open('/dynamic/m/5');
      return hold(mock());
    };
    it('送出後關框重開：看得到送出中，再按不會多一個請求；沒成功後重送沿用同一把鍵', async () => {
      const sent = await arrange();
      await click(openId);
      await click(submitId);
      await click(cancelId);
      await vi.waitFor(() => expect($(submitId)).toBeNull());
      await click(openId);
      expect($(submitId)!.querySelector('.q-spinner')).not.toBeNull();
      await click(submitId);
      expect(sent).toHaveLength(1);
      sent[0]!.reject(refused(0));
      await flushPromises();
      await click(submitId);
      expect(sent).toHaveLength(2);
      const keys = (mock() as ReturnType<typeof vi.fn>).mock.calls.map((c) => c.at(-1));
      expect(keys[0]).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
      expect(keys[1]).toBe(keys[0]);
    });
  });

  describe('離開後才失敗，正在編輯同一筆（第二輪必修 6）', () => {
    const newer = { ...record(5), rowVersion: 'rv5b', values: { f_1: '別人改的', f_5: 'opt_11' } };
    describe.each(ACTIONS.slice(0, 3))('$name', (a) => {
      async function leaveAndEdit() {
        await open('/dynamic/m/5');
        const sent = hold(a.mock());
        await a.send();
        await go('/dynamic/m/5/edit');
        await type('打到一半');
        return sent;
      }
      it.each([409, 403, 404])('回 %s、別人已改過這一筆：打到一半的字還在；存檔仍送原來的版本，由伺服器擋', async (status) => {
        const sent = await leaveAndEdit();
        api.getRecord.mockResolvedValue(newer as never);
        sent[0]!.reject(refused(status));
        await flushPromises();
        expect(input().value).toBe('打到一半');
        expect(notes().at(-1)).toMatchObject({ type: 'negative', message: expect.stringContaining('「記錄5」') });
        const before = api.updateRecord.mock.calls.length;
        api.updateRecord.mockRejectedValue(refused(409, { code: 'stale' }));
        await submitValidated();
        expect(api.updateRecord.mock.calls.length).toBe(before + 1);
        expect(api.updateRecord.mock.calls[before]![2]).toBe('rv5');
        expect(input().value).toBe('打到一半');
      });

      it.each([403, 404])('這一筆已經讀不到（%s）：收掉表單，不留內容', async (status) => {
        const sent = await leaveAndEdit();
        api.getRecord.mockRejectedValue(refused(status));
        sent[0]!.reject(refused(status));
        await flushPromises();
        expect(document.body.querySelector('form.dynamic-form')).toBeNull();
      });
    });

    it('刪除時資料已被修改，之後才在編輯頁按通知的「重新載入」：不蓋掉打到一半的字', async () => {
      await open('/dynamic/m/5');
      api.deleteRecord.mockRejectedValue(refused(409, { code: 'stale' }));
      await ACTIONS[1]!.send();
      const note = notified.mock.calls.at(-1)![0] as { actions: { handler: () => void }[] };
      await go('/dynamic/m/5/edit');
      await type('打到一半');
      api.getRecord.mockResolvedValue(newer as never);
      note.actions[0]!.handler();
      await flushPromises();
      expect(input().value).toBe('打到一半');
    });
  });

  describe('上一筆的錯誤與重新載入不作用到下一筆（第二輪建議 3）', () => {
    it('A 顯示整筆與欄位錯誤後換到 B：B 沒有錯誤', async () => {
      await open('/dynamic/m/5/edit', ['/dynamic/m/6/edit']);
      api.updateRecord.mockRejectedValue(refused(400, { errors: { _record: ['整筆的錯'], f_1: ['標題的錯'], 'details.line[0]._record': ['明細的錯'] } }));
      await ACTIONS[3]!.send();
      await flushPromises();
      expect($('record-error')!.textContent).toContain('整筆的錯');
      await go('/dynamic/m/6/edit');
      expect($('record-error')).toBeNull();
      expect(document.body.querySelector('form.dynamic-form')!.textContent).not.toMatch(/整筆的錯|標題的錯|明細的錯/);
    });

    it.each([['換到 B', '/dynamic/m/6/edit'], ['離開後重新打開 A', '/other']])('A 的「資料已被修改」通知，%s 才按重新載入：目前表單的字還在', async (_, via) => {
      await open('/dynamic/m/5/edit', ['/dynamic/m/6/edit']);
      api.updateRecord.mockRejectedValue(refused(409, { code: 'stale' }));
      await ACTIONS[3]!.send();
      await flushPromises();
      const note = notified.mock.calls.at(-1)![0] as { actions: { handler: () => void }[] };
      await go(via);
      if (via === '/other') await go('/dynamic/m/5/edit');
      await type('新的草稿');
      api.getRecord.mockImplementation(async (id) => ({ ...record(id), rowVersion: 'newer', values: { f_1: '別人改的', f_5: 'opt_11' } }) as never);
      note.actions[0]!.handler();
      await flushPromises();
      expect(input().value).toBe('新的草稿');
    });

    it('還在 A 就按重新載入：換成最新內容（對照組）', async () => {
      await open('/dynamic/m/5/edit');
      api.updateRecord.mockRejectedValue(refused(409, { code: 'stale' }));
      await ACTIONS[3]!.send();
      await flushPromises();
      api.getRecord.mockResolvedValue({ ...record(5), rowVersion: 'newer', values: { f_1: '別人改的', f_5: 'opt_11' } } as never);
      (notified.mock.calls.at(-1)![0] as { actions: { handler: () => void }[] }).actions[0]!.handler();
      await flushPromises();
      expect(input().value).toBe('別人改的');
    });
  });
});
