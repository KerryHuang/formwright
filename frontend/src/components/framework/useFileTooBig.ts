import { useI18n } from 'vue-i18n';
import { formatBytes } from 'src/domain/format-bytes';

/**
 * 選檔時先檢查大小（#592）：超過上限的檔送出一定被擋，而大很多時伺服器會先切斷連線、畫面只看得到連線失敗。
 * 上限一律由呼叫端從 API 取得；還沒讀到（undefined）就照常送出，由伺服器擋。
 */
export function useFileTooBig() {
  const { t, locale } = useI18n();
  return (file: File, max: number | undefined): string | undefined =>
    (max !== undefined && file.size > max ? t('tasks.fileTooBig', { name: file.name, max: formatBytes(max, locale.value) }) : undefined);
}
