<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSetAppGroupMap } from 'src/application/dynamic/queries/apps-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { DataScope, I18nText } from 'src/domain/dynamic/types';
import { joinList } from 'src/i18n/translate';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import { dynamicApi, type AppGroupMapRow, type GroupMapPreview, type GroupMapTarget } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import AppSubstitutionList from './AppSubstitutionList.vue';
import { groupChoiceOptions, parseChoice } from './group-choice';
import LoadFailed from './LoadFailed.vue';

/** 調整一個積木包群組的對應（階段 5 設計 §9.3）：選目標、看伺服器算的預覽、套用。只新增或放寬，原群組的權限不動。 */
const props = defineProps<{ appKey: string; group: AppGroupMapRow }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);
const adminGroups = useQuery({ queryKey: ['admin-groups'], queryFn: dynamicApi.getAdminGroups });
const apply = useSetAppGroupMap(computed(() => props.appKey));

const options = computed(() => groupChoiceOptions(adminGroups.data.value ?? [],
  { mapTo: t('apps.group.map'), colon: t('tasks.colon'), create: t('apps.group.create'), skip: '' }, name).filter((o) => o.value !== 'skip'));
const choice = ref<string | null>(null);
const newName = ref(name(props.group.name));
const target = computed<GroupMapTarget | null>(() => {
  if (choice.value === null) return null;
  const c = parseChoice(choice.value);
  if (c.mode === 'map') return { mode: 'map', groupId: c.groupId! };
  return newName.value.trim() ? { mode: 'create', name: newName.value.trim() } : null;
});

const preview = ref<GroupMapPreview | null>(null);
const loading = ref(false);
const error = ref('');
const stale = ref(false);
const done = ref<GroupMapPreview | null>(null);
// 改選很快時，晚到的舊回應要丟掉
let seq = 0;
async function load() {
  const mine = ++seq;
  preview.value = null;
  error.value = '';
  const body = target.value;
  loading.value = !!body;
  if (!body) return;
  try {
    const r = await dynamicApi.previewAppGroupMap(props.appKey, { group: props.group.code, ...body });
    if (mine === seq) preview.value = r;
  } catch (e) {
    if (mine === seq) error.value = joinList(leftoverMessages(e as ApiError, [])) || t('apps.previewFailed');
  } finally {
    if (mine === seq) loading.value = false;
  }
}
function choose(value: string) { choice.value = value; stale.value = false; void load(); }
function rename(value: string | number | null) { newName.value = String(value ?? ''); stale.value = false; void load(); }

function submit() {
  const body = target.value;
  const p = preview.value;
  if (!body || !p) return;
  stale.value = false;
  error.value = '';
  apply.mutate({ group: props.group.code, body: { ...body, token: p.token } }, {
    onSuccess: (r) => { done.value = r; },
    onError: async (e) => {
      const err = e as unknown as ApiError;
      // 內容已變：重新預覽讓使用者再看一次，不自動重送
      if (err.status === 409 && err.code === 'groupMapStale') { await load(); stale.value = true; }
      else error.value = joinList(leftoverMessages(err, [])) || t('apps.detail.groupMap.applyFailed');
    },
  });
}

const targetName = computed(() => (preview.value ? name(preview.value.targetGroupName) : ''));
const nothing = computed(() => !!preview.value && !preview.value.modules.length && !preview.value.fields.length && !preview.value.options.length);
// 有不套用或略過的項目時，不能說「已經有需要的權限」
const nothingText = computed(() => (preview.value?.notApplied.length || preview.value?.skipped.length ? 'nothingToAdd' : 'nothing'));
// 換到別的群組才提醒原群組：重套同一個群組時沒有「原群組」
const keptName = (p: GroupMapPreview | null) => (p?.currentGroupName && p.currentGroupId !== p.targetGroupId ? name(p.currentGroupName) : '');
const scopeName = (s: string) => t(`designer.permissions.scope${s[0]!.toUpperCase()}${s.slice(1)}`);
const scopes = (list: DataScope[]) => joinList(list.map(scopeName));
const grant = (a: string) => t(`apps.upgrade.effect.${a}`);
function changeLine(c: GroupMapPreview['modules'][number]['changes'][number]) {
  const actions = joinList(c.actions.map(grant));
  const change = c.added
    ? t('apps.detail.groupMap.added', { actions, scope: scopes(c.after) })
    : t('apps.detail.groupMap.widened', { actions, before: scopes(c.before), after: scopes(c.after) });
  return c.afterReopen ? t('apps.detail.groupMap.afterReopen', { change }) : change;
}
const path = (module: I18nText, field?: I18nText | null) =>
  (field ? t('apps.detail.groupMap.fieldPath', { module: name(module), field: name(field) }) : name(module));
function fieldLine(f: GroupMapPreview['fields'][number]) {
  const field = path(f.moduleName, f.fieldName);
  return f.before
    ? t('apps.detail.groupMap.fieldRelaxed', { field, before: grant(f.before), after: grant(f.after) })
    : t('apps.detail.groupMap.fieldSet', { field, after: grant(f.after) });
}
function notAppliedLine(n: GroupMapPreview['notApplied'][number]) {
  const reason = t(`apps.detail.groupMap.reason.${n.reason}`);
  if (n.kind === 'access') {
    return t('apps.detail.groupMap.refusedAccess',
      { module: name(n.moduleName), actions: joinList((n.actions ?? []).map(grant)), scope: n.wanted ? scopeName(n.wanted) : scopes(n.scopes ?? []), reason });
  }
  const field = path(n.moduleName, n.name);
  return t('apps.detail.groupMap.refusedItem', { item: n.wanted ? t('apps.detail.groupMap.fieldSet', { field, after: grant(n.wanted) }) : field, reason });
}
const skippedLine = (s: GroupMapPreview['skipped'][number]) =>
  t('apps.detail.groupMap.skippedItem', { kind: t(`apps.detail.groupMap.kind.${s.kind}`), name: s.name ? name(s.name) : s.code });
