<script setup lang="ts">
import { useI18n } from 'vue-i18n';
import type { PlanOutputLink } from 'src/domain/dynamic/types';

/** 計畫執行產生、讀者看得到的單據（s4p 設計 §8.3）；看不到或已刪除的伺服器不送。 */
defineProps<{ outputs: PlanOutputLink[] | null | undefined }>();
const { t } = useI18n();
</script>

<template>
  <div v-if="outputs?.length" class="q-mb-sm text-muted" style="overflow-wrap: anywhere" data-testid="plan-outputs">
    <q-icon name="link" class="q-mr-sm" aria-hidden="true" />
    <span>{{ t('plans.outputs') }}：</span>
    <template v-for="(o, i) in outputs" :key="`${o.moduleKey}-${o.recordId}`">
      <span v-if="i">{{ t('common.listSeparator') }}</span>
      <router-link :to="`/dynamic/${o.moduleKey}/${o.recordId}`">{{ o.moduleName }} {{ o.title }}</router-link>
    </template>
  </div>
</template>
