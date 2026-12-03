<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import type { AmendmentSummary } from 'src/domain/dynamic/types';

/** 標題旁的變更標籤（s2f §4.7）：變更中寫「變更中（第 N 次）」，已變更過寫「變更 N」，沒變更過不顯示。 */
const props = defineProps<{ amendment?: AmendmentSummary | null; count?: number }>();
const { t } = useI18n();
const label = computed(() => (props.amendment ? t('dynamic.amend.badgeOpen', { n: props.amendment.seq })
  : props.count ? t('dynamic.amend.badge', { n: props.count }) : ''));
</script>

<template>
  <q-badge v-if="label" outline color="accent" class="q-ml-sm" :label="label" data-testid="amendment-badge" />
</template>
