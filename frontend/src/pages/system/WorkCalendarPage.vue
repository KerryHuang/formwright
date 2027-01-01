<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useDeleteWorkSchedule, useWorkCalendar } from 'src/application/dynamic/queries/work-calendar-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope, useOpenedDialog } from 'src/components/framework/useDialogScope';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { addMonths, startOfMonth } from 'src/domain/dynamic/task-gantt';
import {
  effectiveKind, isOffDay, mondayIndex, monthCells, type CalendarDay, type WeekDayKind, type WorkSchedule,
} from 'src/domain/dynamic/work-calendar-types';
import CalendarDayDialog from 'src/presentation/work-calendar/CalendarDayDialog.vue';
import CalendarImportDialog from 'src/presentation/work-calendar/CalendarImportDialog.vue';
import WorkScheduleDialog from 'src/presentation/work-calendar/WorkScheduleDialog.vue';
import { isForbidden } from 'src/services/api/http';

// 工作日曆頁（HRM 設計 §6.2）：兩個分頁——「日曆」月曆（點一天設例外）、「班別」清單。登入者都可讀；
// 維護（設例外、匯入、班別）只限系統管理員，伺服器把關，畫面只藏按鈕。月曆 820 起七欄格子，390 改成當月逐日清單。
const { t, locale } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const me = useMe();
const cal = useWorkCalendar();
const remove = useDeleteWorkSchedule();
// 系統管理員或「組織管理」持有者能維護（HRM 設計 §6.2、§7.3）；權限以後端算好的 me 為準
const canEdit = computed(() => !!me.data.value?.isSystemAdmin || !!me.data.value?.organizationAdmin);
const forbidden = computed(() => isForbidden(cal.error.value));
const data = computed(() => cal.data.value);

const tab = ref<'calendar' | 'schedules'>('calendar');
const shownMonth = ref<string | null>(null);
const month = computed(() => shownMonth.value ?? startOfMonth(data.value?.today ?? '1970-01-01'));
const exceptions = computed(() => new Map((data.value?.days ?? []).map((d) => [d.date, d])));
const defaultSchedule = computed(() => data.value?.schedules.find((s) => s.isDefault));
const cells = computed(() => (data.value ? monthCells(month.value, data.value.weekStart) : []));
const monthDays = computed(() => cells.value.filter((d) => d.startsWith(month.value.slice(0, 8))));
const WEEK = ['monday', 'tuesday', 'wednesday', 'thursday', 'friday', 'saturday', 'sunday'];
const weekdayLabel = (iso: string) => t(`policies.choices.${WEEK[mondayIndex(iso)]}`);
const kindOf = (iso: string) => effectiveKind(iso, exceptions.value, defaultSchedule.value);
const scheduleKind = (iso: string): WeekDayKind => defaultSchedule.value?.weekPattern[mondayIndex(iso)] ?? 'work';
const dayName = (d: CalendarDay | undefined) => (d ? resolveI18n(d.name, locale.value) : '');
const monthLabel = computed(() => t('workCalendar.month', { y: Number(month.value.slice(0, 4)), m: Number(month.value.slice(5, 7)) }));
const shift = (n: number) => (shownMonth.value = addMonths(month.value, n));

const editingDay = ref<string | null>(null);
const editingSchedule = ref<{ schedule: WorkSchedule | null } | null>(null);
const importing = ref(false);
const nextSortOrder = computed(() => Math.max(0, ...(data.value?.schedules ?? []).map((s) => s.sortOrder)) + 1);

function openDay(iso: string) {
  if (canEdit.value) editingDay.value = iso;
}

const breaksText = (s: WorkSchedule) => s.breaks.map((b) => `${b.start}–${b.end}`).join(t('common.listSeparator')) || t('workCalendar.noBreaks');
const weekText = (s: WorkSchedule) =>
  WEEK.map((d, i) => `${t(`policies.choices.${d}`)} ${t(`workCalendar.kind.${s.weekPattern[i]}`)}`).join(t('common.listSeparator'));

