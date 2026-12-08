<script setup lang="ts">
import { useI18n } from 'vue-i18n';

// 「會送出哪些內容」可展開說明（O3 設計 §13.1）：維運中心分頁與安裝精靈共用同一段文字與同一組 i18n 鍵（ops.center.whitelist.*）
const { t } = useI18n();
const ITEMS = [
  'installationId', 'label', 'version', 'database', 'os', 'container', 'fingerprint', 'source', 'exceptionType', 'route', 'frames', 'count', 'times', 'versions',
] as const;
</script>

<template>
  <q-expansion-item dense :label="t('ops.center.whitelist.title')" header-class="text-primary" data-testid="telemetry-whitelist">
    <div class="q-pa-sm column no-wrap q-gutter-y-xs">
      <div class="text-caption">{{ t('ops.center.whitelist.intro') }}</div>
      <ul class="q-my-none q-pl-md text-body2" data-testid="telemetry-whitelist-items">
        <li v-for="k in ITEMS" :key="k">{{ t(`ops.center.whitelist.items.${k}`) }}</li>
      </ul>
      <div class="text-body2" data-testid="telemetry-whitelist-never">{{ t('ops.center.whitelist.never') }}</div>
      <div class="text-body2">{{ t('ops.center.whitelist.anytime') }}</div>
    </div>
  </q-expansion-item>
</template>
