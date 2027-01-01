<script setup lang="ts">
import { useDialogPluginComponent } from 'quasar';
import { useI18n } from 'vue-i18n';
import type { WarningRow } from 'src/services/api/http';

/** 匯入命中警告時的確認框：一次列出全部命中的列，清單自己捲動。 */
defineProps<{ message: string; rows: WarningRow[] }>();
defineEmits([...useDialogPluginComponent.emits]);
const { dialogRef, onDialogHide, onDialogOK, onDialogCancel } = useDialogPluginComponent();
const { t } = useI18n();
</script>

<template>
  <q-dialog ref="dialogRef" persistent @hide="onDialogHide">
    <q-card style="width: 480px; max-width: 95vw">
      <q-card-section class="text-h6">{{ t('common.acknowledgeTitle') }}</q-card-section>
      <q-card-section class="q-pt-none" style="overflow-wrap: anywhere">
        <div>{{ message }}</div>
        <ul class="q-pl-md q-mb-none" style="max-height: 40vh; overflow-y: auto" tabindex="0" data-testid="warning-rows">
          <li v-for="(r, i) in rows" :key="i">{{ t('dynamic.import.warningRow', { line: r.line, message: r.message }) }}</li>
        </ul>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('dynamic.cancel')" @click="onDialogCancel" />
        <q-btn unelevated color="warning" :label="t('common.acknowledgeOk')" data-testid="warning-rows-ok" @click="onDialogOK()" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
