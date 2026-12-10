<script setup lang="ts">
import { useI18n } from 'vue-i18n';
import type { PeriodLockHistoryItem } from 'src/domain/dynamic/period-lock-types';
import { formatTime } from 'src/domain/ops/ops-format';

// 鎖定組歷程的一串項目：時間、誰、動作、鎖定日從哪天到哪天、原因。卡片的最近 5 筆與「看全部」共用。
defineProps<{ items: PeriodLockHistoryItem[] }>();
const { t, te } = useI18n();
const actionName = (a: string) => (te(`periodLocks.action.${a}`) ? t(`periodLocks.action.${a}`) : a);
</script>

<template>
  <div v-if="!items.length" class="text-caption text-muted">{{ t('periodLocks.historyEmpty') }}</div>
  <ul v-else class="q-my-none q-pl-md text-caption period-lock-history">
    <li v-for="(h, i) in items" :key="i">
      <span>{{ formatTime(h.time) }} · {{ h.userId }} · {{ actionName(h.action) }}</span>
      <span v-if="h.action !== 'define'">
        · {{ t('periodLocks.historyRange', { from: h.from ?? t('periodLocks.none'), to: h.to ?? t('periodLocks.none') }) }}
      </span>
      <span v-if="h.reason" class="text-muted"> · {{ h.reason }}</span>
    </li>
  </ul>
</template>

<style scoped>
.period-lock-history {
  overflow-wrap: anywhere;
}
</style>
