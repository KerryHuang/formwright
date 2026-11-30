import { QueryClient } from '@tanstack/vue-query';
import { flushPromises } from '@vue/test-utils';
import { describe, expect, it, vi } from 'vitest';
import { enqueueModuleSave, queuedModuleKeys } from './module-save-queue';

function deferred() {
  let resolve!: () => void;
  let reject!: (e: unknown) => void;
  const promise = new Promise<void>((r, j) => { resolve = r; reject = j; });
  return { promise, resolve, reject };
}

describe('module-save-queue（#162）', () => {
  it('同一模組一次送一個；最後一筆完成才移除鍵', async () => {
    const qc = new QueryClient();
    const first = deferred();
    const second = deferred();
    const sendSecond = vi.fn(() => second.promise);
    void enqueueModuleSave(qc, 'm', () => first.promise);
    void enqueueModuleSave(qc, 'm', sendSecond);
    await flushPromises();
    expect(sendSecond).not.toHaveBeenCalled();
    first.resolve();
    await flushPromises();
    expect(sendSecond).toHaveBeenCalledTimes(1);
    expect(queuedModuleKeys(qc)).toEqual(['m']); // 後面還有一筆，不能被前一筆的清理刪掉
    const third = vi.fn(() => Promise.resolve());
    void enqueueModuleSave(qc, 'm', third);
    await flushPromises();
    expect(third).not.toHaveBeenCalled();
    second.resolve();
    await flushPromises();
    expect(third).toHaveBeenCalledTimes(1);
    expect(queuedModuleKeys(qc)).toEqual([]);
  });

  it('失敗也移除鍵、錯誤照樣丟給呼叫端；別的模組不受影響', async () => {
    const qc = new QueryClient();
    const failing = deferred();
    const sent = enqueueModuleSave(qc, 'm', () => failing.promise);
    const rejected = expect(sent).rejects.toThrow('x');
    void enqueueModuleSave(qc, 'n', () => new Promise(() => {}));
    failing.reject(new Error('x'));
    await rejected;
    await flushPromises();
    expect(queuedModuleKeys(qc)).toEqual(['n']);
  });
});
