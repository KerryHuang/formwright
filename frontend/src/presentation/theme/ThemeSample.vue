<script setup lang="ts">
import { useI18n } from 'vue-i18n';
import type { BrandTokens } from 'src/domain/theme/brand-color';
import type { ResolvedMode, ThemeStyle } from 'src/domain/theme/theme-model';

/** 一種風格×模式的小樣本；tokens 給還沒儲存的主色預覽用。 */
defineProps<{ sampleStyle: ThemeStyle; mode: ResolvedMode; tokens?: BrandTokens }>();
const { t } = useI18n();
</script>

<template>
  <div
    :data-style="sampleStyle" :data-mode="mode" class="theme-sample"
    :style="tokens && { '--t-primary': tokens.primary, '--t-on-primary': tokens.onPrimary, '--t-primary-text': tokens.primaryText }"
  >
    <div class="theme-sample__bar" />
    <div class="theme-sample__text">{{ t('theme.sampleText') }}<span v-if="tokens" class="sample-link">{{ t('theme.sampleLink') }}</span></div>
    <div class="theme-sample__chip" />
  </div>
</template>

<style scoped>
.sample-link { margin-left: 8px; color: var(--t-primary-text); text-decoration: underline; }
</style>
