<script setup lang="ts">
import { ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { saveBlob } from 'src/services/file/save-blob';
import { useSameSession } from 'src/stores/session-notices';

// A button, not a link: there is no address to open in a new tab, the file comes from an authorised request.
const props = defineProps<{ name: string; load: () => Promise<Blob> }>();
const { t } = useI18n();
const notifyError = useNotifyError();
const sameSession = useSameSession();
const busy = ref(false);

async function download() {
  if (busy.value) return;
  busy.value = true;
  try {
    const blob = await props.load();
    if (sameSession()) saveBlob(blob, props.name); // 上一次登入取得的檔案不下載（#628）；同一次登入內離開頁面照樣下載
  } catch (e) {
    if (sameSession()) notifyError(e, t('attachment.failed'));
  } finally {
    busy.value = false;
  }
}
</script>

<template>
  <q-btn flat dense no-caps color="primary" align="left" class="attachment-link" :label="name" :loading="busy" @click="download" />
</template>

<style scoped>
.attachment-link { overflow-wrap: anywhere; max-width: 100%; min-width: 0; }
/* Quasar centres the inner content; a wrapped file name must stay left aligned. */
.attachment-link :deep(.q-btn__content) { text-align: left; }
</style>
