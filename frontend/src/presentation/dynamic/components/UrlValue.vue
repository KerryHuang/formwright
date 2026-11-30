<script setup lang="ts">
import { computed } from 'vue';

/** url 欄位的唯讀值。安全守衛：只有 http／https 開頭才給 href，其他（例如 javascript:）一律純文字。 */
const props = defineProps<{ value: unknown }>();
const text = computed(() => String(props.value ?? ''));
const linkable = computed(() => /^https?:\/\//i.test(text.value));
</script>

<template>
  <!-- stop：整列、整張卡片可點時，點連結不同時開記錄 -->
  <a v-if="linkable" :href="text" target="_blank" rel="noopener noreferrer" @click.stop>{{ text }}</a>
  <template v-else>{{ text }}</template>
</template>
