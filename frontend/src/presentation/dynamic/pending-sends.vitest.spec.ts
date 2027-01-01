import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import { nextTick } from 'vue';
import { beforeEach, describe, expect, it } from 'vitest';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useSends } from './pending-sends';

// 進行中的送出與冪等鍵（#622 第二輪必修 1、2 與既有 1）；各送出點的整合測試在 record-leave、send-and-leave
let qc: QueryClient;
function use(client = qc) {
  let sends!: ReturnType<typeof useSends>;
  const w = mount({ setup() { sends = useSends(); return () => String(sends.sending('edit:5')); } }, { global: { plugins: [[VueQueryPlugin, { queryClient: client }]] } });
  return { w, ...sends };
}
/** 送一次、沒成功就結束，回傳用的鍵。 */
const fail = (s: ReturnType<typeof useSends>, scope: string, content: unknown, status = 0) => {
  const send = s.begin(scope, content)!;
  send.rejected(status);
  send.end();
  return send.key;
};
beforeEach(() => {
  setActivePinia(createPinia());
  useIdentityStore().setSession('amy');
  qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
});

describe('useSends', () => {
  it('同一個來源還在送就不能再送，換一個元件也一樣；別的來源不受影響；結束後畫面跟著解除', async () => {
    const a = use();
    const send = a.begin('edit:5', 1)!;
    const b = use();
    expect(b.begin('edit:5', 2)).toBeUndefined();
    expect(b.w.text()).toBe('true');
    expect(b.sending('edit:6')).toBe(false);
    expect(b.begin('edit:6', 1)).toBeDefined();
    send.end();
    await nextTick();
    expect(b.w.text()).toBe('false');
    expect(b.begin('edit:5', 2)).toBeDefined();
  });

  it('沒成功：內容相同沿用同一把鍵、不同就換、改回來用原來那把；422 只淘汰那份內容的鍵', () => {
    const s = use();
    const one = fail(s, 'edit:5', { v: 1 });
    expect(one).toMatch(/^[A-Za-z0-9_-]{8,64}$/);
    const two = fail(s, 'edit:5', { v: 2 });
    expect(two).not.toBe(one);
    expect(fail(s, 'edit:5', { v: 1 }, 422)).toBe(one);
    expect(fail(s, 'edit:5', { v: 1 })).not.toBe(one);
    expect(fail(s, 'edit:5', { v: 2 })).toBe(two);
    expect(fail(s, 'edit:6', { v: 2 })).not.toBe(two);
  });

  it('成功之後，同樣的內容也是新的一次', () => {
    const s = use();
    const one = fail(s, 'copy:5', null);
    const send = s.begin('copy:5', null)!;
    expect(send.key).toBe(one);
    send.succeeded();
    send.end();
    expect(fail(s, 'copy:5', null)).not.toBe(one);
  });

  it('登出後同一個帳號重新登入：上一次登入還在送的不擋這一次，鍵也不沿用', () => {
    const before = use();
    const old = before.begin('edit:5', 1)!;
    useIdentityStore().clear();
    useIdentityStore().setSession('amy');
    const now = use();
    expect(now.sending('edit:5')).toBe(false);
    const send = now.begin('edit:5', 1)!;
    expect(send.key).not.toBe(old.key);
    old.end(); // 上一次的結束不解除這一次的登記
    expect(now.sending('edit:5')).toBe(true);
  });
});
