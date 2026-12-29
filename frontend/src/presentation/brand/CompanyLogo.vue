<script setup lang="ts">
import { computed } from 'vue';
import { brandLogoUrl } from 'src/services/theme/brand-logo';
import { useThemeStore } from 'src/stores/use-theme-store';

// 客戶 Logo（階段 5 設計 §11.2）。放在 store 的 showLogo 為真時；載入失敗由 store 記下：深色版失敗改用淺色版加底板，淺色版也失敗才由呼叫端退回表匠標誌。
const props = defineProps<{
  /** 所在位置是深色底：有深色版就用，沒有就把淺色版放在白色圓角底板上。 */
  dark: boolean;
  /** 旁邊沒有公司名稱文字時的替代文字。 */
  alt?: string;
}>();
const theme = useThemeStore();
const variant = computed(() => (props.dark && theme.logoUsable('dark') ? 'dark' : 'light'));
</script>

<template>
  <img
    v-if="theme.brand" class="company-logo" :class="{ 'company-logo-plate': dark && variant === 'light' }"
    :src="brandLogoUrl(variant, theme.brand)" :alt="alt ?? ''" data-testid="company-logo" @error="theme.logoFailed(variant)"
  >
</template>

<style scoped>
.company-logo {
  object-fit: contain;
}
.company-logo-plate {
  background: var(--t-brand-plate);
  border-radius: 6px;
  padding: 3px 6px;
}
</style>
