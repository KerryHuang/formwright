<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useImportWorkCalendar } from 'src/application/dynamic/queries/work-calendar-queries';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import type { CalendarImportResult } from 'src/domain/dynamic/work-calendar-types';

// 日曆 CSV 匯入（HRM 設計 §6.2）：選檔後先預覽新增、覆蓋、移除與錯誤列，確認後只寫入正確的列。
// 檔案格式：「日期、是否放假（是／否）、名稱」，或政府資料開放平臺的行政機關辦公日曆表（直接上傳）。
const emit = defineEmits<{ close: [] }>();
const { t } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const run = useImportWorkCalendar();

const file = ref<File | null>(null);
const preview = ref<CalendarImportResult | null>(null);
const count = (c: string) => preview.value?.changes.filter((x) => x.change === c).length ?? 0;
const canCommit = computed(() => !!preview.value?.changes.length);

async function onFile(f: File | null) {
  file.value = f;
  preview.value = null;
  if (!f) return;
  try {
    preview.value = await run.mutateAsync({ file: f, commit: false });
  } catch (e) {
    notifyError(e);
  }
}

async function commit() {
  if (!file.value) return;
  try {
    const r = await run.mutateAsync({ file: file.value, commit: true });
    $q.notify({ type: 'positive', message: t('workCalendar.imported', { n: r.changes.length }) });
    emit('close');
  } catch (e) {
    notifyError(e);
  }
}
</script>

<template>
  <q-dialog :model-value="true" persistent :maximized="$q.screen.lt.sm" @update:model-value="emit('close')">
    <q-card :style="$q.screen.lt.sm ? undefined : 'width: 640px; max-width: 95vw'" data-testid="calendar-import-dialog">
      <q-card-section class="text-h6">{{ t('workCalendar.importTitle') }}</q-card-section>
      <q-card-section class="column q-gutter-y-md">
        <div class="text-caption text-muted">{{ t('workCalendar.importHint') }}</div>
        <q-file
          :model-value="file" outlined dense accept=".csv,text/csv" :label="t('workCalendar.importFile')" :loading="run.isPending.value"
          data-testid="calendar-import-file" @update:model-value="onFile"
        >
          <template #prepend><q-icon name="upload_file" /></template>
        </q-file>
        <template v-if="preview">
          <div class="row q-gutter-sm" data-testid="calendar-import-summary">
            <q-chip dense outline color="positive">{{ t('workCalendar.importAdd', { n: count('add') }) }}</q-chip>
            <q-chip dense outline color="primary">{{ t('workCalendar.importUpdate', { n: count('update') }) }}</q-chip>
            <q-chip dense outline>{{ t('workCalendar.importRemove', { n: count('remove') }) }}</q-chip>
            <q-chip dense outline>{{ t('workCalendar.importUnchanged', { n: preview.unchanged + preview.skipped }) }}</q-chip>
            <q-chip v-if="preview.errors.length" dense outline color="negative">{{ t('workCalendar.importErrors', { n: preview.errors.length }) }}</q-chip>
          </div>
          <q-list v-if="preview.errors.length" dense bordered class="rounded-borders scroll import-list" data-testid="calendar-import-errors">
            <q-item v-for="e in preview.errors" :key="e.line">
              <q-item-section class="text-negative wrap-anywhere">{{ e.message }}</q-item-section>
            </q-item>
          </q-list>
          <q-list v-if="preview.changes.length" dense bordered separator class="rounded-borders scroll import-list" data-testid="calendar-import-changes">
            <q-item v-for="c in preview.changes" :key="c.line">
              <q-item-section>
                <q-item-label class="wrap-anywhere">
                  {{ c.date }}　{{ t(`workCalendar.change.${c.change}`) }}
                  <template v-if="c.change !== 'remove'">　{{ t(`workCalendar.kind.${c.kind}`) }}</template>
                </q-item-label>
                <q-item-label v-if="c.name" caption class="wrap-anywhere">{{ c.name }}</q-item-label>
              </q-item-section>
            </q-item>
          </q-list>
          <div v-else class="text-muted">{{ t('workCalendar.importNothing') }}</div>
        </template>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" @click="emit('close')" />
        <q-btn
          color="primary" no-caps :label="t('workCalendar.importConfirm')" :disable="!canCommit" :loading="run.isPending.value"
          data-testid="calendar-import-confirm" @click="commit"
        />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.import-list {
  max-height: 240px;
}
.wrap-anywhere {
  overflow-wrap: anywhere;
}
</style>
