<script setup lang="ts">
import { ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useSetCalendarDay } from 'src/application/dynamic/queries/work-calendar-queries';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import type { I18nText } from 'src/domain/dynamic/types';
import type { CalendarDay, CalendarDayKind, WeekDayKind } from 'src/domain/dynamic/work-calendar-types';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';

// 設定一天的例外（HRM 設計 §6.2）：照班別（移除例外）、放假、補班；名稱選填（例：元旦、補班）。
const props = defineProps<{ date: string; current: CalendarDay | undefined; scheduleKind: WeekDayKind }>();
const emit = defineEmits<{ close: [] }>();
const { t } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const save = useSetCalendarDay();

const kind = ref<CalendarDayKind | 'none'>(props.current?.kind ?? 'none');
const name = ref<I18nText>({ ...(props.current?.name ?? {}) });
const errors = ref<Record<string, string[]>>({});
const options = [
  { value: 'none', label: t('workCalendar.followSchedule', { kind: t(`workCalendar.kind.${props.scheduleKind}`) }) },
  { value: 'holiday', label: t('workCalendar.kind.holiday') },
  { value: 'workday', label: t('workCalendar.kind.workday') },
];

async function submit() {
  errors.value = {};
  try {
    await save.mutateAsync({ date: props.date, kind: kind.value === 'none' ? null : kind.value, name: kind.value === 'none' ? {} : name.value });
    $q.notify({ type: 'positive', message: t('workCalendar.saved') });
    emit('close');
  } catch (e) {
    const err = e as { errors?: Record<string, string[]> };
    if (err.errors) errors.value = err.errors;
    notifyError(e);
  }
}
</script>

<template>
  <q-dialog :model-value="true" persistent :maximized="$q.screen.lt.sm" @update:model-value="emit('close')">
    <q-card :style="$q.screen.lt.sm ? undefined : 'width: 480px; max-width: 95vw'" data-testid="calendar-day-dialog">
      <q-card-section class="text-h6">{{ t('workCalendar.dayTitle', { date }) }}</q-card-section>
      <q-card-section class="column q-gutter-y-md">
        <q-option-group v-model="kind" :options="options" type="radio" data-testid="calendar-day-kind" />
        <div v-if="errors.kind" class="text-negative text-caption">{{ errors.kind.join(' ') }}</div>
        <I18nTextInput
          v-if="kind !== 'none'" v-model="name" optional :label="t('workCalendar.dayName')" :hint="t('workCalendar.dayNameHint')"
          :error="errors.name?.join(' ')"
        />
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" @click="emit('close')" />
        <q-btn color="primary" no-caps :label="t('workCalendar.save')" :loading="save.isPending.value" data-testid="calendar-day-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
