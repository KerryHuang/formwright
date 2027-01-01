import { useQuasar } from 'quasar';
import { ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { dynamicApi, type ExportNameFillGroup } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { saveBlob } from 'src/services/file/save-blob';
import { useSameSession, useSessionNotify } from 'src/stores/session-notices';

/**
 * 下載目前設計（GET apps/{key}/export）；有警告就取完整清單，交給 ExportNameFillDialog 列出。更新頁與詳細頁共用。
 * 清單回來時人已離開這一頁或換到另一個積木包，就只用通知說一句（#634）；匯出的那個積木包在這期間被拒過就不再說。
 * `denied` 問的是指定的那一個積木包，不是畫面上現在這一個。
 */
export function useAppExport(key: () => string, app: { denied: (appKey: string) => boolean; name: () => string }) {
  const { t } = useI18n();
  const $q = useQuasar();
  const notifyError = useNotifyError();
  const sameSession = useSameSession();
  const notifyKept = useSessionNotify();
  const downloading = ref(false);
  const nameFills = ref<ExportNameFillGroup[]>([]);
  const otherWarnings = ref<string[]>([]);

  function closeExportWarnings() {
    nameFills.value = [];
    otherWarnings.value = [];
  }

  const dialogs = useDialogScope({ denied: () => app.denied(key()), target: key }, closeExportWarnings);

  // 檔案已經下載：清單取不到只提示，不當成匯出失敗
  async function showExportWarnings(appKey: string, title: string, count: number, here: () => boolean, revoked: () => boolean) {
    try {
      const warnings = await dynamicApi.getAppExportWarnings(appKey);
      if (!sameSession()) return;
      if (here()) ({ nameFills: nameFills.value, otherWarnings: otherWarnings.value } = warnings);
      else if (!revoked()) notifyKept({ type: 'warning', message: t('apps.exportFill.left', { name: title, n: count }) });
    } catch (e) {
      if (sameSession()) $q.notify({ type: 'warning', message: t('apps.exportFill.loadFailed', { message: (e as ApiError).message }) });
    }
  }

  async function download() {
    const [appKey, title] = [key(), app.name()];
    const here = dialogs.mark();
    let denied = false;
    const stop = watch(() => app.denied(appKey), (now) => { denied ||= now; }, { immediate: true, flush: 'sync' });
    downloading.value = true;
    try {
      const { blob, fileName, warningCount } = await dynamicApi.exportApp(appKey);
      if (!sameSession()) return; // 上一次登入取得的檔案不下載、也不再查警告（#628）；同一次登入內離開頁面照樣下載
      saveBlob(blob, fileName);
      if (warningCount > 0) await showExportWarnings(appKey, title, warningCount, here, () => denied);
    } catch (e) {
      if (sameSession()) notifyError(e);
    } finally {
      stop();
      downloading.value = false;
    }
  }

  return { downloading, nameFills, otherWarnings, download, closeExportWarnings };
}
