import { useQueryClient, type QueryClient } from '@tanstack/vue-query';
import { shallowReactive } from 'vue';
import { newIdempotencyKey } from 'src/services/api/idempotency';
import { useSameSession } from 'src/stores/session-notices';

// 進行中的送出按「動作＋來源」登記（#622 第二輪），不跟著元件走：離開再回來、換到另一筆又換回來，都看得到還在送、不會再送一次。
// 冪等鍵跟著實際送出的內容：結果不明時重送相同內容沿用同一把（伺服器回放第一次的結果），內容不同就是另一個請求。

interface Store { same: () => boolean; running: Set<string>; keys: Map<string, Map<string, string>> }
const stores = new WeakMap<QueryClient, Store>();

/** 在元件 setup 呼叫。登記只屬於這次登入。 */
export function useSends() {
  const qc = useQueryClient();
  const same = useSameSession();
  let found = stores.get(qc);
  if (!found?.same()) stores.set(qc, found = { same, running: shallowReactive(new Set<string>()), keys: new Map() });
  const { running, keys } = found;
  return {
    sending: (scope: string) => running.has(scope),
    /**
     * 從按下開始登記；同一個來源還在送就回 undefined，呼叫端什麼都不做。
     * `content` 是實際送出的內容（含版本）。導頁或通知處理完要呼叫 `end()`。
     */
    begin(scope: string, content: unknown) {
      if (running.has(scope)) return undefined;
      running.add(scope);
      const text = JSON.stringify(content);
      const mine = keys.get(scope) ?? new Map<string, string>();
      keys.set(scope, mine);
      const key = mine.get(text) ?? newIdempotencyKey();
      mine.set(text, key);
      return {
        key,
        /** 成功：這個來源的鍵全部作廢，之後再送是新的一次。 */
        succeeded: () => { keys.delete(scope); },
        /** 422：這把鍵用過在別的內容。 */
        rejected: (status: number) => { if (status === 422) mine.delete(text); },
        end: () => { running.delete(scope); },
      };
    },
  };
}