const confirming = useOpenedDialog();
function confirmDelete(s: WorkSchedule) {
  confirming.track($q.dialog({ message: t('workCalendar.deleteConfirm', { name: resolveI18n(s.name, locale.value) }), cancel: true, persistent: true })).onOk(async () => {
    try {
      await remove.mutateAsync(s.id);
    } catch (e) {
      notifyError(e);
    }
  });
}

useDialogScope({ denied: () => forbidden.value }, () => {
  editingDay.value = null;
  editingSchedule.value = null;
  importing.value = false;
  confirming.hide();
});
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="cal.isError.value" class="text-negative">{{ t('ops.loadFailed') }}</div>
    <div v-else-if="!data" class="text-muted">{{ t('designer.loading') }}</div>
    <div v-else class="column no-wrap q-gutter-y-md">
      <div class="row items-center q-gutter-sm">
        <div class="text-h6 col">{{ t('workCalendar.title') }}</div>
        <q-btn
          v-if="canEdit && tab === 'calendar'" outline color="primary" no-caps icon="upload_file" :label="t('workCalendar.import')"
          data-testid="work-calendar-import" @click="importing = true"
        />
        <q-btn
          v-if="canEdit && tab === 'schedules'" color="primary" no-caps icon="add" :label="t('workCalendar.scheduleNew')"
          data-testid="work-schedule-add" @click="editingSchedule = { schedule: null }"
        />
      </div>
      <div class="text-caption text-muted">{{ t('workCalendar.hint') }}</div>
      <q-tabs v-model="tab" dense align="left" no-caps active-color="primary" indicator-color="primary">
        <q-tab name="calendar" :label="t('workCalendar.tabCalendar')" data-testid="work-calendar-tab-calendar" />
        <q-tab name="schedules" :label="t('workCalendar.tabSchedules')" data-testid="work-calendar-tab-schedules" />
      </q-tabs>

      <template v-if="tab === 'calendar'">
        <div class="row items-center no-wrap q-gutter-sm">
          <q-btn flat round dense icon="chevron_left" :aria-label="t('workCalendar.prevMonth')" data-testid="work-calendar-prev" @click="shift(-1)" />
          <div class="text-subtitle1" data-testid="work-calendar-month">{{ monthLabel }}</div>
          <q-btn flat round dense icon="chevron_right" :aria-label="t('workCalendar.nextMonth')" data-testid="work-calendar-next" @click="shift(1)" />
          <q-btn flat dense no-caps color="primary" :label="t('workCalendar.today')" @click="shownMonth = null" />
        </div>
        <div class="row q-gutter-sm text-caption">
          <span class="legend legend-off">{{ t('workCalendar.legendOff') }}</span>
          <span class="legend legend-exception">{{ t('workCalendar.legendException') }}</span>
          <span v-if="canEdit" class="text-muted">{{ t('workCalendar.clickHint') }}</span>
        </div>

        <q-list v-if="$q.screen.lt.sm" bordered separator class="rounded-borders" data-testid="work-calendar-list">
          <q-item
            v-for="d in monthDays" :key="d" :clickable="canEdit" :class="{ 'day-off': isOffDay(kindOf(d)), 'day-today': d === data.today }"
            :data-testid="`work-calendar-day-${d}`" @click="openDay(d)"
          >
            <q-item-section avatar class="text-weight-medium">{{ Number(d.slice(8)) }}</q-item-section>
            <q-item-section>
              <q-item-label>{{ weekdayLabel(d) }}　{{ t(`workCalendar.kind.${kindOf(d)}`) }}</q-item-label>
              <q-item-label v-if="exceptions.get(d)" caption class="wrap-anywhere">
                <q-icon name="event_note" class="legend-exception-icon" /> {{ dayName(exceptions.get(d)) }}
              </q-item-label>
            </q-item-section>
          </q-item>
        </q-list>
        <div v-else class="month-grid" data-testid="work-calendar-grid">
          <div v-for="d in cells.slice(0, 7)" :key="`h-${d}`" class="month-head text-caption text-muted">{{ weekdayLabel(d) }}</div>
          <div
            v-for="d in cells" :key="d" class="month-cell"
            :class="{ 'other-month': !d.startsWith(month.slice(0, 8)), 'day-off': isOffDay(kindOf(d)), 'day-today': d === data.today, clickable: canEdit }"
            :role="canEdit ? 'button' : undefined" :tabindex="canEdit ? 0 : undefined" :data-testid="`work-calendar-day-${d}`"
            @click="openDay(d)" @keydown.enter="openDay(d)"
          >
            <div class="row items-center no-wrap">
              <span class="text-weight-medium">{{ Number(d.slice(8)) }}</span>
              <q-icon v-if="exceptions.get(d)" name="event_note" size="14px" class="q-ml-xs legend-exception-icon" />
            </div>
            <div class="text-caption ellipsis">{{ t(`workCalendar.kind.${kindOf(d)}`) }}</div>
            <div v-if="exceptions.get(d)" class="text-caption ellipsis">{{ dayName(exceptions.get(d)) }}</div>
          </div>
        </div>
      </template>

      <div v-else class="schedule-grid" data-testid="work-schedules">
        <q-card v-for="s in data.schedules" :key="s.id" flat bordered :data-testid="`work-schedule-${s.code}`">
          <q-card-section class="column q-gutter-y-xs">
            <div class="row items-center q-gutter-sm">
              <div class="text-subtitle1 wrap-anywhere">{{ resolveI18n(s.name, locale) }}</div>
              <span class="text-caption text-muted">{{ s.code }}</span>
              <q-badge v-if="s.isDefault" color="primary">{{ t('workCalendar.default') }}</q-badge>
              <q-badge v-if="!s.active" color="muted">{{ t('workCalendar.inactive') }}</q-badge>
            </div>
            <div>
              {{ s.start }}–{{ s.end }}
              <span v-if="s.end <= s.start" class="text-caption text-muted">（{{ t('workCalendar.overnight') }}）</span>
              · {{ t('workCalendar.dailyHours', { n: s.dailyHours }) }}
            </div>
            <div class="text-caption wrap-anywhere">{{ t('workCalendar.breaks') }}：{{ breaksText(s) }}</div>
            <div class="text-caption text-muted wrap-anywhere">{{ weekText(s) }}</div>
          </q-card-section>
          <q-card-actions v-if="canEdit" class="row wrap">
            <q-btn flat no-caps icon="edit" :label="t('workCalendar.edit')" :data-testid="`work-schedule-edit-${s.code}`" @click="editingSchedule = { schedule: s }" />
            <q-btn
              v-if="!s.isDefault" flat no-caps color="negative" icon="delete" :label="t('workCalendar.delete')" :data-testid="`work-schedule-delete-${s.code}`"
              @click="confirmDelete(s)"
            />
          </q-card-actions>
        </q-card>
      </div>
    </div>
    <CalendarDayDialog
      v-if="editingDay" :date="editingDay" :current="exceptions.get(editingDay)" :schedule-kind="scheduleKind(editingDay)" @close="editingDay = null"
    />
    <WorkScheduleDialog
      v-if="editingSchedule && data" :schedule="editingSchedule.schedule" :template="defaultSchedule" :max-breaks="data.maxBreaks"
      :next-sort-order="nextSortOrder" @close="editingSchedule = null"
    />
    <CalendarImportDialog v-if="importing" @close="importing = false" />
  </q-page>
</template>

<style scoped>
.month-grid {
  display: grid;
  grid-template-columns: repeat(7, minmax(0, 1fr));
  gap: 4px;
}
.month-head {
  text-align: center;
}
.month-cell {
  min-height: 72px;
  padding: 4px 6px;
  border: 1px solid var(--t-border);
  border-radius: var(--t-radius);
  min-width: 0;
}
.month-cell.clickable {
  cursor: pointer;
}
.month-cell.other-month {
  opacity: 0.45;
}
.day-off {
  color: var(--q-negative);
}
.day-today {
  outline: 2px solid var(--t-primary);
  outline-offset: -2px;
}
.legend-off {
  color: var(--q-negative);
}
.legend-exception-icon,
.legend-exception::before {
  color: var(--t-primary);
}
.legend-exception::before {
  content: '◆ ';
}
.schedule-grid {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 16px;
}
@media (min-width: 1200px) {
  .schedule-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}
.wrap-anywhere {
  overflow-wrap: anywhere;
}
</style>
