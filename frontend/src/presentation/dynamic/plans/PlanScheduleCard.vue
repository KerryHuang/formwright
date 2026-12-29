<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useSavePlanSchedule } from 'src/application/dynamic/queries/plan-queries';
import GenericSelect from 'src/components/framework/GenericSelect.vue';
import TimeInput from 'src/components/framework/TimeInput.vue';
import type { PlanSetting, PlanSettings } from 'src/domain/dynamic/plan-types';
import { isStale } from 'src/presentation/dynamic/designer/api-error';
import type { ApiError } from 'src/services/api/http';

/** 一個計畫的排程設定（s4p 設計 §8.5）：啟用、每天幾點、用誰的權限執行。沒宣告排程的計畫只說明不能排程。 */
const props = defineProps<{ plan: PlanSetting; users: PlanSettings['users'] }>();
const emit = defineEmits<{ stale: [] }>();
const { t } = useI18n();
const $q = useQuasar();
const save = useSavePlanSchedule();

const active = ref(false);
const time = ref<string | null>(null);
const runAs = ref<string | null>(null);
const errors = ref<Record<string, string[]>>({});
watch(() => props.plan, (p) => {
  active.value = p.active;
  time.value = p.time ?? null;
  runAs.value = p.runAsUserId ?? null;
  errors.value = {};
}, { immediate: true });

const action = computed(() => props.plan.action || t('plans.run'));
const effectiveTime = computed(() => props.plan.time || props.plan.defaultTime || '');
/** 已停用的執行身分不在可選清單，補一個不能選的項目，畫面才顯示得出是誰。 */
const userOptions = computed(() => {
  const list: { value: string; label: string; disable?: boolean }[] = props.users.map((u) => ({ value: u.userId, label: u.name }));
  const { runAsUserId: id, runAsName: name } = props.plan;
  if (id && !list.some((o) => o.value === id)) list.unshift({ value: id, label: name || id, disable: true });
  return list;
});
const changed = computed(() => active.value !== props.plan.active || time.value !== (props.plan.time ?? null) || runAs.value !== (props.plan.runAsUserId ?? null));

async function onSave() {
  errors.value = {};
  try {
    await save.mutateAsync({
      key: props.plan.key, body: { active: active.value, time: time.value, runAsUserId: runAs.value, rowVersion: props.plan.rowVersion ?? null },
    });
    $q.notify({ type: 'positive', message: t('designer.saved') });
  } catch (e) {
    const err = e as ApiError;
    if (err.status === 400 && err.errors) errors.value = err.errors;
    else if (err.status === 409 && isStale(err)) {
      $q.notify({ type: 'warning', message: t('plans.stale') });
      emit('stale');
    } else $q.notify({ type: 'negative', message: err.message ?? t('designer.saveFailed') });
  }
}
</script>

<template>
  <q-card flat bordered :data-testid="`plan-${plan.key}`">
    <q-card-section class="column q-gutter-y-xs">
      <div class="row items-center q-gutter-sm">
        <div class="text-subtitle1 wrap-anywhere">{{ plan.name }}</div>
        <q-badge v-if="plan.schedulable" :color="plan.active ? 'positive' : 'muted'" :data-testid="`plan-active-${plan.key}`">
          {{ plan.active ? t('plans.on') : t('plans.off') }}
        </q-badge>
      </div>
      <div class="text-caption text-muted">
        {{ plan.appName }}
        <template v-if="plan.moduleKey && plan.moduleName"> · <router-link :to="`/dynamic/${plan.moduleKey}`">{{ plan.moduleName }}</router-link></template>
      </div>
      <div v-if="!plan.appOpen" class="text-caption text-warning" :data-testid="`plan-closed-${plan.key}`">{{ t('plans.appClosed') }}</div>
    </q-card-section>
    <q-separator />
    <q-card-section v-if="!plan.schedulable" class="text-muted" :data-testid="`plan-manual-${plan.key}`">{{ t('plans.manualOnly', { action }) }}</q-card-section>
    <template v-else>
      <q-card-section class="column q-gutter-y-sm">
        <q-banner v-if="plan.closedByChange" dense class="bg-warning-soft" :data-testid="`plan-changed-${plan.key}`">{{ t('plans.closedByChange') }}</q-banner>
        <q-toggle v-model="active" :label="t('plans.active')" :data-testid="`plan-toggle-${plan.key}`" />
        <div class="row q-col-gutter-md">
          <div class="col-12 col-md-5" :data-testid="`plan-time-${plan.key}`">
            <TimeInput v-model="time" :label="t('plans.time')" :error="errors.time?.[0]" />
            <div class="text-caption text-muted">{{ t('plans.timeHint', { time: plan.defaultTime ?? '' }) }}</div>
          </div>
          <div class="col-12 col-md-7" :data-testid="`plan-user-${plan.key}`">
            <GenericSelect
              :model-value="runAs" :options="userOptions" :label="t('plans.runAs')" :error="errors.runAsUserId?.[0]"
              @update:model-value="(v) => (runAs = (v as string | null) || null)"
            />
            <div v-if="plan.runAsInactive" class="text-caption text-negative" :data-testid="`plan-user-inactive-${plan.key}`">
              {{ t('plans.runAsInactive', { name: plan.runAsName ?? '' }) }}
            </div>
            <div class="text-caption text-muted">{{ t('plans.runAsHint') }}</div>
          </div>
        </div>
        <div class="text-caption text-muted">{{ t('plans.lateHint') }}</div>
        <div v-if="plan.ranToday" :data-testid="`plan-ran-${plan.key}`">{{ plan.active && plan.appOpen ? t('plans.ranToday', { time: effectiveTime, action }) : t('plans.ranTodayOff') }}</div>
        <div class="text-caption text-muted" :data-testid="`plan-last-${plan.key}`">
          {{ plan.lastRunDate ? t('plans.last', { date: plan.lastRunDate, result: t(`plans.result.${plan.lastResult ?? 'succeeded'}`) }) : t('plans.never') }}
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn color="primary" no-caps :label="t('dynamic.save')" :disable="!changed && !plan.closedByChange" :loading="save.isPending.value" :data-testid="`plan-save-${plan.key}`" @click="onSave" />
      </q-card-actions>
    </template>
  </q-card>
</template>

<style scoped>
.wrap-anywhere { overflow-wrap: anywhere; }
</style>
