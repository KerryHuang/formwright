import type { QueryClient } from '@tanstack/vue-query';

/** 掛載時沒有把 QueryClient 傳出來的測試，從元件取得同一個（要重抓查詢時用）。 */
export const queryClientOf = (w: { vm: unknown }) =>
  (w.vm as { $: { appContext: { provides: Record<string, unknown> } } }).$.appContext.provides.VUE_QUERY_CLIENT as QueryClient;
