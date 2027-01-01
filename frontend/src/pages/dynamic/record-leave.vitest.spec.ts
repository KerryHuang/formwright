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
      await vi.waitFor(() => expect(api[fn]).toHaveBeenCalled());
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
      submitOnce();
      await new Promise((r) => setTimeout(r, 50)); // 表單驗證跑完才會送出，等它有機會送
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
});
