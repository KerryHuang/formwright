import { useQuasar, type QNotifyCreateOptions } from 'quasar';

// 要使用者按掉才消失的通知綁定當次登入（#598）：內容是這個帳號看得到的資料（積木包、群組、欄位、記錄）。
// 登出、session 過期、換帳號時收掉已顯示的，之後才回來的舊請求也不再顯示；同一個帳號重新登入算另一次登入。

let session = 0;
const shown = new Set<() => void>();

/** 這次登入結束：身分被清掉，或開始另一次登入。 */
export function endSessionNotices(): void {
  session++;
  shown.forEach((dismiss) => dismiss());
  shown.clear();
}

/** 在元件 setup 呼叫，回傳的函式說現在是不是還在同一次登入。 */
export function useSameSession(): () => boolean {
  const mine = session;
  return () => mine === session;
}

/**
 * 在元件 setup 呼叫，回傳的函式只在同一次登入內顯示通知，照一般時間消失，登入結束時收掉。
 * `mutateAsync` 之後的程式在元件收掉、甚至換了帳號之後仍會執行，那裡的通知用這個，不直接用 `$q.notify`（#634）。
 */
export function useSessionToast(): (options: QNotifyCreateOptions) => void {
  const $q = useQuasar();
  const same = useSameSession();
  return (options) => {
    if (!same()) return;
    const dismiss = $q.notify(options) as (() => void) | undefined;
    if (dismiss) shown.add(dismiss);   // 使用者已經按掉的，再收一次沒有作用
  };
}

/** 同 `useSessionToast`，但留到使用者按掉。 */
export function useSessionNotify(): (options: QNotifyCreateOptions) => void {
  const notify = useSessionToast();
  return (options) => notify({ timeout: 0, closeBtn: true, ...options });
}
