<script setup lang="ts">
import { useI18n } from 'vue-i18n';
import type { ExportNameFillGroup } from 'src/services/api/dynamic-api';

// 匯出後的警告對話框：缺繁中而補值的名稱依種類分組列出全部（#128），其他警告（略過的設定等）另列（#191）；有項目才打開
withDefaults(defineProps<{ groups: ExportNameFillGroup[]; others?: string[] }>(), { others: () => [] });
defineEmits<{ close: [] }>();
const { t, te } = useI18n();
const kindLabel = (kind: string) => (te(`apps.exportFill.kind.${kind}`) ? t(`apps.exportFill.kind.${kind}`) : kind);
</script>

<template>
  <q-dialog :model-value="groups.length > 0 || others.length > 0" @update:model-value="$emit('close')">
    <q-card class="export-fill column no-wrap" data-testid="export-fill-dialog">
      <q-card-section>
        <div class="text-subtitle1">{{ t(others.length ? 'apps.exportFill.titleWarnings' : 'apps.exportFill.title') }}</div>
        <div v-if="groups.length" class="text-caption text-muted">{{ t('apps.exportFill.hint') }}</div>
      </q-card-section>
      <q-card-section class="export-fill__list scroll q-pt-none">
        <div v-for="g in groups" :key="g.kind" class="q-mb-sm" data-testid="export-fill-group">
          <div class="text-weight-medium" data-testid="export-fill-kind">
            {{ t('apps.exportFill.heading', { kind: kindLabel(g.kind), n: g.names.length }) }}
          </div>
          <ul class="export-fill__names">
            <li v-for="n in g.names" :key="n" data-testid="export-fill-name">{{ n }}</li>
          </ul>
        </div>
        <div v-if="others.length">
          <div v-if="groups.length" class="text-weight-medium q-mt-md">{{ t('apps.exportFill.otherHeading', { n: others.length }) }}</div>
          <ul class="export-fill__names">
            <li v-for="(w, i) in others" :key="i" data-testid="export-other-warning">{{ w }}</li>
          </ul>
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('apps.upgrade.close')" data-testid="export-fill-close" @click="$emit('close')" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.export-fill { width: min(90vw, 36rem); max-height: 80vh; }
/* 只有清單捲動，標題與關閉鈕一直看得到 */
.export-fill__list { flex: 1 1 auto; min-height: 0; }
.export-fill__names { margin: 0.25rem 0 0; padding-left: 1.25rem; overflow-wrap: anywhere; }
</style>
