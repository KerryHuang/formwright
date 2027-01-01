import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import RecordLedger from './RecordLedger.vue';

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
vi.mock('src/services/api/dynamic-api', () => ({ dynamicApi: { getRecordLedger: vi.fn(), reverseRecord: vi.fn() } }));
const api = vi.mocked(dynamicApi);

describe('RecordLedger 送出後立刻離開 (#612)', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    api.getRecordLedger.mockResolvedValue({ reversible: true } as never);
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  afterEach(() => { document.body.innerHTML = ''; });

  type Pending = { resolve: (r: unknown) => void; reject: (e: unknown) => void };
  const OK = { id: 99, moduleKey: 'stock', title: 'IN-2' };
  const q = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`)!;

  async function leaveWhileReversing(unmount = true) {
    let done!: Pending;
    api.reverseRecord.mockImplementation(() => new Promise((resolve, reject) => { done = { resolve, reject }; }) as never);
    const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/:p(.*)*', component: { render: () => null } }] });
    await router.push('/dynamic/stock/5');
    const pinia = createPinia();
    setActivePinia(pinia);
    const client = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    client.setQueryData(['record', 5], { id: 5, title: 'IN-1' });
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const w = mount(RecordLedger, {
      props: { recordId: 5, moduleKey: 'stock' }, attachTo: document.body,
      global: { plugins: [[quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], pinia, router, i18n, [VueQueryPlugin, { queryClient: client }]] },
    });
    await flushPromises();
    q('reverse-open').click();
    await flushPromises();
    q('reverse-confirm').click();
    await flushPromises();
    await router.push('/dynamic/stock/6');
    if (unmount) w.unmount();
    else await w.setProps({ recordId: 6 });
    await flushPromises();
    const push = vi.spyOn(router, 'push');
    return { done, push, w, client, router, failLatest: () => done.reject(Object.assign(new Error('x'), { status: 0 })) };
  }
  /** 在目前這筆開確認框並送出。 */
  const reverseAgain = async () => {
    await vi.waitFor(() => expect(q('reverse-dialog')).toBeNull());
    q('reverse-open').click();
    await flushPromises();
    q('reverse-confirm').click();
    await flushPromises();
    const [id, , key] = api.reverseRecord.mock.calls.at(-1)!;
    return { id, key };
  };
  const only = () => {
    expect(notified).toHaveBeenCalledTimes(1);
    return notified.mock.calls[0]![0] as { type: string; message: string; caption?: string; timeout: number };
  };

  it.each([true, false])('成功（元件卸載 %s）：停在目前頁面，通知說是哪一筆、建出什麼', async (unmount) => {
    const { done, push, w } = await leaveWhileReversing(unmount);
    // 沿用的元件已經指到另一筆：確認框要收掉
    await vi.waitFor(() => expect(document.body.querySelector('[data-testid="reverse-dialog"]')).toBeNull());
    done.resolve(OK);
    await flushPromises();
    expect(push).not.toHaveBeenCalled();
    const note = only();
    expect(note).toMatchObject({ type: 'positive', timeout: 0 });
    expect(note.message).toBe('「IN-1」已建立沖銷紀錄');
    expect(note.caption).toBe('IN-2');
    if (!unmount) w.unmount();
  });

  it.each([409, 500])('失敗 %s：通知說是哪一筆沒沖銷與原因，不重抓別筆', async (status) => {
    const { done, w } = await leaveWhileReversing(false);
    const calls = api.getRecordLedger.mock.calls.length;
    done.reject(Object.assign(new Error('這筆紀錄剛被別人沖銷'), { status }));
    await flushPromises();
    const note = only();
    expect(note).toMatchObject({ type: 'negative', timeout: 0 });
    expect(note.message).toBe('「IN-1」的沖銷沒有成功');
    expect(note.caption).toBe('這筆紀錄剛被別人沖銷');
    expect(api.getRecordLedger.mock.calls.length).toBe(calls);
    w.unmount();
  });

  // 冪等鍵綁定來源記錄：元件在記錄間沿用，離開後才失敗的那次也要照規則換鍵
  it.each([
    ['422（鍵用在別的內容）：換新鍵', 422, false],
    ['斷線：沿用同一把，重送只生效一次', 0, true],
  ])('必修 9：離開後 %s；別筆不共用', async (_, status, same) => {
    const { done, w, router, failLatest } = await leaveWhileReversing(false);
    const first = api.reverseRecord.mock.calls[0]![2];
    done.reject(Object.assign(new Error('x'), { status }));
    await flushPromises();
    const other = await reverseAgain();
    expect(other.id).toBe(6);
    expect(other.key).not.toBe(first);
    await router.push('/dynamic/stock/5');
    await w.setProps({ recordId: 5 });
    // 前一筆的送出按鈕還在等，先讓它結束
    failLatest();
    await flushPromises();
    const again = await reverseAgain();
    expect(again.id).toBe(5);
    expect(again.key === first).toBe(same);
    w.unmount();
  });

  it.each([[409, true], [403, true], [404, true], [500, false]])('必修 9：離開後 %s，送出的那一筆要重抓：%s', async (status, stale) => {
    const { done, w, client } = await leaveWhileReversing(false);
    done.reject(Object.assign(new Error('x'), { status }));
    await flushPromises();
    expect(client.getQueryState(['record-ledger', 5])!.isInvalidated).toBe(stale);
    expect(client.getQueryState(['record-ledger', 6])!.isInvalidated).toBe(false);
    w.unmount();
  });

  it.each([
    ['登出或 401 後', false],
    ['換帳號後', true],
  ])('%s：不顯示', async (_, again) => {
    for (const ok of [true, false]) {
      const { done } = await leaveWhileReversing();
      useIdentityStore().clear();
      if (again) useIdentityStore().setSession('bob');
      if (ok) done.resolve(OK);
      else done.reject(Object.assign(new Error('x'), { status: 401 }));
      await flushPromises();
      document.body.innerHTML = '';
    }
    expect(notified).not.toHaveBeenCalled();
  });
});
