import { useRouter } from 'vue-router';
import { useSessionNotify } from 'src/stores/session-notices';

// 送出途中可以離開畫面（#612，做法同 #598 的更新頁）：換頁之後回來的結果只用通知說，不能再導頁或動目前的畫面。
// 只看元件卸載不夠：版面的 router-view 換到另一筆、另一個模組會沿用同一個元件；反過來，成功後重抓也可能把元件收掉，人還在原頁。

/** 在元件 setup 呼叫。 */
export function useLeaveNotify() {
  const router = useRouter();
  const notify = useSessionNotify();
  return {
    /** 送出前呼叫：`left()` 說送出之後有沒有換過頁（只換 query、hash 不算），用完要 `stop()`。 */
    watchLeave() {
      const from = router.currentRoute.value.path;
      let left = false;
      const stop = router.afterEach((to, _from, failure) => { if (!failure && to.path !== from) left = true; });
      return { left: () => left, stop };
    },
    /** 離開後的結果：留到使用者按掉，登出或換帳號就不顯示。 */
    notifyLeft(type: 'positive' | 'warning' | 'negative', message: string, lines: string[] = []) {
      notify({ type, message, caption: lines.join('\n') || undefined, classes: 'notify-lines', multiLine: lines.length > 0 });
    },
  };
}
