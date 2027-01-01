import { QueryClient, useQuery, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { ref, type Ref } from 'vue';
import { hideDenied, useScopedRequest, withForbidden } from './denied-queries';

const DENIED = { status: 403 };
const DOWN = { status: 503 };
const GONE = { status: 404 };
let qc: QueryClient;
let read: (id: number) => Promise<string>;

/** 掛一個讀第 id 筆的畫面；`scope`：權限只看查詢鍵前幾段。 */
function view(id: Ref<number> = ref(1), scope?: number, enabled: Ref<boolean> = ref(true)) {
  let q!: ReturnType<typeof use>;
  const use = () => {
    // 從查詢鍵拿是第幾筆：重抓的可能不是畫面上這一筆
    return withForbidden(['thing', id], (o, keepPrevious) => useQuery({ ...o, queryFn: ({ queryKey }) => read(queryKey[1] as number), placeholderData: keepPrevious, enabled }), scope);
  };
  const w = mount({ setup() { q = use(); return () => null; } }, { global: { plugins: [[VueQueryPlugin, { queryClient: qc }]] } });
  return { w, q };
}
const answer = async (result: unknown, ok = false) => {
  read = () => (ok ? Promise.resolve(result as string) : Promise.reject(result));
  await qc.refetchQueries();
  await flushPromises();
};

describe('withForbidden：被拒絕過就維持無權限', () => {
  beforeEach(async () => {
    qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    read = (id) => Promise.resolve(`內容 ${id}`);
  });

  it('403 之後又失敗、畫面收掉再掛回來都維持；再次讀取成功才恢復', async () => {
    const { w, q } = view();
    await flushPromises();
    expect(q.forbidden.value).toBe(false);
    await answer(DOWN);
    expect(q.forbidden.value).toBe(false);
    await answer(DENIED);
    expect(q.forbidden.value).toBe(true);
    await answer(DOWN);
    expect(q.forbidden.value).toBe(true);
    w.unmount();
    const again = view().q;
    expect(again.forbidden.value).toBe(true);
    await answer('新內容', true);
    expect(again.forbidden.value).toBe(false);
  });

  it('沒有畫面在看時收到的 403 也算', async () => {
    view().w.unmount();
    await flushPromises();
    await qc.fetchQuery({ queryKey: ['thing', 1], queryFn: () => Promise.reject(DENIED) }).catch(() => undefined);
    await qc.fetchQuery({ queryKey: ['thing', 1], queryFn: () => Promise.reject(DOWN) }).catch(() => undefined);
    expect(view().q.forbidden.value).toBe(true);
  });

  it('第一次使用之前就留在快取裡的 403 也算', async () => {
    await qc.fetchQuery({ queryKey: ['thing', 1], queryFn: () => Promise.reject(DENIED) }).catch(() => undefined);
    expect(view().q.forbidden.value).toBe(true);
  });

  it('程式自己寫進快取不算讀取成功', async () => {
    const { q } = view();
    await flushPromises();
    await answer(DENIED);
    qc.setQueryData(['thing', 1], '自己寫的');
    await flushPromises();
    expect(q.forbidden.value).toBe(true);
  });

  it('換到另一筆是另一個查詢：不沿用，也不拿被拒絕的那一筆墊著；換回來還是無權限', async () => {
    const id = ref(1);
    const { q } = view(id);
    await flushPromises();
    await answer(DENIED);
    read = () => new Promise(() => {});
    id.value = 2;
    await flushPromises();
    expect(q.forbidden.value).toBe(false);
    expect(q.data.value).toBeUndefined();
    id.value = 1;
    await flushPromises();
    expect(q.forbidden.value).toBe(true);
  });

  it('deniedScope：同一份清單任何一頁被拒就全部算，任何一頁成功就恢復', async () => {
    const id = ref(1);
    const { q } = view(id, 1);
    await flushPromises();
    id.value = 2;
    await flushPromises();
    read = () => Promise.reject(DENIED);
    await qc.refetchQueries({ queryKey: ['thing', 2] });
    expect(q.forbidden.value).toBe(true);
    read = () => new Promise(() => {});
    id.value = 1;
    await flushPromises();
    qc.removeQueries({ queryKey: ['thing', 2], exact: true });
    await flushPromises();
    expect(q.forbidden.value, '還有同一份清單的快取').toBe(true);
    await answer('新內容', true);
    expect(q.forbidden.value).toBe(false);
  });

  it('清掉快取（登出、換帳號）就歸零；清掉之前送出的請求晚到的 403 不算', async () => {
    const first = view();
    await flushPromises();
    await answer(DENIED);
    first.w.unmount();
    let reject = (_: unknown) => {};
    read = () => new Promise((_resolve, r) => { reject = r; });
    const old = qc.getQueryCache().find({ queryKey: ['thing', 1] })!;
    void old.fetch().catch(() => undefined);
    await flushPromises();
    qc.clear();
    read = (id) => Promise.resolve(`新帳號 ${id}`);
    const { q } = view();
    expect(q.forbidden.value).toBe(false);
    reject(DENIED);
    await flushPromises();
    expect(q.forbidden.value).toBe(false);
    expect(q.data.value).toBe('新帳號 1');
  });

  it('兩個 QueryClient 互不影響', async () => {
    view();
    await flushPromises();
    await answer(DENIED);
    qc = new QueryClient();
    read = vi.fn(() => Promise.resolve('x'));
    expect(view().q.forbidden.value).toBe(false);
  });
});

interface Sent { id: number; ok: (v: string) => void; fail: (e: unknown) => void }
/** 之後送出的請求都停著，由案例決定誰先回、回什麼。 */
function holdRequests(): Sent[] {
  const sent: Sent[] = [];
  read = (id) => new Promise((ok, fail) => { sent.push({ id, ok, fail }); });
  return sent;
}

describe('withForbidden：同一範圍以較晚送出的請求為準', () => {
  beforeEach(() => {
    qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    read = (id) => Promise.resolve(`內容 ${id}`);
  });
  afterEach(() => vi.useRealTimers());

  /** 第 1 頁先送出、換到第 2 頁再送出，兩個請求都還在路上。 */
  async function twoInFlight() {
    const id = ref(1);
    const { q } = view(id, 1);
    await flushPromises();
    id.value = 2;
    await flushPromises();
    const sent = holdRequests();
    void qc.refetchQueries({ queryKey: ['thing', 1] });
    void qc.refetchQueries({ queryKey: ['thing', 2] });
    expect(sent.map((x) => x.id)).toEqual([1, 2]);
    return { q, id, first: sent[0]!, second: sent[1]!, sent };
  }

  it('後送的先回 403，先送的晚到成功：還是無權限', async () => {
    const { q, first, second } = await twoInFlight();
    second.fail(DENIED);
    await flushPromises();
    expect(q.forbidden.value).toBe(true);
    first.ok('晚到');
    await flushPromises();
    expect(q.forbidden.value).toBe(true);
  });

  it('後送的先回成功，先送的晚到 403：不鎖', async () => {
    const { q, first, second } = await twoInFlight();
    second.ok('較新');
    await flushPromises();
    first.fail(DENIED);
    await flushPromises();
    expect(q.forbidden.value).toBe(false);
  });

  it.each([['成功：解除', true, false], ['403：鎖住', false, true]])('先送的在途中重送，重送的比另一頁晚：以重送的為準（%s）', async (_n, ok, forbidden) => {
    const { q, second, sent } = await twoInFlight();
    if (ok) second.fail(DENIED); else second.ok('較新');
    await flushPromises();
    void qc.refetchQueries({ queryKey: ['thing', 1] });
    await flushPromises();
    expect(sent).toHaveLength(3);
    if (ok) sent[2]!.ok('重送的'); else sent[2]!.fail(DENIED);
    await flushPromises();
    expect(q.forbidden.value).toBe(forbidden);
  });

  it('取消舊請求不改變結論，被取消的晚到成功也不解除', async () => {
    const { q } = view();
    await flushPromises();
    await answer(DENIED);
    const sent = holdRequests();
    void qc.refetchQueries().catch(() => undefined);
    await flushPromises();
    await qc.cancelQueries();
    expect(q.forbidden.value).toBe(true);
    sent[0]!.ok('被取消的');
    await flushPromises();
    expect(q.forbidden.value).toBe(true);
  });

  it('最後一筆快取被回收後再回來：沒有成功讀取過就還是無權限；這次登入結束才歸零', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] });
    const { w } = view();
    await vi.advanceTimersByTimeAsync(0);
    read = () => Promise.reject(DENIED);
    await qc.refetchQueries();
    w.unmount();
    await vi.advanceTimersByTimeAsync(6 * 60_000);
    expect(qc.getQueryCache().find({ queryKey: ['thing', 1] })).toBeUndefined();
    read = () => Promise.reject(DOWN);
    const again = view();
    expect(again.q.forbidden.value).toBe(true);
    await vi.advanceTimersByTimeAsync(0);
    expect(again.q.error.value).toEqual(DOWN);
    expect(again.q.forbidden.value).toBe(true);
    again.w.unmount();
    // 每一次登入結束都歸零，不只第一次
    for (let i = 0; i < 2; i++) {
      qc.clear();
      const next = view();
      expect(next.q.forbidden.value).toBe(false);
      await vi.advanceTimersByTimeAsync(0);
      read = () => Promise.reject(DENIED);
      await qc.refetchQueries();
      expect(next.q.forbidden.value).toBe(true);
      next.w.unmount();
      read = () => Promise.reject(DOWN);
    }
  });

  it('同一個查詢兩個畫面在看：一起變；其中一個收掉不影響另一個', async () => {
    const a = view();
    const b = view();
    await flushPromises();
    await answer(DENIED);
    expect([a.q.forbidden.value, b.q.forbidden.value]).toEqual([true, true]);
    a.w.unmount();
    await answer(DOWN);
    expect(b.q.forbidden.value).toBe(true);
    await answer('新內容', true);
    expect(b.q.forbidden.value).toBe(false);
  });

  it('停用期間維持；再啟用後讀取成功才恢復', async () => {
    const enabled = ref(true);
    const { q } = view(ref(1), undefined, enabled);
    await flushPromises();
    await answer(DENIED);
    enabled.value = false;
    await flushPromises();
    expect(q.forbidden.value).toBe(true);
    const sent = holdRequests();
    enabled.value = true;
    await flushPromises();
    expect(sent).toHaveLength(1);
    expect(q.forbidden.value).toBe(true);
    sent[0]!.ok('新內容');
    await flushPromises();
    expect(q.forbidden.value).toBe(false);
  });

  // 上一份已經是墊用的、比對函式又沒換時，TanStack 直接沿用，不會再問來源是誰
  it('換頁還沒回來就再換範圍：不會把墊著的舊資料一路帶過去', async () => {
    const group = ref('a');
    const page = ref(1);
    let q!: { data: Ref<string | undefined> };
    read = (id) => (id === 1 && group.value === 'a' ? Promise.resolve('甲 1') : new Promise(() => {}));
    mount({ setup() {
      q = withForbidden(['list', group, page], (o, keepPrevious) => useQuery({ ...o, queryFn: () => read(page.value), placeholderData: keepPrevious }), 2);
      return () => null;
    } }, { global: { plugins: [[VueQueryPlugin, { queryClient: qc }]] } });
    await flushPromises();
    page.value = 2;
    await flushPromises();
    expect(q.data.value).toBe('甲 1');
    group.value = 'b';
    await flushPromises();
    expect(q.data.value).toBeUndefined();
  });

  it.each([['同一範圍換頁：照舊墊著', 1, '內容 1'], ['換到另一個範圍：不墊', undefined, undefined]] as const)('墊用的舊資料只能來自同一範圍：%s', async (_n, scope, shown) => {
    const id = ref(1);
    const { q } = view(id, scope);
    await flushPromises();
    holdRequests();
    id.value = 2;
    await flushPromises();
    expect(q.data.value).toBe(shown);
  });
});

