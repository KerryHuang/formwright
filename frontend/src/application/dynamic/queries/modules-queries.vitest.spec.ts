import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { createApp } from 'vue';
import { describe, expect, it, vi } from 'vitest';
import { useDesignerMutation } from './modules-queries';

describe('useDesignerMutation', () => {
  it('invalidates all schemas, since a detail module change affects its header schema', async () => {
    const qc = new QueryClient();
    const spy = vi.spyOn(qc, 'invalidateQueries');
    let mutation!: ReturnType<typeof useDesignerMutation<string, void>>;
    createApp({ setup: () => { mutation = useDesignerMutation(async () => undefined, (k: string) => k); return () => null; } })
      .use(VueQueryPlugin, { queryClient: qc }).mount(document.createElement('div'));
    await mutation.mutateAsync('line');
    const keys = spy.mock.calls.map((c) => (c[0] as { queryKey?: unknown[] }).queryKey);
    expect(keys).toContainEqual(['schema']);
    expect(keys).not.toContainEqual(['schema', 'line']);
    expect(keys).toContainEqual(['module', 'line']);
  });

  // 設計頁、欄位與選項編輯都把模組鍵寫成「讀目前的 props」，元件又在模組間沿用
  it('既有 1（#612 審查）：送出途中換到另一個模組，作廢的是送出的那個', async () => {
    const qc = new QueryClient();
    const spy = vi.spyOn(qc, 'invalidateQueries');
    let current = 'a';
    let done!: () => void;
    let mutation!: ReturnType<typeof useDesignerMutation<void, void>>;
    createApp({ setup: () => { mutation = useDesignerMutation(() => new Promise<void>((r) => { done = r; }), () => current); return () => null; } })
      .use(VueQueryPlugin, { queryClient: qc }).mount(document.createElement('div'));
    const sent = mutation.mutateAsync();
    await vi.waitFor(() => expect(done).toBeDefined());
    current = 'b';
    done();
    await sent;
    const keys = spy.mock.calls.map((c) => JSON.stringify((c[0] as { queryKey?: unknown[] }).queryKey));
    expect(keys).toEqual(expect.arrayContaining(['["module","a"]', '["views","a"]', '["records","a"]']));
    expect(keys.filter((k) => k.includes('"b"'))).toEqual([]);
  });
});
