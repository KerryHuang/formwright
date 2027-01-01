import { useQuasar } from 'quasar';
import { useI18n } from 'vue-i18n';
import { useRouter } from 'vue-router';
import { trackNavigation } from 'src/router/pending-navigation';
import { useSameSession, useSessionNotify } from 'src/stores/session-notices';

// 送出途中可以離開畫面（#612，做法同 #598 的更新頁）：換頁之後回來的結果只用通知說，不能再導頁或動目前的畫面。
// 只看元件卸載不夠：版面的 router-view 換到另一筆、另一個模組會沿用同一個元件；反過來，成功後重抓也可能把元件收掉，人還在原頁。

/** here：畫面還是這次送出的；left：人離開了或對話框已不屬於這次，只用通知說；ended：登入已結束，不顯示也不再送請求。 */
export type SendPlace = 'here' | 'left' | 'ended';

/** 在元件 setup 呼叫。 */
export function useLeaveNotify() {
  const router = useRouter();
  const navigationSettled = trackNavigation(router);
  const notify = useSessionNotify();
  const sameSession = useSameSession();
  const $q = useQuasar();
  const { t } = useI18n();
  return {
    /**
     * 每次送出前呼叫一次。之後每個 await 完、要碰畫面或發通知前都要再問 `where()`；用完要 `stop()`。
     * 只換 query、hash 不算離開。`owns`：送出時的那個畫面或對話框是不是還在（預設一直是）。
     */
    watchLeave(owns: () => boolean = () => true) {
      const from = router.currentRoute.value.path;
      let left = false;
      const stop = router.afterEach((to, _from, failure) => { if (!failure && to.path !== from) left = true; });
      const where = async (): Promise<SendPlace> => {
        if (sameSession() && !left) await navigationSettled();
        if (!sameSession()) return 'ended';
        return left || !owns() ? 'left' : 'here';
      };
      return { where, stop };
    },
    /** 離開後的結果：留到使用者按掉，登出或換帳號就不顯示。 */
    notifyLeft(type: 'positive' | 'warning' | 'negative', message: string, lines: string[] = []) {
      notify({ type, message, caption: lines.join('\n') || undefined, classes: 'notify-lines', multiLine: lines.length > 0 });
    },
    /** 動作完成後帶去結果頁；開不了頁不是動作失敗，不能讓使用者以為要重做。 */
    async openResult(path: string, name: string) {
      try {
        await router.push(path);
      } catch {
        $q.notify({ type: 'negative', message: t('common.openResultFailed', { name }) });
      }
    },
  };
}
