import type { QueryClient } from '@tanstack/vue-query';

// 跟著 QueryClient 而不是頁面元件：離頁再進來時，新的存檔仍排在還沒送完的後面，舊值不會晚到蓋回新值（#162）
const queues = new WeakMap<QueryClient, Map<string, Promise<unknown>>>();

/** 同一模組一次送一個：`send` 排在這個模組還沒結束的存檔後面，前一個成敗都照送。 */
export function enqueueModuleSave<T>(qc: QueryClient, moduleKey: string, send: () => Promise<T>): Promise<T> {
  const byKey = queues.get(qc) ?? new Map<string, Promise<unknown>>();
  queues.set(qc, byKey);
  const sent = (byKey.get(moduleKey) ?? Promise.resolve()).then(send);
  // 這個模組最後一筆結束就移除鍵；後面還排著別筆時 Map 指向的是那一筆，不動
  const tail: Promise<void> = sent.catch(() => {}).then(() => {
    if (byKey.get(moduleKey) === tail) byKey.delete(moduleKey);
  });
  byKey.set(moduleKey, tail);
  return sent;
}

/** 還有存檔沒結束的模組鍵（測試用）。 */
export const queuedModuleKeys = (qc: QueryClient): string[] => [...(queues.get(qc)?.keys() ?? [])];
