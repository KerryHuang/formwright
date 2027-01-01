import { ref, watch, type Ref } from 'vue';

// 維運設定的草稿（#606，做法比照寄信設定頁）：寄測試信、跑檢查都會重抓整份資料，只有「設定值」變了才動草稿。
// 這兩個 API 沒有版本欄位，別人改過只能在畫面比對：存檔前先抓最新的，和草稿的來源值不同就先提示、不送。

/**
 * @param fromServer 目前快取裡的設定，每次回傳新物件、形狀同草稿；還沒讀到回 undefined。
 * @param latest 向伺服器要最新的設定；要不到就丟例外。
 */
export function useServerDraft<D>(fromServer: () => D | undefined, latest: () => Promise<D>, blank: D) {
  const draft = ref(blank) as Ref<D>;
  const conflict = ref(false);
  const saving = ref(false);
  /** 草稿是從哪一版設定來的。 */
  let base: string | undefined;
  const text = (v: D | undefined) => JSON.stringify(v);

  function take(v: D) {
    draft.value = v;
    base = text(v);
  }
  /** 丟掉草稿，換成目前的設定。 */
  function load() {
    const v = fromServer();
    conflict.value = false;
    if (v !== undefined) take(v);
  }
  function sync() {
    const v = fromServer();
    if (v === undefined || saving.value) return;
    const next = text(v);
    if (next === base) return;
    if (base === undefined || text(draft.value) === base || text(draft.value) === next) load();
    else {
      base = next;
      conflict.value = true;
    }
  }
  watch(() => text(fromServer()), sync, { immediate: true });

  /** 回 false：別人先改過，這次沒送出；畫面已提示，再按一次就是覆寫。讀取或儲存失敗照原樣丟出。 */
  async function save(send: () => Promise<unknown>): Promise<boolean> {
    saving.value = true;
    try {
      const now = await latest();
      if (text(now) !== base) {
        base = text(now);
        if (text(draft.value) !== base) {
          conflict.value = true;
          return false;
        }
      }
      const sent = text(draft.value);
      await send();
      conflict.value = false;
      base = sent;
      // 換成伺服器整理過的值；送出後又打的字留著
      const saved = await latest().catch(() => undefined);
      if (saved !== undefined && text(draft.value) === sent) take(saved);
      return true;
    } finally {
      // 這裡不拿快取再比一次：重抓失敗時快取還是舊的，會把剛存好的值蓋回去；之後有變動由上面的 watch 處理
      saving.value = false;
    }
  }

  return { draft, conflict, saving, load, save };
}
