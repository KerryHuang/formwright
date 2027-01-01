import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h, type Component } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, type Router } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import type { ModuleSchema } from 'src/domain/dynamic/types';
import DetailPage from 'src/pages/dynamic/DetailPage.vue';
import FormPage from 'src/pages/dynamic/FormPage.vue';
import ModuleEditorPage from 'src/pages/system/dynamic-modules/ModuleEditorPage.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import ConvertDialog from './conversions/ConvertDialog.vue';
import TemplateDialog from './designer/TemplateDialog.vue';
import RecordLedger from './ledger/RecordLedger.vue';

// 會換頁或關框的送出點套同一張情境表（#612 第二輪；單據頁的新增、編輯、複製、刪除、修訂是 #622）：一次送出只在登入還是同一次、人沒離開、框還屬於這次操作時才動畫面。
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

type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
type Note = { type: string; message: string; caption?: string; timeout?: number };
const q = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${CSS.escape(id)}"]`)!;
const click = async (id: string) => { q(id).click(); await flushPromises(); };
const defer = (mock: unknown) => {
  const done = {} as Pending;
  (mock as ReturnType<typeof vi.fn>).mockImplementation(() => new Promise((resolve, reject) => { done.resolve = resolve; done.reject = reject; }));
  return done;
};

interface Site {
  name: string; at: string; component: Component; props?: Record<string, unknown>;
  arrange: () => Pending; send: () => Promise<void>;
  ok: unknown; target: string; left: string; failed: string;
  /** 送出後自己關掉對話框的按鈕；刪除進行中不能關。 */
  close?: () => Promise<void>;
  /** 框還開著時再按一次送出的按鈕，與送出的那個 API（單據頁的在 record-leave.vitest.spec.ts）。 */
  again?: [button: string, mock: () => unknown];
  /** 留在原頁成功後，除了網址還要看的結果。 */
  settled?: () => Promise<void>;
  /** 動作成功但結果頁打不開、人還在原頁時，原畫面該有的樣子。 */
  stranded?: () => Promise<void>;
}
const buttonText = (text: string) => [...document.body.querySelectorAll<HTMLElement>('button')].find((b) => b.textContent!.trim() === text)!;

// ---- 單據頁（#622） ----
const fieldBase = { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true };
const recordSchema = {
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f_1', version: 1, rules: [], tasksEnabled: false, canCopy: true,
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields: [
    { id: 1, key: 'f_1', type: 'text', label: { 'zh-TW': '標題' }, options: [], config: fieldBase },
    { id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, config: fieldBase,
      options: [{ value: 'opt_11', label: { 'zh-TW': '已確認' }, active: true }, { value: 'opt_12', label: { 'zh-TW': '變更中' }, active: true }] },
  ] }],
  workflow: { statusFieldKey: 'f_5', initialState: 'opt_11', states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: false, amending: true }], transitions: [{ from: 'opt_11', to: 'opt_12' }] },
} as unknown as ModuleSchema;
const recordOf = (id: number, title: string) => ({
  id, moduleKey: 'm', title, values: { f_1: title, f_5: 'opt_11' }, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'rv', references: {}, hostKey: null,
});
function arrangeRecord(mock: unknown) {
  api.getModuleSchema.mockResolvedValue(recordSchema);
  api.getRecord.mockImplementation(async (id) => recordOf(id, id === 5 ? '記錄五' : `記錄${id}`) as never);
  api.related.mockResolvedValue([]);
  api.recordHistory.mockResolvedValue({ items: [], totalCount: 0, currentPage: 1, pagesSize: 20 });
  api.getRecordConversions.mockResolvedValue([]);
  api.getRecordEffects.mockResolvedValue({ items: [], hiddenCount: 0 });
  return defer(mock);
}
async function submitForm(mock: unknown) {
  const input = document.body.querySelector<HTMLInputElement>('form.dynamic-form input')!;
  input.value = '新標題';
  input.dispatchEvent(new Event('input'));
  await flushPromises();
  document.body.querySelector('form.dynamic-form')!.dispatchEvent(new Event('submit', { cancelable: true }));
  await vi.waitFor(() => expect(mock).toHaveBeenCalledTimes(1));
}
const closeDialog = async () => {
  buttonText(zhTW.dynamic.cancel).click();
  await vi.waitFor(() => expect(document.body.querySelector('.q-dialog')).toBeNull());
};

