import { QueryClient, useQuery, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { ref, type Ref } from 'vue';
import { useKeepPreviousAllowed, withForbidden } from './denied-queries';

const DENIED = { status: 403 };
const DOWN = { status: 503 };
let qc: QueryClient;
let read: (id: number) => Promise<string>;

/** 掛一個讀第 id 筆的畫面；`scope`：權限只看查詢鍵前幾段。 */
function view(id: Ref<number> = ref(1), scope?: number) {
  let q!: ReturnType<typeof use>;
  const use = () => {
    const keep = useKeepPreviousAllowed();
    return withForbidden(['thing', id], (o) => useQuery({ ...o, queryFn: () => read(id.value), placeholderData: keep }), scope);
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

  it('沒被拒絕的那一筆照舊墊著，換頁不閃', async () => {
    const id = ref(1);
    const { q } = view(id);
    await flushPromises();
    read = () => new Promise(() => {});
    id.value = 2;
    await flushPromises();
    expect(q.data.value).toBe('內容 1');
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
