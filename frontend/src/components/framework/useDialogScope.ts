import type { DialogChainObject } from 'quasar';
import { computed, onBeforeUnmount, ref, watch, type ComputedRef, type Ref } from 'vue';

/**
 * 對話框跟著它依賴的內容走（#634）：那份內容被拒、或畫面換到另一個對象時，`reset` 把對話框關掉並清掉目標；
 * 之後遇到別的失敗、恢復權限或換回來，都不會自己再打開。離開頁面時也清，程式開的框（`$q.dialog`）才不會留在下一頁。
 * - `denied`：只放這個對話框真正依賴的查詢；無關的草稿另開一個 scope。給布林（`forbidden`、`gone`）或次數（`losses`）都可以。
 *   恢復不是清除的時機：使用者主動重開、還在重讀的框要留著。
 * - `mark`：送出或讀取前先記下，回來後 `here()` 為 false 表示這中間已經清過，結果不能再打開對話框、導頁或套到現在的畫面。
 */
export function useDialogScope(scope: { denied?: () => boolean | number; target?: () => unknown }, reset: () => void) {
  let epoch = 0;
  const clear = () => {
    epoch += 1;
    reset();
  };
  watch([() => scope.denied?.() ?? false, () => scope.target?.()], ([denied, target], [before, previous]) => {
    if (target !== previous || Number(denied) > Number(before)) clear();
  }, { flush: 'sync' });
  onBeforeUnmount(clear);
  return {
    mark: () => {
      const mine = epoch;
      return () => mine === epoch;
    },
  };
}

/**
 * 送出後才回來的結果屬於哪一次（#634）：`opened` 是現在開著的框或它的對象。送出當下呼叫回傳的函式記下，回來時得到 false
 * 表示框已經關掉、重開、換了對象或離開，這時不關框、不導頁、不寫錯誤，只用通知說。
 */
export const useSentFrom = (opened: () => unknown) => useDialogScope({ target: opened }, () => undefined).mark;

/**
 * 讀某一筆的對話框（預覽、詳細、下鑽）：開著的時候那一筆這次被拒或看不到就關。`losses` 是那個查詢的次數，
 * 所以先前被拒過的那一筆重新打開時不會馬上關掉；重讀成功就留著，仍被拒才關。
 */
export function useCloseWhenDenied(target: () => unknown, losses: () => number, close: () => void) {
  watch([target, losses], ([now, count], [before, previous]) => { if (now != null && now === before && count > previous) close(); }, { flush: 'sync' });
}

/**
 * 送出整份名單的欄位（#634）：這次開著的期間名單只要被拒過一次，就鎖到關掉重開為止，恢復了也一樣。
 * 鎖住時欄位停用、不送這個欄位；不用再分辨被拒、恢復、送出誰先誰後。`opened` 是開著的框或它的對象，`list` 是名單的查詢。
 * 開框之前就被拒的，讀到之前一樣鎖著。關框之後就不算數，要先問再關。
 */
export function useLockedWhenDenied(opened: () => unknown, list: { forbidden: Ref<boolean>; losses: Ref<number> }): ComputedRef<boolean> {
  const lost = ref(false);
  watch([opened, list.losses], ([now, count], [before, previous]) => {
    if (now !== before) lost.value = false;
    else if (count > previous) lost.value = true;
  }, { flush: 'sync' });
  return computed(() => list.forbidden.value || lost.value);
}

/** 程式開的框（`$q.dialog`）：記住還開著的那一個。已經關掉的再收一次 Quasar 會丟例外，所以關掉就忘記。 */
export function useOpenedDialog() {
  let opened: DialogChainObject | undefined;
  return {
    track(dialog: DialogChainObject) {
      opened = dialog;
      return dialog.onDismiss(() => { if (opened === dialog) opened = undefined; });
    },
    hide() {
      const dialog = opened;
      opened = undefined;
      dialog?.hide();
    },
  };
}
