import { useQuasar } from 'quasar';
import { useI18n } from 'vue-i18n';
import { joinList } from 'src/i18n/translate';
import type { ApiError } from 'src/services/api/http';

/** 把例外顯示成 negative 通知：有逐欄錯誤就列出欄位訊息，否則用例外訊息，再否則 fallback。 */
export function useNotifyError() {
  const { t } = useI18n();
  const $q = useQuasar();
  return (e: unknown, fallback?: string): void => {
    const err = e as Partial<ApiError> | null | undefined;
    const detail = joinList(Object.values(err?.errors ?? {}).flat()) || err?.message;
    $q.notify({ type: 'negative', message: detail || fallback || t('common.serverError') });
  };
}
