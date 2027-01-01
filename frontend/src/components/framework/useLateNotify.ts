import type { QueryKey } from '@tanstack/vue-query';
import type { QNotifyCreateOptions } from 'quasar';
import { useI18n } from 'vue-i18n';
import { useReadLoss } from 'src/application/dynamic/queries/denied-queries';
import { useSessionNotify } from 'src/stores/session-notices';

/** `deleted`：這次就是把來源刪掉，成功後它的 404 是正常結果。 */
export type LateNotice = (options: QNotifyCreateOptions & { type: 'positive' | 'warning' | 'negative'; message: string }, about?: { deleted?: boolean }) => void;

/**
 * 結果回來時框已經關掉、換了對象或離開，改用通知說（#634）。在元件 setup 呼叫，送出當下再呼叫回傳的函式。
 * `sources` 是這次操作的內容從哪些查詢來：送出之後任何一個失去過讀取權，就只說成功或失敗，不帶名稱，也不帶伺服器的錯誤內容。
 */
export function useLateNotify(sources: () => QueryKey[]): () => LateNotice {
  const { t } = useI18n();
  const notify = useSessionNotify();
  const track = useReadLoss();
  return () => {
    const lost = track(sources());
    return (options, { deleted = false } = {}) => {
      const { type } = options;
      notify(lost(deleted) ? { type, message: t(type === 'negative' ? 'common.lateFailed' : 'common.lateDone') } : options);
    };
  };
}