describe('useScopedRequest：不進快取的續頁請求', () => {
  beforeEach(() => {
    qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    read = (id) => Promise.resolve(`內容 ${id}`);
  });
  async function open() {
    let request!: ReturnType<typeof useScopedRequest>;
    const host = mount({ setup() { request = useScopedRequest(); return () => null; } }, { global: { plugins: [[VueQueryPlugin, { queryClient: qc }]] } });
    const { q, w } = view(ref(1), 1);
    await flushPromises();
    const fail = (e: unknown, scope = ['thing']) => request(scope, () => Promise.reject(e)).catch((x: unknown) => x);
    return { request, fail, q, w, host };
  }

  it('403 讓同一份清單無權限，錯誤照樣交回呼叫端；清單再次讀取成功才恢復', async () => {
    const { q, fail } = await open();
    expect(await fail(DENIED)).toBe(DENIED);
    expect(q.forbidden.value).toBe(true);
    await answer(DOWN);
    expect(q.forbidden.value).toBe(true);
    await answer('新內容', true);
    expect(q.forbidden.value).toBe(false);
  });

  it('其他錯誤與別份清單的 403 不影響這一份', async () => {
    const { q, fail } = await open();
    await fail(DOWN);
    await fail(DENIED, ['other']);
    expect(q.forbidden.value).toBe(false);
  });

  it('和查詢一起比先後：清單較晚送出而且成功，較早的續頁 403 不算；反過來續頁較晚成功就解除', async () => {
    const { q, request } = await open();
    let reject = (_: unknown) => {};
    const late = request(['thing'], () => new Promise((_ok, no) => { reject = no; })).catch(() => undefined);
    await answer('新內容', true);
    reject(DENIED);
    await late;
    expect(q.forbidden.value).toBe(false);
    await answer(DENIED);
    expect(q.forbidden.value).toBe(true);
    await request(['thing'], () => Promise.resolve('下一頁'));
    expect(q.forbidden.value).toBe(false);
  });

  it('登入結束前送出的，結束後才回 403 不算', async () => {
    const { request, w } = await open();
    let reject = (_: unknown) => {};
    const late = request(['thing'], () => new Promise((_ok, no) => { reject = no; })).catch(() => undefined);
    w.unmount();
    qc.clear();
    holdRequests();
    const next = view(ref(1), 1).q;
    await flushPromises();
    reject(DENIED);
    await late;
    expect(next.forbidden.value).toBe(false);
  });

  it('被拒之前送出的續頁，等清單快取都回收後才成功：還是無權限', async () => {
    const { request, w } = await open();
    let resolve = (_: unknown) => {};
    const late = request(['thing'], () => new Promise((ok) => { resolve = ok; }));
    await answer(DENIED);
    w.unmount();
    qc.removeQueries({ queryKey: ['thing'] });
    resolve('下一頁');
    await late;
    holdRequests();
    expect(view(ref(1), 1).q.forbidden.value).toBe(true);
  });
});

