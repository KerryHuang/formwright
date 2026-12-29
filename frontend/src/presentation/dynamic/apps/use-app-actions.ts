import { useQuasar } from 'quasar';
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { useReopenApp } from 'src/application/dynamic/queries/apps-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { notifyApiError } from 'src/presentation/dynamic/designer/api-error';
import type { ApiError } from 'src/services/api/http';

/** 積木包清單與詳細頁共用：按鈕要的權限、重新開啟、錯誤通知。 */
export function useAppActions() {
  const { t } = useI18n();
  const $q = useQuasar();
  const me = useMe();
  const reopenApp = useReopenApp();

  const canWrite = computed(() => !!me.data.value?.designer.add && !!me.data.value?.designer.edit);
  // 刪除要的是後端 DeleteAppRequest 檢查的那組（系統管理員＋設計器 Delete＋權限設定），不是 canWrite
  const canDeleteApp = computed(() => me.data.value?.isSystemAdmin === true && !!me.data.value?.designer.delete && !!me.data.value?.permissionAdmin);
  // 預覽與套用要系統管理員（後端 ISystemAdminRequest），按鈕同樣要求，免得點了才 403（套件更新設計 §11.2）
  const canUpgrade = computed(() => canWrite.value && me.data.value?.isSystemAdmin === true);
  const fail = (e: unknown, fallback: string) => notifyApiError((o) => $q.notify(o), e as ApiError, [], fallback);
  const reopen = (key: string) => reopenApp.mutate(key, {
    onSuccess: () => $q.notify({ type: 'positive', message: t('apps.reopened') }),
    onError: (e) => fail(e, t('apps.reopenFailed')),
  });

  return { me, canWrite, canDeleteApp, canUpgrade, fail, reopen };
}