</script>

<template>
  <q-dialog :model-value="true" :persistent="apply.isPending.value" @update:model-value="emit('close')">
    <q-card v-if="done" class="group-map-dialog column no-wrap" data-testid="group-map-done">
      <q-card-section class="text-subtitle1">{{ t('apps.detail.groupMap.applied', { group: name(group.name), name: name(done.targetGroupName) }) }}</q-card-section>
      <q-card-section class="group-map-dialog__body scroll q-pt-none">
        <p v-if="keptName(done)">{{ t('apps.detail.groupMap.kept', { name: keptName(done) }) }}</p>
        <p class="text-muted">{{ t('apps.detail.groupMap.flowsNote') }}</p>
        <template v-if="done.substitutions.length">
          <p>{{ t('apps.detail.groupMap.substHint') }}</p>
          <AppSubstitutionList :substitutions="done.substitutions" links />
        </template>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn color="primary" no-caps :label="t('apps.subst.done')" data-testid="group-map-done-close" @click="emit('close')" />
      </q-card-actions>
    </q-card>
    <q-card v-else class="group-map-dialog column no-wrap" data-testid="group-map-dialog">
      <q-card-section class="text-subtitle1">{{ t('apps.detail.groupMap.dialogTitle', { name: name(group.name) }) }}</q-card-section>
      <q-card-section class="group-map-dialog__body scroll q-pt-none">
        <LoadFailed v-if="adminGroups.isError.value" class="q-mb-sm" :message="t('apps.detail.groupMap.groupsFailed')" :loading="adminGroups.isFetching.value"
          data-testid="group-map-groups-failed" @retry="adminGroups.refetch()" />
        <q-select dense outlined emit-value map-options class="q-mb-sm" :options="options" :loading="adminGroups.isLoading.value" :model-value="choice" :label="t('apps.detail.groupMap.target')"
          :disable="apply.isPending.value || !adminGroups.data.value" data-testid="group-map-target" @update:model-value="choose" />
        <q-input v-if="choice === 'create'" dense outlined class="q-mb-sm" debounce="400" :model-value="newName" :label="t('apps.detail.groupMap.newName')"
          :disable="apply.isPending.value" data-testid="group-map-name" @update:model-value="rename" />
        <div v-if="stale" class="text-warning q-mb-sm" role="status" data-testid="group-map-stale">{{ t('apps.detail.groupMap.stale') }}</div>
        <div v-if="error" class="text-negative q-mb-sm" role="alert" data-testid="group-map-error">{{ error }}</div>
        <div v-if="loading" class="text-center"><q-spinner /></div>
        <div v-else-if="preview" data-testid="group-map-preview">
          <p v-if="nothing">{{ t(`apps.detail.groupMap.${nothingText}`, { name: targetName }) }}</p>
          <template v-else>
            <div class="text-subtitle2">{{ t('apps.detail.groupMap.adds', { name: targetName }) }}</div>
            <ul class="group-map-dialog__list">
              <li v-for="m in preview.modules" :key="m.moduleKey">
                {{ name(m.moduleName) }}
                <ul class="group-map-dialog__list"><li v-for="(c, i) in m.changes" :key="i">{{ changeLine(c) }}</li></ul>
              </li>
              <li v-for="f in preview.fields" :key="`f${f.fieldId}`">{{ fieldLine(f) }}</li>
              <li v-for="o in preview.options" :key="`o${o.optionId}`">
                {{ t('apps.detail.groupMap.option', { field: path(o.moduleName, o.fieldName), option: name(o.optionName) }) }}
              </li>
            </ul>
          </template>
          <template v-if="preview.notApplied.length">
            <div class="text-subtitle2">{{ t('apps.detail.groupMap.notApplied') }}</div>
            <ul class="group-map-dialog__list text-muted"><li v-for="(n, i) in preview.notApplied" :key="i">{{ notAppliedLine(n) }}</li></ul>
          </template>
          <template v-if="preview.skipped.length">
            <div class="text-subtitle2">{{ t('apps.detail.groupMap.skipped') }}</div>
            <ul class="group-map-dialog__list text-muted"><li v-for="(s, i) in preview.skipped" :key="i">{{ skippedLine(s) }}</li></ul>
          </template>
          <p v-if="keptName(preview)" class="text-warning" data-testid="group-map-kept">{{ t('apps.detail.groupMap.kept', { name: keptName(preview) }) }}</p>
          <p class="text-caption text-muted q-mb-none">{{ t('apps.detail.groupMap.flowsNote') }}</p>
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" :disable="apply.isPending.value" @click="emit('close')" />
        <q-btn color="primary" no-caps :label="t('apps.detail.groupMap.apply')" :disable="!preview || loading" :loading="apply.isPending.value" data-testid="group-map-apply" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.group-map-dialog { width: 100%; max-width: 600px; max-height: 85vh; overflow-wrap: anywhere; }
/* 只有內容捲動，標題與按鈕一直看得到 */
.group-map-dialog__body { flex: 1 1 auto; min-height: 0; }
.group-map-dialog__list { margin: 0.25rem 0 0.75rem; padding-left: 1.25rem; }
</style>
