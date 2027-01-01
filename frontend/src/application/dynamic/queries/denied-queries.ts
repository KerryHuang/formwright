import { hashKey, useQueryClient, type QueryClient, type QueryKey, type QueryMeta } from '@tanstack/vue-query';
import { computed, ref, shallowReactive, toValue, watch, type ComputedRef, type Ref } from 'vue';
import { isForbidden, type ApiError } from 'src/services/api/http';

/**
 * 讀取權限的結論（#630）：收到 403 就是無權限，維持到同一範圍再次讀取成功，或這次登入結束。
 * 只看最後一次錯誤的話，403 之後遇到 500、503 或斷線，畫面會把先前快取的內容放回來。
 * 同一範圍有好幾個請求時以較晚送出的為準；取消、其他錯誤、程式自己寫進快取都不改變結論。
 */
interface Access {
  denied: Set<string>;
  /** 讀到過、後來回 404 的單筆（#634）：看不到或已不存在，和 `denied` 一樣維持到同一筆再次讀到，或這次登入結束。首次載入就 404 的不算。 */
  gone: Set<string>;
  /** 每個範圍被拒（403）或讀到過又看不到（404）的次數：對話框用它認出「這一次」被拒，而不是看先前留下的結論。 */
  losses: Map<string, number>;
  /** 其中被拒（403）的次數。 */
  refusals: Map<string, number>;
  /** 送出一個請求，回傳它的順序。 */
  send: () => number;
  settle: (id: string, order: number, allowed: boolean) => void;
}
interface KeyedQuery { queryKey: QueryKey; meta: QueryMeta | undefined }
type KeepPrevious = <T>(prev: T | undefined, prevQuery: KeyedQuery | undefined) => T | undefined;

/** 權限由查詢鍵的前幾段決定時（`meta.deniedScope`，例如清單＋模組），頁碼與篩選不同的查詢算同一個範圍。 */
const scopeId = (key: QueryKey, scope: unknown) => hashKey(typeof scope === 'number' ? key.slice(0, scope) : key);
const idOf = (q: KeyedQuery) => scopeId(q.queryKey, q.meta?.deniedScope);

const accessByCache = new WeakMap<object, Access>();
const SESSION = ['read-access-session'];

function accessOf(qc: QueryClient): Access {
  const cache = qc.getQueryCache();
  const known = accessByCache.get(cache);
  if (known) return known;

  const denied = shallowReactive(new Set(cache.getAll().filter((q) => isForbidden(q.state.error)).map(idOf)));
  const settled = new Map<string, number>();
  const notFound = (error: unknown) => (error as ApiError | null)?.status === 404;
  const gone = shallowReactive(new Set(cache.getAll().filter((q) => notFound(q.state.error) && q.state.data !== undefined).map(idOf)));
  const settledGone = new Map<string, number>();
  const losses = shallowReactive(new Map<string, number>());
  const refusals = new Map<string, number>();
  const add = (counts: Map<string, number>, id: string) => counts.set(id, (counts.get(id) ?? 0) + 1);
  /** 伺服器真的給過內容的查詢（程式自己寫進快取的不算）。 */
  const read = new WeakSet<object>(cache.getAll().filter((q) => q.state.data !== undefined));
  /** 每個查詢目前在等的是第幾個請求；重抓取代還在路上的請求時也會再發一次 fetch 事件。 */
  const sent = new WeakMap<object, number>();
  let last = 0;
  let sessionStart = 0;
  const access: Access = {
    denied,
    gone,
    losses,
    refusals,
    send: () => ++last,
    settle(id, order, allowed) {
      if (order < (settled.get(id) ?? sessionStart)) return;
      settled.set(id, order);
      if (allowed) denied.delete(id);
      else {
        denied.add(id);
        add(refusals, id);
        add(losses, id);
      }
    },
  };
  const settleGone = (id: string, order: number, found: boolean, known: boolean) => {
    if (order < (settledGone.get(id) ?? sessionStart)) return;
    settledGone.set(id, order);
    if (found) gone.delete(id);
    else if (known || gone.has(id)) {
      gone.add(id);
      add(losses, id);
    }
  };
  accessByCache.set(cache, access);

  // 一筆不會被回收的空查詢，只有整份快取清掉（登出、換帳號）時才會消失：用它分辨「這次登入結束」與一般回收
  const markSession = () => cache.build(qc, { queryKey: SESSION, gcTime: Infinity });
  let session = markSession();
  // 訂閱跟著快取活，不隨頁面收掉：沒有頁面在看的時候收到的結果也要算
  cache.subscribe(({ type, query, ...event }) => {
    if (type === 'removed') {
      if (query === session) {
        denied.clear();
        settled.clear();
        gone.clear();
        settledGone.clear();
        losses.clear();
        refusals.clear();
        sessionStart = last + 1;   // 上一次登入送出的請求晚到也不算
        session = markSession();
      } else {
        // 沒被拒的範圍，快取都回收後順序就用不到了；被拒的要留著
        const id = idOf(query);
        const unused = !cache.getAll().some((q) => idOf(q) === id);
        if (unused && !denied.has(id)) settled.delete(id);
        if (unused && !gone.has(id)) settledGone.delete(id);
      }
      return;
    }
    if (type !== 'updated') return;
    const { action } = event as { action: { type: string; error?: unknown; manual?: boolean } };
    const order = () => sent.get(query) ?? sessionStart;
    if (action.type === 'fetch') sent.set(query, access.send());
    else if (action.type === 'error' && isForbidden(action.error)) access.settle(idOf(query), order(), false);
    else if (action.type === 'error' && notFound(action.error)) settleGone(idOf(query), order(), false, read.has(query));
    // manual 是程式自己寫進快取，不是伺服器答應讀取
    else if (action.type === 'success' && !action.manual) {
      read.add(query);
      access.settle(idOf(query), order(), true);
      settleGone(idOf(query), order(), true, true);
    }
  });
  return access;
}

