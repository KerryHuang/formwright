import { flushPromises } from '@vue/test-utils';
import { describe, expect, it } from 'vitest';
import { createMemoryHistory, createRouter } from 'vue-router';
import { trackNavigation } from './pending-navigation';

const page = { render: () => null };
async function setup(guard: (path: string) => unknown) {
  const router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/old', redirect: '/a' }, { path: '/:p(.*)*', component: page }] });
  const settled = trackNavigation(router);
  await router.push('/');
  router.beforeEach((to) => guard(to.path) as never);
  const ended = () => { let done = false; void settled().then(() => { done = true; }); return () => done; };
  return { router, settled, ended };
}
const gate = () => { let open!: (v: unknown) => void; let fail!: (e: unknown) => void; const wait = new Promise((a, b) => { open = a; fail = b; }); return { wait, open, fail }; };

describe('trackNavigation：等進行中的導覽有結果 (#612)', () => {
  it('沒有導覽就不等；同一個 router 只裝一次', async () => {
    const { router, settled } = await setup(() => true);
    await settled();
    expect(trackNavigation(router)).toBe(settled);
  });

  it.each([
    ['放行', (g: ReturnType<typeof gate>) => g.open(true)],
    ['擋下', (g: ReturnType<typeof gate>) => g.open(false)],
    ['拋錯', (g: ReturnType<typeof gate>) => g.fail(new Error('x'))],
    ['轉去別頁', (g: ReturnType<typeof gate>) => g.open('/b')],
  ] as const)('導覽%s才算有結果', async (_, settle) => {
    const g = gate();
    const { router, ended } = await setup((p) => (p === '/a' ? g.wait : true));
    void router.push('/a').catch(() => {});
    await flushPromises();
    const done = ended();
    await flushPromises();
    expect(done()).toBe(false);
    settle(g);
    await flushPromises();
    expect(done()).toBe(true);
  });

  it('前一次導覽被後一次取代：等後一次', async () => {
    const a = gate();
    const b = gate();
    const { router, ended } = await setup((p) => (p === '/a' ? a.wait : p === '/b' ? b.wait : true));
    void router.push('/a');
    await flushPromises();
    void router.push('/b');
    await flushPromises();
    const done = ended();
    a.open(true);
    await flushPromises();
    expect(done()).toBe(false);
    b.open(true);
    await flushPromises();
    expect(done()).toBe(true);
    expect(router.currentRoute.value.path).toBe('/b');
  });

  it('又按回目前這頁（重複導覽）：不會一直等', async () => {
    const a = gate();
    const { router, ended } = await setup((p) => (p === '/a' ? a.wait : true));
    void router.push('/a');
    await flushPromises();
    void router.push('/');
    await flushPromises();
    const done = ended();
    a.open(true);
    await flushPromises();
    expect(done()).toBe(true);
    expect(router.currentRoute.value.path).toBe('/');
  });
});
