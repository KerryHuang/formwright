<script setup lang="ts">
import { useI18n } from 'vue-i18n';

/** 區塊載入失敗：說明加「重新載入」，不和「沒有資料」混在一起。 */
defineProps<{ message?: string; loading?: boolean }>();
const emit = defineEmits<{ retry: [] }>();
const { t } = useI18n();
</script>

<template>
  <div class="load-failed text-negative" role="alert">
    <span>{{ message ?? t('dynamic.loadFailed') }}</span>
    <q-btn flat dense no-caps color="primary" :label="t('dynamic.reload')" :loading="loading" data-testid="load-retry" @click="emit('retry')" />
  </div>
</template>

<style scoped>
.load-failed { display: flex; flex-wrap: wrap; align-items: center; gap: 0.25rem 0.5rem; min-width: 0; overflow-wrap: anywhere; }
</style>
