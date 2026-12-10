<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useSetPeriodLockThrough } from 'src/application/dynamic/queries/period-lock-queries';
import DateSelect from 'src/components/framework/DateSelect.vue';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { isExactCount, type PeriodLockGroup, type PeriodLockPreview } from 'src/domain/dynamic/period-lock-types';
import { dynamicApi } from 'src/services/api/dynamic-api';

// 鎖定與解鎖對話框（s3b §12.2）：鎖定時日期預設下一個月底、不能晚於今天，選定後跑鎖前檢查（模組、新增鎖定筆數、未完成筆數）；
// 未完成擋下時確認鈕停用。解鎖時日期要早於目前鎖定日或「全部解鎖」，原因必填。390 寬全螢幕。
const props = defineProps<{ group: PeriodLockGroup; mode: 'lock' | 'unlock'; today: string }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const save = useSetPeriodLockThrough();

const name = computed(() => resolveI18n(props.group.name, locale.value));
const date = ref<string | null>(props.mode === 'lock' ? props.group.defaultLockDate : null);
const unlockAll = ref(false);
const reason = ref('');
const preview = ref<PeriodLockPreview | null>(null);
const checking = ref(false);
// 有成員的筆數不是全部記錄（沒有讀取權、依據欄位隱藏或資料範圍受限）時加註說明
const partial = computed(() => !!preview.value && !preview.value.members.every(isExactCount));

const dateError = computed(() => {
  if (props.mode === 'lock') {
    if (date.value && date.value > props.today) return t('periodLocks.notAfterToday', { today: props.today });
    // 鎖定只往後推；要往前是解鎖（要填原因）
    return date.value && props.group.lockedThrough && date.value <= props.group.lockedThrough
      ? t('periodLocks.lockLater', { date: props.group.lockedThrough }) : undefined;
  }
  if (unlockAll.value || !date.value || !props.group.lockedThrough) return undefined;
  return date.value >= props.group.lockedThrough ? t('periodLocks.unlockEarlier', { date: props.group.lockedThrough }) : undefined;
});

let seq = 0;
watch(date, async (d) => {
  if (props.mode !== 'lock') return;
  preview.value = null;
  if (!d || d > props.today || (props.group.lockedThrough && d <= props.group.lockedThrough)) return;
  const mine = ++seq;
  checking.value = true;
  try {
    const p = await dynamicApi.previewPeriodLock(props.group.code, d);
    if (mine === seq) preview.value = p;
  } catch (e) {
    if (mine === seq) notifyError(e);
  } finally {
    if (mine === seq) checking.value = false;
  }
}, { immediate: true });

const canConfirm = computed(() => {
  if (save.isPending.value || dateError.value) return false;
  if (props.mode === 'lock') return !!date.value && !!preview.value && !preview.value.blocked && !checking.value;
  return (unlockAll.value || !!date.value) && reason.value.trim().length > 0;
});

async function confirm() {
  const through = props.mode === 'unlock' && unlockAll.value ? null : date.value;
  try {
    await save.mutateAsync({ code: props.group.code, through, reason: props.mode === 'unlock' ? reason.value.trim() : null, rowVersion: props.group.rowVersion });
    $q.notify({ type: 'positive', message: props.mode === 'lock' ? t('periodLocks.locked', { date: through }) : t('periodLocks.unlocked') });
    emit('close');
  } catch (e) {
    notifyError(e);
  }
}
</script>

<template>
  <q-dialog :model-value="true" persistent :maximized="$q.screen.lt.sm" @update:model-value="emit('close')">
    <q-card :style="$q.screen.lt.sm ? undefined : 'width: 560px; max-width: 95vw'" :data-testid="`period-lock-${mode}-dialog`">
      <q-card-section class="text-h6 wrap-anywhere">{{ t(mode === 'lock' ? 'periodLocks.lockTitle' : 'periodLocks.unlockTitle', { name }) }}</q-card-section>
      <q-card-section class="column q-gutter-y-md">
        <template v-if="mode === 'lock'">
          <DateSelect v-model="date" :label="t('periodLocks.dateLabel')" :error="dateError" required data-testid="period-lock-date" />
          <div class="text-subtitle2">{{ t('periodLocks.checkTitle') }}</div>
          <div v-if="checking" class="text-muted">{{ t('periodLocks.checking') }}</div>
          <template v-else-if="preview">
            <q-markup-table flat bordered dense class="period-lock-check" data-testid="period-lock-check">
              <thead>
                <tr>
                  <th class="text-left">{{ t('periodLocks.colModule') }}</th>
                  <th class="text-right">{{ t('periodLocks.colRecords') }}</th>
                  <th class="text-right">{{ t('periodLocks.colOpen') }}</th>
                </tr>
              </thead>
              <tbody>
                <tr v-for="m in preview.members" :key="m.module">
                  <td class="text-left wrap-anywhere">
                    <router-link :to="`/dynamic/${m.module}`" :aria-label="t('periodLocks.openList')">{{ resolveI18n(m.moduleName, locale) }}</router-link>
                  </td>
                  <template v-if="m.records != null && m.open != null">
                    <td class="text-right">{{ m.records }}</td>
                    <td class="text-right" :class="{ 'text-negative': m.open > 0 }">{{ m.open }}</td>
                  </template>
                  <td v-else colspan="2" class="text-right wrap-anywhere" :class="{ 'text-negative': m.hasOpen }" data-testid="period-lock-uncounted">
                    {{ t(m.hasOpen ? 'periodLocks.uncountedOpen' : m.hasRecords ? 'periodLocks.uncountedRecords' : 'periodLocks.uncountedNone') }}
                  </td>
                </tr>
              </tbody>
            </q-markup-table>
            <div v-if="partial" class="text-caption text-muted" data-testid="period-lock-count-note">{{ t('periodLocks.countNote') }}</div>
            <div v-if="preview.blocked" class="text-negative" data-testid="period-lock-blocked">
              {{ preview.openTotal != null ? t('periodLocks.blocked', { n: preview.openTotal }) : t('periodLocks.blockedUncounted') }}
            </div>
            <div v-else-if="preview.hasOpen" class="text-warning">
              {{ preview.openTotal != null ? t('periodLocks.openAllowed', { n: preview.openTotal }) : t('periodLocks.openAllowedUncounted') }}
            </div>
          </template>
        </template>
        <template v-else>
          <q-checkbox v-model="unlockAll" :label="t('periodLocks.unlockAll')" data-testid="period-unlock-all" />
          <DateSelect
            v-if="!unlockAll" v-model="date" :label="t('periodLocks.unlockDate')" :error="dateError"
            :hint="group.lockedThrough ? t('periodLocks.unlockEarlier', { date: group.lockedThrough }) : undefined" data-testid="period-unlock-date"
          />
          <q-input
            v-model="reason" outlined dense autogrow :label="`${t('periodLocks.reason')} *`" :hint="t('periodLocks.reasonRequired')"
            data-testid="period-unlock-reason"
          />
          <q-banner dense class="bg-warning-soft">{{ t('periodLocks.unlockWarn') }}</q-banner>
        </template>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" @click="emit('close')" />
        <q-btn
          color="primary" no-caps :label="t('periodLocks.confirm')" :disable="!canConfirm" :loading="save.isPending.value"
          data-testid="period-lock-confirm" @click="confirm"
        />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.wrap-anywhere {
  overflow-wrap: anywhere;
}
.period-lock-check {
  max-width: 100%;
}
/* 表格儲存格預設不換行：模組名稱與「看不到筆數」的說明要能折行，390 寬才不橫捲 */
.period-lock-check td.wrap-anywhere {
  white-space: normal;
}
</style>
