<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { MasterNotApplied } from 'src/services/api/dynamic-api';
import { useNotApplied } from './not-applied';

/** 開啟或更新積木包時，套件對共用主檔的權限裡沒有套用的項目與原因（#570），依對應到的群組分組。`done`：已經做完，不是預覽。 */
const props = defineProps<{ rows: MasterNotApplied[]; done?: boolean }>();
const { t, locale } = useI18n();
const { notAppliedLine } = useNotApplied();
const groups = computed(() => {
  const byGroup = new Map<string, { name: string; lines: string[] }>();
  for (const r of props.rows) {
    const name = resolveI18n(r.groupName, locale.value);
    const key = `${r.groupId ?? ''}:${name}`;
    const g = byGroup.get(key) ?? { name, lines: [] };
    g.lines.push(notAppliedLine(r.item));
    byGroup.set(key, g);
  }
  return [...byGroup.entries()].map(([key, g]) => ({ key, ...g }));
});
</script>

<template>
  <div v-if="rows.length" class="master-not-applied q-mb-md" data-testid="master-not-applied">
    <div class="text-subtitle2">{{ t(done ? 'apps.masterNotApplied.done' : 'apps.masterNotApplied.title') }}</div>
    <div class="text-caption text-muted">{{ t('apps.masterNotApplied.hint') }}</div>
    <div v-for="g in groups" :key="g.key" data-testid="master-not-applied-group">
      <div class="text-body2 text-weight-medium q-mt-xs">{{ t('apps.masterNotApplied.group', { name: g.name }) }}</div>
      <ul class="master-not-applied__list text-body2"><li v-for="(line, i) in g.lines" :key="i" data-testid="master-not-applied-item">{{ line }}</li></ul>
    </div>
  </div>
</template>

<style scoped>
.master-not-applied { overflow-wrap: anywhere; }
.master-not-applied__list { margin: 0.25rem 0 0.5rem; padding-left: 1.25rem; }
</style>
