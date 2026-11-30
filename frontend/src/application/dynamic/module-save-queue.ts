import type { QueryClient } from '@tanstack/vue-query';

// 跟著 QueryClient 而不是頁面元件：離頁再進來時，新的存檔仍排在還沒送完的後面，舊值不會晚到蓋回新值（#162）
const queues = new WeakMap<QueryClient, Map<string, Promise<unknown>>>();

/** 同一模組一次送一個：`send` 排在這個模組還沒結束的存檔後面，前一個成敗都照送。 */
export function enqueueModuleSave<T>(qc: QueryClient, moduleKey: string, send: () => Promise<T>): Promise<T> {
  const byKey = queues.get(qc) ?? new Map<string, Promise<unknown>>();
  queues.set(qc, byKey);
  const sent = (byKey.get(moduleKey) ?? Promise.resolve()).then(send);
  byKey.set(moduleKey, sent.catch(() => {}));
  return sent;
}
