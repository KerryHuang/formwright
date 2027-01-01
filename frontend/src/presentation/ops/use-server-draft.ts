import { useQueryClient } from '@tanstack/vue-query';
import { ref, watch, type Ref } from 'vue';
import { useSameSession } from 'src/stores/session-notices';

// 維運設定的草稿（#606，做法比照寄信設定頁）：寄測試信、跑檢查都會重抓整份資料，只有「設定值」變了才動草稿。
// 這兩個 API 沒有版本欄位，別人改過只能在畫面比對：存檔前先抓最新的，和草稿的來源值不同就先提示、不送。

interface Options<T, D> {
  queryKey: readonly unknown[];
  /** 從查詢結果取出設定，每次回傳新物件、形狀同草稿；沒有這一筆回 undefined。 */
  pick: (data: T) => D | undefined;
  /** 畫面目前拿到的設定；還沒讀到回 undefined。 */
  current: () => D | undefined;
  blank: D;
  /** 比對用的樣子：不算修改的差別（例如順序）在這裡消掉，不影響畫面與送出的內容。 */
  compareAs?: (v: D) => unknown;
}

export function useServerDraft<T, D>({ queryKey, pick, current, blank, compareAs = (v) => v }: Options<T, D>) {
  const qc = useQueryClient();
  const sameSession = useSameSession();
  const draft = ref(blank) as Ref<D>;
  const conflict = ref(false);
  const saving = ref(false);
  /** 草稿是從哪一版設定來的。 */
  let base: string | undefined;
  const text = (v: D | undefined) => (v === undefined ? undefined : JSON.stringify(compareAs(v)));

  function take(v: D) {
    draft.value = v;
    base = text(v);
  }
  /** 丟掉草稿，換成目前的設定。 */
  function load() {
    const v = current();
    conflict.value = false;
    if (v !== undefined) take(v);
  }
  function sync() {
    const v = current();
    if (v === undefined || saving.value) return;
    const next = text(v);
    if (next === base) return;
    if (base === undefined || text(draft.value) === base || text(draft.value) === next) load();
    else {
      base = next;
      conflict.value = true;
    }
  }
  watch(() => text(current()), sync, { immediate: true });

  /** 快取裡的設定；作廢後還沒抓回來、抓失敗、快取已清掉都回 undefined，不拿舊資料充數。 */
  function fresh(): D | undefined {
    const state = qc.getQueryState<T>(queryKey);
    return state?.status === 'success' && !state.isInvalidated ? pick(state.data!) : undefined;
  }
  /** 現在才發出的 GET：作廢會取消已經在跑的那次（它可能在按下儲存前就讀過了）再重抓。拿不到就丟例外。 */
  async function latest(): Promise<D> {
    await qc.invalidateQueries({ queryKey, exact: true }, { throwOnError: true });
    const now = fresh();
    if (now === undefined) throw new Error();
    return now;
  }

  /**
   * `send` 拿到按下當時的草稿與剛抓的設定，要等到送完並重抓完才結束（useSettingsMutation）。
   * 回 false：沒送出（別人先改過，畫面已提示，再按一次就是覆寫），或登入已結束，都不用再說什麼。讀取或儲存失敗照原樣丟出。
   */
  async function save(send: (sent: D, now: D) => Promise<unknown>): Promise<boolean> {
    const sent = JSON.parse(JSON.stringify(draft.value)) as D;
    saving.value = true;
    try {
      const now = await latest();
      if (!sameSession()) return false;
      if (text(now) !== base) {
        base = text(now);
        if (text(sent) !== base) {
          conflict.value = true;
          return false;
        }
      }
      await send(sent, now);
      if (!sameSession()) return false;
      conflict.value = false;
      // 基準是伺服器存下的值（會整理過），不管草稿換不換；重抓失敗才退回送出的內容
      const saved = fresh();
      base = text(saved ?? sent);
      // 送出後又打的字留著
      if (saved !== undefined && text(draft.value) === text(sent)) take(saved);
      return true;
    } catch (e) {
      if (!sameSession()) return false;
      throw e;
    } finally {
      // 這裡不拿快取再比一次：重抓失敗時快取還是舊的，會把剛存好的值蓋回去；之後有變動由上面的 watch 處理
      saving.value = false;
    }
  }

  return { draft, conflict, saving, load, save };
}
