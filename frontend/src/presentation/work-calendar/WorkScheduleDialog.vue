<script setup lang="ts">
import { reactive, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useSaveWorkSchedule } from 'src/application/dynamic/queries/work-calendar-queries';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import type { I18nText } from 'src/domain/dynamic/types';
import { WEEK_DAY_KINDS, type WeekDayKind, type WorkSchedule, type WorkScheduleInput } from 'src/domain/dynamic/work-calendar-types';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';

// 班別新增與編輯（HRM 設計 §6.1）：代號建立後不能改；上下班時間、休息時段（上限由伺服器給）、週一到週日各是上班、休息或例假。
// 下班早於上班視為跨午夜。預設班別不能直接取消預設或停用，要改設別的班別為預設。新增時以目前的預設班別當範本，不另寫一份預設時間。390 寬全螢幕。
const props = defineProps<{ schedule: WorkSchedule | null; template: WorkSchedule | undefined; maxBreaks: number; nextSortOrder: number }>();
const emit = defineEmits<{ close: [] }>();
const { t } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const save = useSaveWorkSchedule();
const WEEK = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'] as const;

const s = props.schedule;
const base = s ?? props.template;
const original: I18nText | undefined = s ? { ...s.name } : undefined;
const form = reactive<WorkScheduleInput>({
  code: s?.code ?? '',
  name: s ? { ...s.name } : {},
  start: base?.start ?? '',
  end: base?.end ?? '',
  breaks: base?.breaks.map((b) => ({ ...b })) ?? [],
  weekPattern: base ? [...base.weekPattern] : WEEK.map((): WeekDayKind => 'work'),
  isDefault: s?.isDefault ?? false,
  active: s?.active ?? true,
  sortOrder: s?.sortOrder ?? props.nextSortOrder,
});
const errors = ref<Record<string, string[]>>({});
const kindOptions = WEEK_DAY_KINDS.map((k) => ({ value: k, label: t(`workCalendar.kind.${k}`) }));
const fieldError = (key: string) => errors.value[key]?.join(' ');

async function submit() {
  errors.value = {};
  try {
    await save.mutateAsync({ id: s?.id, body: { ...form, code: form.code.trim() } });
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
    <q-card :style="$q.screen.lt.sm ? undefined : 'width: 640px; max-width: 95vw'" data-testid="work-schedule-dialog">
      <q-card-section class="text-h6">{{ s ? t('workCalendar.scheduleEdit') : t('workCalendar.scheduleNew') }}</q-card-section>
      <q-card-section class="column q-gutter-y-md">
        <q-input
          v-model="form.code" outlined dense :readonly="!!s" :label="`${t('workCalendar.code')} *`" :hint="s ? t('workCalendar.codeLocked') : t('workCalendar.codeHint')"
          :error="!!fieldError('code')" :error-message="fieldError('code')" data-testid="work-schedule-code"
        />
        <I18nTextInput v-model="form.name" :original="original" :label="t('workCalendar.name')" :error="fieldError('name')" />
        <div class="row q-col-gutter-sm">
          <div class="col-6">
            <q-input
              v-model="form.start" type="time" outlined dense :label="t('workCalendar.start')" :error="!!fieldError('start')" :error-message="fieldError('start')"
              data-testid="work-schedule-start"
            />
          </div>
          <div class="col-6">
            <q-input
              v-model="form.end" type="time" outlined dense :label="t('workCalendar.end')" :hint="t('workCalendar.endHint')" :error="!!fieldError('end')"
              :error-message="fieldError('end')" data-testid="work-schedule-end"
            />
          </div>
        </div>

        <div class="column q-gutter-y-sm">
          <div class="row items-center">
            <div class="text-subtitle2 col">{{ t('workCalendar.breaks') }}</div>
            <q-btn
              flat dense no-caps icon="add" color="primary" :label="t('workCalendar.addBreak')" :disable="form.breaks.length >= maxBreaks"
              data-testid="work-schedule-add-break" @click="form.breaks.push({ start: form.start, end: form.start })"
            >
              <q-tooltip v-if="form.breaks.length >= maxBreaks">{{ t('workCalendar.breaksMax', { n: maxBreaks }) }}</q-tooltip>
            </q-btn>
          </div>
          <div v-if="!form.breaks.length" class="text-muted text-caption">{{ t('workCalendar.noBreaks') }}</div>
          <div v-for="(b, i) in form.breaks" :key="i" class="row q-col-gutter-sm items-center no-wrap" :data-testid="`work-schedule-break-${i}`">
            <div class="col">
              <q-input v-model="b.start" type="time" outlined dense :label="t('workCalendar.breakStart')" />
            </div>
            <div class="col">
              <q-input v-model="b.end" type="time" outlined dense :label="t('workCalendar.breakEnd')" />
            </div>
            <div class="col-auto">
              <q-btn flat round dense icon="delete" :aria-label="t('workCalendar.removeBreak')" @click="form.breaks.splice(i, 1)" />
            </div>
          </div>
          <div v-if="fieldError('breaks')" class="text-negative text-caption">{{ fieldError('breaks') }}</div>
        </div>

        <div class="column q-gutter-y-sm">
          <div class="text-subtitle2">{{ t('workCalendar.weekPattern') }}</div>
          <div class="week-grid">
            <q-select
              v-for="(d, i) in WEEK" :key="d" v-model="form.weekPattern[i]" :options="kindOptions" emit-value map-options outlined dense
              :label="t(`policies.choices.${d}`)" :data-testid="`work-schedule-week-${i}`"
            />
          </div>
          <div v-if="fieldError('weekPattern')" class="text-negative text-caption">{{ fieldError('weekPattern') }}</div>
        </div>

        <q-toggle
          v-model="form.isDefault" :disable="!!s?.isDefault" :label="t('workCalendar.isDefault')" data-testid="work-schedule-default"
        />
        <div v-if="s?.isDefault" class="text-caption text-muted">{{ t('workCalendar.defaultHint') }}</div>
        <div v-if="fieldError('isDefault')" class="text-negative text-caption">{{ fieldError('isDefault') }}</div>
        <q-toggle v-model="form.active" :disable="form.isDefault" :label="t('workCalendar.active')" data-testid="work-schedule-active" />
        <div v-if="fieldError('active')" class="text-negative text-caption">{{ fieldError('active') }}</div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" @click="emit('close')" />
        <q-btn color="primary" no-caps :label="t('workCalendar.save')" :loading="save.isPending.value" data-testid="work-schedule-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.week-grid {
  display: grid;
  grid-template-columns: repeat(auto-fill, minmax(120px, 1fr));
  gap: 8px;
}
</style>