describe('gone：讀到過又看不到（404）的單筆維持到再次讀到（#634）', () => {
  beforeEach(() => {
    qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
    read = (id) => Promise.resolve(`內容 ${id}`);
  });
  const masked = (id = 1) => {
    let q!: ReturnType<typeof use>;
    const use = () => hideDenied(['thing', id], (o) => useQuery({ ...o, queryFn: ({ queryKey }) => read(queryKey[1] as number) }));
    const w = mount({ setup() { q = use(); return () => null; } }, { global: { plugins: [[VueQueryPlugin, { queryClient: qc }]] } });
    return { w, q };
  };

  it('404 之後又 500、離開再回來都看不到內容；再次讀到才恢復，而且不算無權限', async () => {
    const { w, q } = masked();
    await flushPromises();
    expect([q.gone.value, q.data.value]).toEqual([false, '內容 1']);
    await answer(GONE);
    expect([q.gone.value, q.forbidden.value, q.data.value]).toEqual([true, false, undefined]);
    await answer(DOWN);
    w.unmount();
    const again = masked().q;
    await flushPromises();
    expect([again.gone.value, again.data.value]).toEqual([true, undefined]);
    await answer('新內容', true);
    expect([again.gone.value, again.data.value]).toEqual([false, '新內容']);
  });

  it('第一次載入、或剛建立還沒讀到（程式自己寫進快取）的 404 不算', async () => {
    read = () => Promise.reject(GONE);
    const { q } = masked();
    await flushPromises();
    expect([q.gone.value, q.losses.value]).toEqual([false, 0]);
    qc.setQueryData(['thing', 2], '剛建立的');
    const made = masked(2).q;
    await flushPromises();
    await qc.refetchQueries();
    expect(made.error.value).toEqual(GONE);
    expect([made.gone.value, made.data.value]).toEqual([false, '剛建立的']);
  });

  it('晚到的舊 404 不蓋過較新的成功；登入結束歸零', async () => {
    const { q, w } = masked();
    await flushPromises();
    await answer(GONE);
    w.unmount();
    qc.clear();
    read = (id) => Promise.resolve(`新帳號 ${id}`);
    const next = masked().q;
    await flushPromises();
    expect([next.gone.value, next.losses.value, next.data.value]).toEqual([false, 0, '新帳號 1']);
    expect(q.gone.value).toBe(false);
  });

  it('losses：每被拒或看不到一次就加一，其他失敗與恢復都不動它', async () => {
    const { q } = masked();
    await flushPromises();
    const seen: number[] = [];
    for (const [result, ok] of [[DENIED], [DOWN], [DENIED], ['好', true], [GONE], [GONE]] as [unknown, boolean?][]) {
      await answer(result, ok);
      seen.push(q.losses.value);
    }
    expect(seen).toEqual([1, 1, 2, 2, 3, 4]);
  });
});
