<script setup lang="ts">
import { useI18n } from 'vue-i18n';

/**
 * 名單被拒時代替原本的下拉選單（#634）：值留在資料裡，畫面只說沒有權限。
 * 不能只清空選項並停用：`emit-value map-options` 的 QSelect 在選項裡找不到值時，會從自己的快取拿回先前的名稱。
 */
defineProps<{ label?: string; /** 這次開框期間鎖住的名單（`useLockedWhenDenied`）：說明要重新開啟才能改。 */ reopen?: boolean }>();
const { t } = useI18n();
</script>

<template>
  <q-input
    :model-value="t('dynamic.forbidden')" :label="label" :hint="reopen ? t('dynamic.reopenToEdit') : undefined" hide-bottom-space
    readonly disable outlined dense data-testid="denied-field"
  />
</template>