const SITES: Site[] = [
  {
    name: '轉單', at: '/dynamic/quote/5', component: ConvertDialog,
    props: { modelValue: true, recordId: 5, rowVersion: 'rv', conversion: { key: 'q2o', name: { 'zh-TW': '轉' }, targetModuleKey: 'order', targetName: { 'zh-TW': '訂單' }, allowed: true, targets: [], tolerancePercent: 0 } },
    arrange: () => { api.getConversionInputs.mockResolvedValue([]); return defer(api.convertRecord); },
    send: () => click('convert-submit'),
    ok: { id: 99, moduleKey: 'order', title: 'SO-1' }, target: '/dynamic/order/99', left: '「#5」轉成訂單已完成', failed: '「#5」轉成訂單沒有成功',
    close: () => click('convert-cancel'), again: ['convert-submit', () => api.convertRecord],
  },
  {
    name: '沖銷', at: '/dynamic/stock/5', component: RecordLedger, props: { recordId: 5, moduleKey: 'stock' },
    arrange: () => { api.getRecordLedger.mockResolvedValue({ reversible: true } as never); return defer(api.reverseRecord); },
    send: async () => { await click('reverse-open'); await click('reverse-confirm'); },
    ok: { id: 99, moduleKey: 'stock', title: 'IN-2' }, target: '/dynamic/stock/99', left: '「#5」已建立沖銷紀錄', failed: '「#5」的沖銷沒有成功',
    again: ['reverse-confirm', () => api.reverseRecord],
    close: async () => {
      await click('reverse-cancel');   // v-close-popup 下一輪才真的關
      await vi.waitFor(() => expect(q('reverse-dialog')).toBeNull());
    },
  },
  {
    name: '從範本建立', at: '/system/dynamic-modules', component: TemplateDialog, props: { modelValue: true },
    arrange: () => {
      api.getMe.mockResolvedValue({ designer: { read: true, add: true, edit: true, delete: true }, permissionAdmin: true } as never);
      api.getTemplates.mockResolvedValue([{ key: 'sales', name: { 'zh-TW': '銷售' }, source: 'builtIn', modules: [{ code: 'order', key: 'order', name: { 'zh-TW': '訂單' }, fields: [] }] }] as never);
      api.getModules.mockResolvedValue([]);
      return defer(api.instantiateTemplate);
    },
    send: async () => { await click('template-sales'); await click('template-create'); },
    ok: { modules: [{ code: 'order', key: 'order', id: 1 }], warnings: [] }, target: '/system/dynamic-modules/order',
    left: '已從範本「銷售」建立模組，請檢查後再啟用', failed: '從範本「銷售」建立模組沒有成功',
    again: ['template-create', () => api.instantiateTemplate],
    close: async () => { buttonText(zhTW.designer.close).click(); await flushPromises(); },
  },
  {
    name: '刪除模組', at: '/system/dynamic-modules/m', component: ModuleEditorPage,
    arrange: () => {
      api.getModule.mockResolvedValue({ id: 1, key: 'm', programCode: 'P', name: { 'zh-TW': '模組' }, status: 'Draft', version: 1, blocks: [] } as never);
      api.getMe.mockResolvedValue({ designer: { read: true, add: true, edit: true, delete: true } } as never);
      api.getModules.mockResolvedValue([]);
      api.deleteCheck.mockResolvedValue({ canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 } });
      return defer(api.deleteTarget);
    },
    send: async () => {
      await click('delete-module');
      const el = q('delete-confirm-input');
      const input = (el.tagName === 'INPUT' ? el : el.querySelector('input')) as HTMLInputElement;
      input.value = 'm';
      input.dispatchEvent(new Event('input'));
      await flushPromises();
      await click('delete-submit');
    },
    ok: null, target: '/system/dynamic-modules', left: '「模組」已刪除', failed: '「模組」刪除沒有成功',
    again: ['delete-submit', () => api.deleteTarget],
  },
  {
    name: '單據新增', at: '/dynamic/m/new', component: FormPage,
    arrange: () => arrangeRecord(api.createRecord), send: () => submitForm(api.createRecord),
    ok: recordOf(9, '記錄九'), target: '/dynamic/m/9', left: '已新增模組「記錄九」', failed: '新增模組沒有成功',
  },
  {
    name: '單據編輯', at: '/dynamic/m/5/edit', component: FormPage,
    arrange: () => arrangeRecord(api.updateRecord), send: () => submitForm(api.updateRecord),
    ok: recordOf(5, '新標題'), target: '/dynamic/m/5', left: '「記錄五」的變更已儲存', failed: '「記錄五」的變更沒有儲存',
  },
  {
    name: '單據複製', at: '/dynamic/m/5', component: DetailPage,
    arrange: () => arrangeRecord(api.copyRecord), send: () => click('record-copy'),
    ok: recordOf(9, '記錄九'), target: '/dynamic/m/9', left: '「記錄五」已複製成新草稿', failed: '「記錄五」複製沒有成功',
  },
  {
    name: '單據刪除', at: '/dynamic/m/5', component: DetailPage,
    arrange: () => arrangeRecord(api.deleteRecord),
    send: async () => {
      await click('record-delete');
      [...document.body.querySelectorAll<HTMLElement>('.q-dialog button')].find((b) => b.textContent!.trim() === zhTW.dynamic.delete)!.click();
      await flushPromises();
    },
    ok: null, target: '/dynamic/m', left: '「記錄五」已刪除', failed: '「記錄五」刪除沒有成功',
    close: closeDialog,
    stranded: async () => {
      await vi.waitFor(() => expect(document.body.querySelector('.q-dialog')).toBeNull());
      for (const id of ['record-delete', 'record-copy', 'record-edit', 'record-title']) expect(q(id)).toBeNull();
      expect(document.body.textContent).toContain(zhTW.dynamic.unavailable.recordMissingTitle.replace('{module}', '模組'));
    },
  },
  {
    // 修訂留在原頁、不換頁：結果頁就是自己
    name: '單據修訂', at: '/dynamic/m/5', component: DetailPage,
    arrange: () => arrangeRecord(api.updateRecord),
    send: async () => { await click('amend-opt_12'); await click('amend-confirm'); },
    ok: recordOf(5, '記錄五'), target: '/dynamic/m/5', left: '「記錄五」已進入變更中', failed: '「記錄五」進入變更中沒有成功',
    close: closeDialog,
    settled: async () => {
      await vi.waitFor(() => expect(q('amend-dialog')).toBeNull());
      // 重抓後是變更中：這個狀態不能再進入變更
      expect(q('amend-opt_12')).toBeNull();
      expect(q('record-copy')).not.toBeNull();
    },
  },
];

