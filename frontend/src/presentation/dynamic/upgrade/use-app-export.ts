import { useQuasar } from 'quasar';
import { ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { dynamicApi, type ExportNameFillGroup } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { saveBlob } from 'src/services/file/save-blob';
import { useSameSession } from 'src/stores/session-notices';

/** 下載目前設計（GET apps/{key}/export）；有警告就取完整清單，交給 ExportNameFillDialog 列出。更新頁與詳細頁共用。 */
export function useAppExport(key: () => string) {
  const { t } = useI18n();
  const $q = useQuasar();
  const notifyError = useNotifyError();
  const sameSession = useSameSession();
  const downloading = ref(false);
  const nameFills = ref<ExportNameFillGroup[]>([]);
  const otherWarnings = ref<string[]>([]);

  function closeExportWarnings() {
    nameFills.value = [];
    otherWarnings.value = [];
  }

  // 檔案已經下載：清單取不到只提示，不當成匯出失敗
  async function showExportWarnings(appKey: string) {
    try {
      const warnings = await dynamicApi.getAppExportWarnings(appKey);
      if (sameSession()) ({ nameFills: nameFills.value, otherWarnings: otherWarnings.value } = warnings);
    } catch (e) {
      if (sameSession()) $q.notify({ type: 'warning', message: t('apps.exportFill.loadFailed', { message: (e as ApiError).message }) });
    }
  }

  async function download() {
    const appKey = key();
    downloading.value = true;
    try {
      const { blob, fileName, warningCount } = await dynamicApi.exportApp(appKey);
      if (!sameSession()) return; // 上一次登入取得的檔案不下載、也不再查警告（#628）；同一次登入內離開頁面照樣下載
      saveBlob(blob, fileName);
      if (warningCount > 0) await showExportWarnings(appKey);
    } catch (e) {
      if (sameSession()) notifyError(e);
    } finally {
      downloading.value = false;
    }
  }

  return { downloading, nameFills, otherWarnings, download, closeExportWarnings };
}
