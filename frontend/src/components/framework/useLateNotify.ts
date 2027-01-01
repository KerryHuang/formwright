import type { QueryKey } from '@tanstack/vue-query';
import type { QNotifyCreateOptions } from 'quasar';
import { useI18n } from 'vue-i18n';
import { useReadLoss } from 'src/application/dynamic/queries/denied-queries';
import { useSessionNotify } from 'src/stores/session-notices';

export type LateNotice = (options: QNotifyCreateOptions & { type: 'positive' | 'warning' | 'negative'; message: string }, generic?: string) => void;

/**
 * 結果回來時框已經關掉、換了對象或離開，改用通知說（#634）。在元件 setup 呼叫，送出當下再呼叫回傳的函式。
 * `sources` 是這次操作的內容從哪些查詢來：送出之後任何一個失去過讀取權，就只說一句成功或失敗，不帶名稱，也不帶伺服器的內容。
 * `generic`：不是做完也不是沒完成（逾時、不確定）時，改用這句固定文字。
 * `deletes`：這次就是把來源刪掉，成功後它的 404 是正常結果。
 */
export function useLateNotify(sources: () => QueryKey[]): (send?: { deletes?: boolean }) => LateNotice {
  const { t } = useI18n();
  const notify = useSessionNotify();
  const track = useReadLoss();
  return ({ deletes = false } = {}) => {
    const lost = track(sources());
    const said = new Set<boolean>();
    return (options, generic) => {
      const failed = options.type === 'negative';
      if (!lost(deletes && !failed)) notify(options);
      else if (!said.has(failed)) {
        said.add(failed);
        notify({ type: generic ? options.type : failed ? 'negative' : 'positive', message: generic ?? t(failed ? 'common.lateFailed' : 'common.lateDone') });
      }
    };
  };
}
