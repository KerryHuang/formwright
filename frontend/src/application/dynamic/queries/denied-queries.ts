import { hashKey, useQueryClient, type QueryCache, type QueryClient, type QueryKey, type QueryMeta } from '@tanstack/vue-query';
import { computed, shallowReactive, toValue, type ComputedRef } from 'vue';
import { isForbidden } from 'src/services/api/http';

/**
 * 被拒絕過的查詢（#630）：收到 403 就記下來，同一個查詢再次讀取成功才拿掉。
 * 只看最後一次錯誤的話，403 之後遇到 500、503 或斷線，畫面會把先前快取的內容放回來。
 * 記在查詢快取旁邊：離開再回來算數；登出、換帳號清掉快取時一起歸零。
 */
const deniedOf = new WeakMap<QueryCache, Set<string>>();

interface KeyedQuery { queryKey: QueryKey; meta: QueryMeta | undefined }

/** 權限由查詢鍵的前幾段決定時（`meta.deniedScope`，例如清單＋模組），頁碼與篩選不同的查詢算同一個。 */
const scopeId = (key: QueryKey, scope: unknown) => hashKey(typeof scope === 'number' ? key.slice(0, scope) : key);
const idOf = (q: KeyedQuery) => scopeId(q.queryKey, q.meta?.deniedScope);

function deniedSet(qc: QueryClient): Set<string> {
  const cache = qc.getQueryCache();
  const known = deniedOf.get(cache);
  if (known) return known;
  const denied = shallowReactive(new Set(cache.getAll().filter((q) => isForbidden(q.state.error)).map(idOf)));
  deniedOf.set(cache, denied);
  // 訂閱跟著快取活，不隨頁面收掉：沒有頁面在看的時候收到的結果也要算
  cache.subscribe(({ type, query, ...event }) => {
    const id = idOf(query);
    if (type === 'removed') {
      if (!cache.getAll().some((q) => idOf(q) === id)) denied.delete(id);
      return;
    }
    if (type !== 'updated') return;
    const { action } = event as { action: { type: string; error?: unknown; manual?: boolean } };
    if (action.type === 'error' && isForbidden(action.error)) denied.add(id);
    // manual 是程式自己寫進快取，不是伺服器答應讀取
    else if (action.type === 'success' && !action.manual) denied.delete(id);
  });
  return denied;
}

/**
 * 查詢加上 `forbidden`：被拒絕過、還沒再次成功。用查詢結果判斷要不要顯示內容的畫面一律看它，不看 `error`。
 * `deniedScope`：權限只看查詢鍵的前幾段時填段數；沒填就是整個鍵，換一筆、換一個模組就是另一個查詢。
 */
export function withForbidden<K extends QueryKey | ComputedRef<QueryKey>, R extends object>(
  queryKey: K, use: (options: { queryKey: K; meta: QueryMeta }) => R, deniedScope?: number,
): R & { forbidden: ComputedRef<boolean> } {
  const denied = deniedSet(useQueryClient());
  const query = use({ queryKey, meta: deniedScope === undefined ? {} : { deniedScope } });
  return { ...query, forbidden: computed(() => denied.has(scopeId((toValue(queryKey) as QueryKey).map((part) => toValue(part)), deniedScope))) };
}

/** 同 keepPreviousData，但被拒絕的那一份不拿來墊。 */
export function useKeepPreviousAllowed() {
  const denied = deniedSet(useQueryClient());
  return <T>(prev: T | undefined, prevQuery: KeyedQuery | undefined) => (prevQuery && denied.has(idOf(prevQuery)) ? undefined : prev);
}
