import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { useReopenApp } from 'src/application/dynamic/queries/apps-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { notifyApiError } from 'src/presentation/dynamic/designer/api-error';
import type { ApiError } from 'src/services/api/http';
import { useSessionToast } from 'src/stores/session-notices';

/** 積木包清單與詳細頁共用：按鈕要的權限、重新開啟、錯誤通知。 */
export function useAppActions() {
  const { t } = useI18n();
  const toast = useSessionToast();
  let target = '';
  const late = useLateNotify(() => [['apps'], ['app-packages'], ['apps', target]]);
  const me = useMe();
  const reopenApp = useReopenApp();

  const canWrite = computed(() => !!me.data.value?.designer.add && !!me.data.value?.designer.edit);
  // 刪除要的是後端 DeleteAppRequest 檢查的那組（系統管理員＋設計器 Delete＋權限設定），不是 canWrite
  const canDeleteApp = computed(() => me.data.value?.isSystemAdmin === true && !!me.data.value?.designer.delete && !!me.data.value?.permissionAdmin);
  // 預覽與套用要系統管理員（後端 ISystemAdminRequest），按鈕同樣要求，免得點了才 403（套件更新設計 §11.2）
  const canUpgrade = computed(() => canWrite.value && me.data.value?.isSystemAdmin === true);
  const fail = (e: unknown, fallback: string) => notifyApiError(toast, e as ApiError, [], fallback);
  /** 送出當下呼叫，結果用回傳的兩個函式說：送出後積木包讀不到了，就不帶名稱與伺服器的內容（#634）。 */
  function send(key = '') {
    target = key;
    const notifyLate = late();
    return {
      /** 做完後仍要管理員處理的（例如整合恢復後哪個欄位還在讀舊來源，#598）：逐條列出，按掉或登出才消失。 */
      warn: (r?: { warnings?: string[] }) => (r?.warnings ?? []).forEach((message) => notifyLate({ type: 'warning', message })),
      fail: (e: unknown, fallback: string) => notifyApiError(({ message }) => notifyLate({ type: 'negative', message, timeout: 5000, closeBtn: false }), e as ApiError, [], fallback),
    };
  }
  function reopen(key: string) {
    const sent = send(key);
    reopenApp.mutate(key, {
      onSuccess: (r) => {
        toast({ type: 'positive', message: t('apps.reopened') });
        sent.warn(r);
      },
      onError: (e) => sent.fail(e, t('apps.reopenFailed')),
    });
  }

  return { me, canWrite, canDeleteApp, canUpgrade, fail, send, reopen };
}
