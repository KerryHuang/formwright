import type { DialogChainObject } from 'quasar';
import { onBeforeUnmount, watch } from 'vue';

/**
 * 對話框跟著它依賴的內容走（#634）：那份內容被拒（403）、或畫面換到另一個對象時，`reset` 把對話框關掉並清掉目標；
 * 之後遇到別的失敗、恢復權限或換回來，都不會自己再打開。離開頁面時也清，程式開的框（`$q.dialog`）才不會留在下一頁。
 * `mark`：送出或讀取前先記下，回來後 `here()` 為 false 表示這中間已經清過，結果不能再打開對話框或套到現在的畫面。
 */
export function useDialogScope(scope: { denied?: () => boolean; target?: () => unknown }, reset: () => void) {
  let epoch = 0;
  const clear = () => {
    epoch += 1;
    reset();
  };
  // 恢復權限也清一次：被拒期間才回來的結果可能又寫進目標
  watch([() => scope.denied?.() ?? false, () => scope.target?.()], clear, { flush: 'sync' });
  onBeforeUnmount(clear);
  return {
    mark: () => {
      const mine = epoch;
      return () => mine === epoch;
    },
  };
}

/**
 * 讀某一筆的對話框（預覽、移動表單）：開著的時候那一筆被拒就關。
 * 先前被拒過的那一筆重新打開時不算，讓它重讀一次，恢復權限後才打得開。
 */
export function useCloseWhenDenied(target: () => unknown, denied: () => boolean, close: () => void) {
  watch([target, denied], ([now, no], [before]) => { if (no && now === before) close(); }, { flush: 'sync' });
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