describe.each(SITES)('$name：送出後的結果（#612 第二輪）', (site) => {
  let w: ReturnType<typeof mount>;
  let router: Router;
  let done: Pending;
  let created: ReturnType<typeof vi.spyOn>;
  /** 換去 /slow 的導覽停在 guard，由測試決定放行、擋下或拋錯；開不了目標頁時 guard 拋錯（懶載入的檔案抓不到）。 */
  let slow: Pending;
  let targetBroken: boolean;
  /** 設了以後，結果頁的導覽停在 guard。 */
  let result: { gate: Promise<boolean>; started: boolean } & Pending | undefined;
  const holdResult = () => {
    const r = { started: false } as NonNullable<typeof result>;
    r.gate = new Promise((resolve, reject) => { r.resolve = resolve as Pending['resolve']; r.reject = reject; });
    r.gate.catch(() => {});
    return (result = r);
  };

  beforeEach(async () => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    targetBroken = false;
    result = undefined;
    slow = {} as Pending;
    const gate = new Promise((resolve, reject) => { slow.resolve = resolve; slow.reject = reject; });
    done = site.arrange();
    router = createRouter({
      history: createMemoryHistory(),
      routes: [...['/system/dynamic-modules/:moduleKey', '/dynamic/:moduleKey/new', '/dynamic/:moduleKey/:id(\\d+)', '/dynamic/:moduleKey/:id(\\d+)/edit'].map((path) => ({ path, component: { render: () => null } })), { path: '/:p(.*)*', component: { render: () => null } }],
    });
    await router.push(site.at);
    const pinia = createPinia();
    setActivePinia(pinia);
    useIdentityStore().setSession('amy');
    const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(site.component, site.props))) };
    w = mount(Host, {
      attachTo: document.body,
      global: {
        plugins: [pinia, [quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], router,
          createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }),
          [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
      },
    });
    router.beforeEach((to) => {
      if (to.path === '/slow') return gate as Promise<boolean>;
      if (to.path === site.target && result) {
        const { gate: held } = result;
        result.started = true;
        result = undefined; // 只停第一次
        return held;
      }
      if (to.path === site.target && targetBroken) throw new Error('Failed to fetch dynamically imported module');
      return true;
    });
    await flushPromises();
    created = vi.spyOn(quasar.Notify, 'create');
    await site.send();
  });
  afterEach(() => { created.mockRestore(); w.unmount(); document.body.innerHTML = ''; });

  const notes = () => [...notified.mock.calls, ...created.mock.calls].map((c) => c[0] as Note);
  const at = () => router.currentRoute.value.path;
  const startLeaving = async () => { void router.push('/slow').catch(() => {}); await flushPromises(); };
  const fail = (status: number) => done.reject(Object.assign(new Error('伺服器忙線'), { status }));

  it('留在原頁：成功後帶去結果頁（對照組）', async () => {
    done.resolve(site.ok);
    await flushPromises();
    expect(at()).toBe(site.target);
    expect(notes().map((n) => n.message)).not.toContain(site.left);
  });

  it.runIf(site.settled)('留在原頁：成功後畫面更新、框收掉', async () => {
    api.getRecord.mockImplementation(async (id) => ({ ...recordOf(id, '記錄五'), values: { f_1: '記錄五', f_5: 'opt_12' } }) as never);
    done.resolve(site.ok);
    await flushPromises();
    await site.settled!();
  });

  it.each([['成功', true], ['失敗', false]] as const)('必修 6：導覽進行中%s，先等導覽；放行後只用通知說', async (_, ok) => {
    await startLeaving();
    if (ok) done.resolve(site.ok); else fail(500);
    await flushPromises();
    expect(notes()).toEqual([]);
    slow.resolve(true);
    await flushPromises();
    expect(at()).toBe('/slow');
    expect(notes()).toEqual([expect.objectContaining({ message: ok ? site.left : site.failed, timeout: 0 })]);
  });

  it.each([
    ['被擋下', (s: Pending) => s.resolve(false)],
    ['開頁失敗', (s: Pending) => s.reject(new Error('chunk'))],
  ] as const)('必修 6：導覽進行中成功，導覽%s：人還在原頁，照常帶去結果頁', async (_, settle) => {
    await startLeaving();
    done.resolve(site.ok);
    await flushPromises();
    expect(at()).toBe(site.at);
    settle(slow);
    await flushPromises();
    expect(at()).toBe(site.target);
    expect(notes().map((n) => n.message)).not.toContain(site.left);
  });

  it.each([['成功', true], ['失敗 401', false]] as const)('必修 10：登入已清掉、還沒導去登入頁，%s：什麼都不顯示、不換頁', async (_, ok) => {
    useIdentityStore().clear();
    if (ok) done.resolve(site.ok); else fail(401);
    await flushPromises();
    expect(notes()).toEqual([]);
    expect(at()).toBe(site.at);
  });

  it.runIf(site.target !== site.at)('必修 13：已完成但結果頁打不開：只說打不開，不說動作失敗', async () => {
    targetBroken = true;
    if (site.stranded) api.getRecord.mockRejectedValue(Object.assign(new Error('x'), { status: 404 }));
    done.resolve(site.ok);
    await flushPromises();
    await site.stranded?.();
    expect(at()).toBe(site.at);
    const bad = notes().filter((n) => n.type === 'negative');
    expect(bad).toHaveLength(1);
    expect(bad[0]!.message).toContain('無法開啟');
    expect(document.body.querySelector('[data-testid="template-error"]')).toBeNull();
  });

  it.runIf(site.again)('必修 2：已經成功、使用者自己的導覽還沒定：再按不會多送一次', async () => {
    const [button, mock] = site.again!;
    await startLeaving();
    done.resolve(site.ok);
    await flushPromises();
    await click(button);
    expect(mock()).toHaveBeenCalledTimes(1);
  });

  // 結果頁的導覽也可能沒到（#622 第二輪必修 3）：被別的導覽取代不會拋錯，要看回傳值；每次都重問登入還在不在、人在哪裡
  describe.runIf(site.target !== site.at)('必修 3：結果頁還在載入', () => {
    const opening = async () => {
      const r = holdResult();
      done.resolve(site.ok);
      await flushPromises();
      expect(r.started).toBe(true);
      return r;
    };
    const bad = () => notes().filter((n) => n.message.includes('無法開啟'));

    it.each([['載入成功', (r: Pending) => r.resolve(true)], ['載入失敗', (r: Pending) => r.reject(new Error('chunk'))]] as const)('自己改去別頁，之後結果頁才%s：不帶走，補說動作成功', async (_, settle) => {
      const r = await opening();
      await router.push('/other');
      settle(r);
      await flushPromises();
      expect(at()).toBe('/other');
      expect(notes().filter((n) => n.message === site.left)).toEqual([expect.objectContaining({ timeout: 0 })]);
      expect(bad()).toEqual([]);
    });

    it('改去別頁但那次導覽被擋下，人還在原頁：照常帶去結果頁', async () => {
      const r = await opening();
      await startLeaving();
      r.resolve(true);
      await flushPromises();
      expect(at()).toBe(site.at);
      slow.resolve(false);
      await flushPromises();
      expect(at()).toBe(site.target);
      expect(notes().map((n) => n.message)).not.toContain(site.left);
    });

    it.each([['登出', ''], ['登出後同一個帳號重新登入', 'amy'], ['換帳號', 'bob']])('%s後才載入失敗：上一次登入的名稱不帶到這次', async (_, next) => {
      const r = await opening();
      useIdentityStore().clear();
      if (next) useIdentityStore().setSession(next);
      notified.mockClear();
      created.mockClear();
      r.reject(new Error('chunk'));
      await flushPromises();
      expect(notes()).toEqual([]);
    });
  });

  it.runIf(site.close).each([['成功', true], ['失敗', false]] as const)('必修 12：送出後自己關掉對話框，%s：不換頁，結果用通知說', async (_, ok) => {
    await site.close!();
    if (ok) done.resolve(site.ok); else fail(500);
    await flushPromises();
    expect(at()).toBe(site.at);
    expect(notes()).toEqual([expect.objectContaining({ message: ok ? site.left : site.failed, timeout: 0 })]);
  });
});