interface Reach { forbidden: ComputedRef<boolean>; gone: ComputedRef<boolean>; losses: Ref<number> }

/**
 * 查詢加上 `forbidden`：被拒絕過、還沒再次成功。用查詢結果判斷要不要顯示內容的畫面一律看它，不看 `error`。
 * `use` 的第二個參數給 `placeholderData`：換頁、換篩選時先墊上一份，只墊同一範圍的，所以來源被拒時 `forbidden` 也會同時成立。
 * `gone`：這一筆讀到過、後來看不到了（404），同樣維持到再次讀到。`losses`：這個畫面看著的期間被拒或變成看不到的次數，只增不減，給 `useDialogScope`、`useCloseWhenDenied`；
 * 換查詢鍵時不動（另一份先前累計的次數不算這次被拒），所以不同查詢的次數可以直接相加。
 * `deniedScope`：權限只看查詢鍵的前幾段時填段數；沒填就是整個鍵，換一筆、換一個模組就是另一個查詢。
 */
export function withForbidden<K extends QueryKey | ComputedRef<QueryKey>, R extends object>(
  queryKey: K, use: (options: { queryKey: K; meta: QueryMeta }, keepPrevious: ComputedRef<KeepPrevious>) => R, deniedScope?: number,
): R & Reach {
  const { denied, gone, losses } = accessOf(useQueryClient());
  const id = computed(() => scopeId((toValue(queryKey) as QueryKey).map((part) => toValue(part)), deniedScope));
  // 換範圍就換一個新函式：上一份已是墊用的、函式又沒變時，TanStack 直接沿用、不再呼叫比對（#180 複審）
  const keepPrevious = computed<KeepPrevious>(() => {
    const current = id.value;
    return (prev, prevQuery) => (prevQuery && idOf(prevQuery) === current ? prev : undefined);
  });
  const query = use({ queryKey, meta: deniedScope === undefined ? {} : { deniedScope } }, keepPrevious);
  const seen = ref(0);
  watch([id, () => losses.get(id.value) ?? 0], ([now, count], [before, previous]) => { if (now === before && count > previous) seen.value += count - previous; }, { flush: 'sync' });
  return { ...query, forbidden: computed(() => denied.has(id.value)), gone: computed(() => gone.has(id.value)), losses: seen };
}

/**
 * 當選單、名單、預覽、單筆詳細用的查詢：被拒（403）或讀到過又看不到（404）之後 `data` 就是沒有，和還沒讀到一樣，用它的地方不必各自再判斷一次（#634）。
 * 整頁內容用 `withForbidden`，才分得出「無權限」和「載入失敗」。
 */
export function hideDenied<K extends QueryKey | ComputedRef<QueryKey>, R extends { data: Ref<unknown> }>(
  queryKey: K, use: (options: { queryKey: K; meta: QueryMeta }, keepPrevious: ComputedRef<KeepPrevious>) => R, deniedScope?: number,
): Omit<R, 'data'> & { data: ComputedRef<R['data']['value'] | undefined> } & Reach {
  const query = withForbidden(queryKey, use, deniedScope);
  return { ...query, data: computed(() => (query.forbidden.value || query.gone.value ? undefined : query.data.value)) };
}

/** 一次查好幾份、不能各自包 `hideDenied` 的地方（`useQueries`）：問某個查詢鍵現在是不是無權限。鍵要和別處同一份查詢一致。 */
export function useDeniedKey(): (queryKey: QueryKey) => boolean {
  const { denied } = accessOf(useQueryClient());
  return (queryKey) => denied.has(hashKey(queryKey));
}

/**
 * 送出時記下來源（查詢鍵，要和查詢自己的一致），之後問它在這中間是不是失去過讀取權：被拒，或讀到過又看不到，恢復了也算。
 * `deleted`：這次就是把它刪掉，之後的 404 是正常結果，只看有沒有被拒。
 */
export function useReadLoss(): (keys: QueryKey[]) => (deleted?: boolean) => boolean {
  const { denied, gone, losses, refusals } = accessOf(useQueryClient());
  return (keys) => {
    const sources = keys.map(hashKey).map((id) => ({ id, losses: losses.get(id) ?? 0, refusals: refusals.get(id) ?? 0 }));
    return (deleted = false) => sources.some((s) => denied.has(s.id) || (refusals.get(s.id) ?? 0) > s.refusals
      || (!deleted && (gone.has(s.id) || (losses.get(s.id) ?? 0) > s.losses)));
  };
}

/** 不進查詢快取的請求（清單的「載入更多」）：結果算進 `scope` 那份清單，`scope` 是清單查詢鍵決定權限的那幾段。 */
export function useScopedRequest() {
  const access = accessOf(useQueryClient());
  return async <T>(scope: QueryKey, request: () => Promise<T>): Promise<T> => {
    const order = access.send();
    try {
      const result = await request();
      access.settle(hashKey(scope), order, true);
      return result;
    } catch (e) {
      if (isForbidden(e)) access.settle(hashKey(scope), order, false);
      throw e;
    }
  };
}
