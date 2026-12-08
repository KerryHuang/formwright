<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { ApprovalSubstitution } from 'src/services/api/dynamic-api';

/**
 * 略過的群組對簽核流程的影響（px1c）：依群組分組列出每一處由備援頂替或不通知的地方。
 * 開啟前（預覽）只列清單；開啟後（`links`）每筆多一個「到設計器調整」連結。
 * 字串由這裡依目前語系組，不讀後端的 warnings。階段 5 v4 的積木包詳細頁沿用這個元件。
 */
const props = defineProps<{ substitutions: ApprovalSubstitution[]; links?: boolean }>();
const { t, locale } = useI18n();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);

const groups = computed(() => {
  const byGroup = new Map<string, { code: string; name: ApprovalSubstitution['groupName']; items: ApprovalSubstitution[] }>();
  for (const s of props.substitutions) {
    const g = byGroup.get(s.group) ?? { code: s.group, name: s.groupName, items: [] };
    g.items.push(s);
    byGroup.set(s.group, g);
  }
  return [...byGroup.values()];
});

function line(s: ApprovalSubstitution) {
  const flow = name(s.flowName) || s.flow;
  const stage = (s.stageName ? name(s.stageName) : '') || s.stage || '';
  switch (s.kind) {
    case 'approvers': return t('apps.subst.approvers', { flow, stage, by: t(s.replacedBy === 'flowFallback' ? 'apps.subst.byFlowFallback' : 'apps.subst.byPolicyDefault') });
    case 'candidates': return t('apps.subst.candidates', { flow, stage });
    case 'notify': return t('apps.subst.notify', { flow, stage });
    default: return t('apps.subst.fallback', { flow });
  }
}
// 關卡類帶 node；流程備援類不帶，設計頁打開流程基本設定
const target = (s: ApprovalSubstitution) => ({
  name: 'flow-designer', params: { moduleKey: s.moduleKey, flowKey: s.flow }, ...(s.stage ? { query: { node: s.stage } } : {}),
});
</script>

<template>
  <div class="subst-list" data-testid="subst-list">
    <div v-for="g in groups" :key="g.code" class="q-mb-sm" data-testid="subst-group">
      <div class="text-body2 text-weight-medium" data-testid="subst-group-title">{{ t('apps.subst.group', { name: name(g.name) || g.code }) }}</div>
      <ul class="subst-items q-my-xs">
        <li v-for="(s, i) in g.items" :key="i" class="subst-item" data-testid="subst-item">
          <span class="subst-text text-body2">{{ line(s) }}</span>
          <q-btn v-if="links" class="subst-link" flat dense no-caps color="primary" icon="open_in_new" :label="t('apps.subst.link')" :to="target(s)" data-testid="subst-link" />
        </li>
      </ul>
    </div>
  </div>
</template>

<style scoped>
.subst-items { padding-left: 0; list-style: none; }
.subst-item { display: flex; flex-wrap: wrap; align-items: flex-start; gap: 4px 8px; padding: 2px 0; }
.subst-text { flex: 1 1 14rem; min-width: 0; overflow-wrap: anywhere; }
.subst-link { flex: none; }
/* 390：每筆兩行，連結在下方滿寬 */
@media (max-width: 599px) {
  .subst-text { flex-basis: 100%; }
  .subst-link { width: 100%; }
}
</style>
