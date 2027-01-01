import type { QueryKey } from '@tanstack/vue-query';
import { useQuasar } from 'quasar';
import { useI18n } from 'vue-i18n';
import { isNavigationFailure, NavigationFailureType, useRouter } from 'vue-router';
import { trackNavigation } from 'src/router/pending-navigation';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useSameSession } from 'src/stores/session-notices';

// 送出途中可以離開畫面（#612，做法同 #598 的更新頁）：換頁之後回來的結果只用通知說，不能再導頁或動目前的畫面。
// 只看元件卸載不夠：版面的 router-view 換到另一筆、另一個模組會沿用同一個元件；反過來，成功後重抓也可能把元件收掉，人還在原頁。

/** here：畫面還是這次送出的；left：人離開了或對話框已不屬於這次，只用通知說；ended：登入已結束，不顯示也不再送請求。 */
export type SendPlace = 'here' | 'left' | 'ended';

export interface Trip {
  where: () => Promise<SendPlace>;
  /** 同 `where`，但只看人有沒有換頁，不管對話框還在不在。 */
  away: () => Promise<SendPlace>;
  /** 離開後的結果：留到使用者按掉，登出或換帳號就不顯示；送出後來源讀不到了就不帶名稱與內容（`useLateNotify`）。 */
  notifyLeft: (type: 'positive' | 'warning' | 'negative', message: string, lines?: string[], generic?: string) => void;
  stop: () => void;
}

/** 在元件 setup 呼叫。`sources`：這次操作的內容從哪些查詢來，每次送出時重新問。 */
export function useLeaveNotify(sources: () => QueryKey[] = () => []) {
  const router = useRouter();
  const navigationSettled = trackNavigation(router);
  const late = useLateNotify(sources);
  const sameSession = useSameSession();
  const $q = useQuasar();
  const { t } = useI18n();
  const tell = (notify: ReturnType<typeof late>): Trip['notifyLeft'] => (type, message, lines = [], generic) =>
    notify({ type, message, caption: lines.join('\n') || undefined, classes: 'notify-lines', multiLine: lines.length > 0 }, generic);
  return {
    /**
     * 每次送出前呼叫一次。之後每個 await 完、要碰畫面或發通知前都要再問 `where()`；用完要 `stop()`。
     * 只換 query、hash 不算離開。`owns`：送出時的那個畫面或對話框是不是還在（預設一直是）。`deletes`：這次是把來源刪掉。
     */
    watchLeave(owns: () => boolean = () => true, send: { deletes?: boolean } = {}): Trip {
      const from = router.currentRoute.value.path;
      let left = false;
      const stop = router.afterEach((to, _from, failure) => { if (!failure && to.path !== from) left = true; });
      const away = async (): Promise<SendPlace> => {
        if (sameSession() && !left) await navigationSettled();
        if (!sameSession()) return 'ended';
        return left ? 'left' : 'here';
      };
      const where = async (): Promise<SendPlace> => {
        const place = await away();
        return place === 'here' && !owns() ? 'left' : place;
      };
      return { where, away, stop, notifyLeft: tell(late(send)) };
    },
    /** 沒有指定來源的地方用；有來源的用 `watchLeave` 回傳的那一個。 */
    notifyLeft: tell(useLateNotify(() => [])()),
    /**
     * 動作完成後帶去結果頁，回傳有沒有到。載入途中人自己去了別頁：不再帶走，用 `left` 補說動作成功了；
     * 那次導覽沒成、人還在原頁就再帶一次。開不了頁不是動作失敗，不能讓使用者以為要重做。登入已結束就什麼都不說。
     */
    async openResult(trip: Trip, path: string, name: string, left: () => void): Promise<boolean> {
      for (;;) {
        let replaced = false;
        try {
          const failure = await router.push(path);
          if (!failure) return true;
          replaced = isNavigationFailure(failure, NavigationFailureType.cancelled);
        } catch { /* 檔案抓不到：下面照人在哪裡決定怎麼說 */ }
        const place = await trip.away();
        if (place === 'ended') return false;
        if (router.currentRoute.value.path === path) return true;
        if (place === 'left') {
          left();
          return false;
        }
        if (!replaced) {
          $q.notify({ type: 'negative', message: t('common.openResultFailed', { name }) });
          return false;
        }
      }
    },
  };
}
