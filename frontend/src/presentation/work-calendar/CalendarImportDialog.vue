<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useEffectivePolicies } from 'src/application/dynamic/queries/policies-queries';
import { useImportWorkCalendar } from 'src/application/dynamic/queries/work-calendar-queries';
import { useFileTooBig } from 'src/components/framework/useFileTooBig';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import type { CalendarImportResult } from 'src/domain/dynamic/work-calendar-types';
import type { ApiError } from 'src/services/api/http';

// 日曆 CSV 匯入（HRM 設計 §6.2）：選檔後先預覽新增、覆蓋、移除與錯誤列，確認後只寫入正確的列。
// 檔案格式：「日期、是否放假（是／否）、名稱」，或政府資料開放平臺的行政機關辦公日曆表（直接上傳）。
// 預覽和產生它的檔案綁成一份狀態，確認只送這份（帶回預覽的指紋）；連續選檔時只採用最後一次的回覆（審查 r2 #3、#4）。
const emit = defineEmits<{ close: [] }>();
const { t } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const run = useImportWorkCalendar();
const policies = useEffectivePolicies(() => null);
const fileTooBig = useFileTooBig();
const tooBig = ref<string>();

const file = ref<File | null>(null);
const current = ref<{ file: File; result: CalendarImportResult } | null>(null);
const previewing = ref(false);
const committing = ref(false);
/** 確認時日曆已變、自動重新預覽成功：提示使用者看過新的變更再確認（重新預覽中或失敗時不顯示）。 */
const stale = ref(false);
let seq = 0;
const preview = computed(() => current.value?.result ?? null);
const count = (c: string) => preview.value?.changes.filter((x) => x.change === c).length ?? 0;
const canCommit = computed(() => !previewing.value && !committing.value && !!preview.value?.changes.length);

/** 預覽 f；回傳這次預覽成功且仍是最新的那次（較早送出、較晚回來的回覆丟掉）。失敗照元件既有方式通知。 */
async function loadPreview(f: File | null): Promise<boolean> {
  const id = ++seq;
  file.value = f;
  current.value = null;
  tooBig.value = f ? fileTooBig(f, policies.data.value?.values?.['import.maxFileBytes'] as number | undefined) : undefined;
  previewing.value = !!f && !tooBig.value;
  if (!f || tooBig.value) return false;
  try {
    const result = await run.mutateAsync({ file: f });
    if (id !== seq) return false;
    current.value = { file: f, result };
    return true;
  } catch (e) {
    if (id === seq) notifyError(e);
    return false;
  } finally {
    if (id === seq) previewing.value = false;
  }
}

function onFile(f: File | null) {
  stale.value = false;
  void loadPreview(f);
}

async function commit() {
  const target = current.value;
  if (!target || !canCommit.value) return;
  committing.value = true;
  try {
    const r = await run.mutateAsync({ file: target.file, fingerprint: target.result.fingerprint });
    $q.notify({ type: 'positive', message: t('workCalendar.imported', { n: r.changes.length }) });
    emit('close');
  } catch (e) {
    const err = e as ApiError;
    if (err.status === 409 && err.code === 'calendarImportStale') {
      // 重新預覽成功才說「已依最新的日曆重新預覽」；失敗時連同原本的 409 訊息（請重新預覽）一起顯示，畫面沒有預覽可確認
      stale.value = false;
      if (await loadPreview(target.file)) stale.value = true;
      else notifyError(e);
    } else notifyError(e);
  } finally {
    committing.value = false;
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
          :model-value="file" outlined dense accept=".csv,text/csv" :label="t('workCalendar.importFile')" :loading="previewing" :disable="committing"
          data-testid="calendar-import-file" @update:model-value="onFile"
        >
          <template #prepend><q-icon name="upload_file" /></template>
        </q-file>
        <div v-if="tooBig" class="text-negative wrap-anywhere" role="alert" data-testid="calendar-import-too-big">{{ tooBig }}</div>
        <q-banner v-if="stale" dense rounded class="bg-warning-soft" role="status" data-testid="calendar-import-stale">
          {{ t('workCalendar.importStale') }}
        </q-banner>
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
          color="primary" no-caps :label="t('workCalendar.importConfirm')" :disable="!canCommit" :loading="committing"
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
