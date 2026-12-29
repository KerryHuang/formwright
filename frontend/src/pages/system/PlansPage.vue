<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { usePlanSettings } from 'src/application/dynamic/queries/plan-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import PlanScheduleCard from 'src/presentation/dynamic/plans/PlanScheduleCard.vue';
import { isForbidden } from 'src/services/api/http';

// 計畫排程（s4p 設計 §8.5）：已安裝的每個計畫一張卡。執行身分等於借用那個人的權限，所以只有系統管理員能看與改。
const { t } = useI18n();
const settings = usePlanSettings();
const plans = computed(() => settings.data.value?.plans ?? []);
const forbidden = computed(() => isForbidden(settings.error.value));
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="settings.isError.value" class="text-negative">{{ t('ops.loadFailed') }}</div>
    <div v-else-if="!settings.data.value" class="text-muted">{{ t('designer.loading') }}</div>
    <div v-else class="column no-wrap q-gutter-y-md plans-page">
      <div class="text-h6">{{ t('plans.title') }}</div>
      <div class="text-caption text-muted">{{ t('plans.hint') }}</div>
      <div v-if="!plans.length" class="text-muted" data-testid="plans-empty">{{ t('plans.empty') }}</div>
      <PlanScheduleCard v-for="p in plans" :key="p.key" :plan="p" :users="settings.data.value.users" @stale="settings.refetch()" />
    </div>
  </q-page>
</template>

<style scoped>
.plans-page {
  max-width: 900px;
}
</style>
