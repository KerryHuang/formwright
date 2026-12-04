<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import type { RecordOriginInfo } from 'src/domain/dynamic/types';

/** 事件建立的記錄（例如庫存異動）的來源單據；讀不到來源時只說明、不給名稱與連結。 */
const props = defineProps<{ origin: RecordOriginInfo | null | undefined }>();
const { t } = useI18n();
const link = computed(() => (props.origin?.readable && props.origin.moduleKey && props.origin.recordId
  ? `/dynamic/${props.origin.moduleKey}/${props.origin.recordId}` : null));
const text = computed(() => {
  const o = props.origin;
  if (!o?.readable) return t('dynamic.origin.hidden');
  const line = o.lineSeq ? t('dynamic.origin.line', { n: o.lineSeq }) : null;
  return [o.moduleName, o.title, line].filter(Boolean).join(' ');
});
</script>

<template>
  <div v-if="origin" class="q-mb-sm text-muted" style="overflow-wrap: anywhere" data-testid="record-origin">
    <q-icon name="link" class="q-mr-sm" aria-hidden="true" />
    <span>{{ t('dynamic.origin.label') }}：</span>
    <router-link v-if="link" :to="link">{{ text }}</router-link>
    <span v-else>{{ text }}</span>
  </div>
</template>
