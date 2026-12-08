<script setup lang="ts">
import { useQuasar } from 'quasar';
import { useQuery } from '@tanstack/vue-query';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import {
  useAppPackages, useApps, useCloseApp, useImportAppPackage, useOpenApp, usePreviewOpenApp, useReopenApp,
} from 'src/application/dynamic/queries/apps-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import AppDeleteDialog from 'src/presentation/dynamic/apps/AppDeleteDialog.vue';
import AppSubstitutionList from 'src/presentation/dynamic/apps/AppSubstitutionList.vue';
import { choiceValue, groupChoiceOptions, parseChoice } from 'src/presentation/dynamic/apps/group-choice';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { notifyApiError } from 'src/presentation/dynamic/designer/api-error';
import { dynamicApi, type AppInfo, type AppPackageSummary, type ApprovalSubstitution, type GroupMap, type GroupSuggestion, type OpenAppBody, type OpenPreview } from 'src/services/api/dynamic-api';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { joinList } from 'src/i18n/translate';

const { t, te, locale } = useI18n();
const $q = useQuasar();
const me = useMe();
const packages = useAppPackages();
const apps = useApps();
const importPackage = useImportAppPackage();
const preview = usePreviewOpenApp();
const openApp = useOpenApp();
const closeApp = useCloseApp();
const reopenApp = useReopenApp();

const forbidden = computed(() => isForbidden(packages.error.value) || isForbidden(apps.error.value));
const canWrite = computed(() => !!me.data.value?.designer.add && !!me.data.value?.designer.edit);
// 預覽與套用要系統管理員（後端 ISystemAdminRequest），按鈕同樣要求，免得點了才 403（套件更新設計 §11.2）
// 刪除要的是後端 DeleteAppRequest 檢查的那組（系統管理員＋設計器 Delete＋權限設定），不是 canWrite
const canDeleteApp = computed(() => me.data.value?.isSystemAdmin === true && !!me.data.value?.designer.delete && !!me.data.value?.permissionAdmin);
const canUpgrade = computed(() => canWrite.value && me.data.value?.isSystemAdmin === true);
// 分區只讀 API 的 kind（範本列沒有更新鈕是 upgrade = null 的結果，不另判斷）
const sections = computed(() => {
  const list = packages.data.value ?? [];
  return [
    { id: 'apps', items: list.filter((p) => p.kind !== 'template') },
    { id: 'templates', items: list.filter((p) => p.kind === 'template') },
  ].filter((x) => x.items.length);
});
const appByKey = computed(() => new Map((apps.data.value ?? []).map((a) => [a.key, a])));
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);
const statusColor = (s: AppPackageSummary['status']) => (s === 'Open' ? 'positive' : 'secondary');
const fail = (e: unknown, fallback: string) => notifyApiError((o) => $q.notify(o), e as ApiError, [], fallback);

// ── 匯入 ──
const fileInput = ref<HTMLInputElement | null>(null);
async function onFile(ev: Event) {
  const input = ev.target as HTMLInputElement;
  const file = input.files?.[0];
  input.value = '';
  if (!file) return;
  importPackage.mutate(await file.text(), {
    onSuccess: (r) => {
      $q.notify({ type: 'positive', message: t(r.merged ? 'apps.merged' : 'apps.imported') });
      (r.warnings ?? []).forEach((w) => $q.notify({ type: 'warning', message: w, timeout: 0, closeBtn: true }));
    },
    onError: (e) => fail(e, t('apps.importFailed')),
  });
}

// ── 開啟 ──
const opening = ref<AppPackageSummary | null>(null);
const result = ref<OpenPreview | null>(null);
// 預設照伺服器建議：找得到同名群組就對應，否則建立；畫面上改選過的（#168）蓋過建議
const suggested = (g: GroupSuggestion): GroupMap[string] => (g.suggestion === 'map' ? { mode: 'map', groupId: g.suggestedGroupId } : { mode: g.suggestion });
const chosen = ref<{ groupMap: GroupMap; masters: Record<string, GroupMap> }>({ groupMap: {}, masters: {} });
const groupMapOf = (groups: GroupSuggestion[], picked: GroupMap = {}): GroupMap =>
  Object.fromEntries(groups.map((g) => [g.code, picked[g.code] ?? suggested(g)]));
// 一起開啟的共用主檔各有自己的群組（如 steward），同樣照建議對應；不列就會被略過、沒人有主檔權限
const mastersOf = (masters: OpenPreview['masters']): OpenAppBody['masters'] => {
  const opened = (masters ?? []).filter((m) => m.action === 'open' && m.groups.length);
  return opened.length ? Object.fromEntries(opened.map((m) => [m.id, groupMapOf(m.groups, chosen.value.masters[m.id])])) : undefined;
};
const bodyOf = (r: OpenPreview): OpenAppBody => {
  const masters = mastersOf(r.masters);
  return { groupMap: groupMapOf(r.groups, chosen.value.groupMap), ...(masters ? { masters } : {}), locale: locale.value };
};
// 群組對應可改選（#168，比照更新頁）：對應現有群組（指定哪一個）、建立新群組、略過；改了就帶新的對應重新預覽
const adminGroups = useQuery({ queryKey: ['admin-groups'], queryFn: dynamicApi.getAdminGroups, enabled: computed(() => !!opening.value) });
const groupOptions = computed(() => groupChoiceOptions(adminGroups.data.value ?? [],
  { mapTo: t('apps.group.map'), create: t('apps.group.create'), skip: t('apps.group.skip') }, name));
const currentChoice = (g: GroupSuggestion, master: string | null) =>
  choiceValue((master === null ? chosen.value.groupMap : chosen.value.masters[master] ?? {})[g.code] ?? suggested(g));
function choose(master: string | null, code: string, value: string) {
  const c = chosen.value;
  chosen.value = master === null
    ? { ...c, groupMap: { ...c.groupMap, [code]: parseChoice(value) } }
    : { ...c, masters: { ...c.masters, [master]: { ...(c.masters[master] ?? {}), [code]: parseChoice(value) } } };
  const p = opening.value;
  const r = result.value;
  if (!p || !r) return;
  preview.mutate({ id: p.id, body: bodyOf(r) }, {
    onSuccess: (x) => { if (opening.value?.id === p.id) result.value = x; },
    onError: (e) => fail(e, t('apps.previewFailed')),
  });
}
const openBody = computed<OpenAppBody>(() => (result.value ? bodyOf(result.value) : { groupMap: {}, locale: locale.value }));
const masterGroups = computed(() => (result.value?.masters ?? []).filter((m) => m.action === 'open' && m.groups.length));

function startOpen(p: AppPackageSummary) {
  opening.value = p;
  result.value = null;
  chosen.value = { groupMap: {}, masters: {} };
  const failed = (e: unknown) => { opening.value = null; fail(e, t('apps.previewFailed')); };
  // 第一次不帶對應只為取得建議；警告要以「套用建議後」的結果為準，所以再預覽一次
  preview.mutate({ id: p.id, body: { locale: locale.value } }, {
    onError: failed,
    onSuccess: (first) => preview.mutate(
      { id: p.id, body: bodyOf(first) },
      { onSuccess: (r) => { result.value = r; }, onError: failed }),
  });
}
const blockers = computed(() => {
  const r = result.value;
  if (!r) return [];
  return [
    ...r.errors,
    ...r.keyConflicts.map((c) => t('apps.keyConflict', { module: c.moduleCode, key: c.key })),
    ...r.hostEntityConflicts,
    ...r.missingDependencies.map((m) => (te(`apps.missingReason.${m.reason}`)
      ? t(`apps.missingReason.${m.reason}`, { app: m.appId ?? '' })
      : t('apps.missing', { app: m.appId ?? '', detail: m.moduleCode ?? m.entity ?? '', reason: m.reason }))),
    ...(r.unbound ?? []).map((u) => t('apps.unbound', { detail: u })),
  ];
});
// 略過的群組被簽核流程用到（px1c）：預覽依群組列出影響；群組下拉選「略過」時就地提示有幾處，點了捲到清單
const substitutions = computed(() => result.value?.approvalSubstitutions ?? []);
const substCount = (code: string) => substitutions.value.filter((s) => s.group === code).length;
const skipHint = (g: GroupSuggestion) => (currentChoice(g, null) === 'skip' ? substCount(g.code) : 0);
const substSection = ref<HTMLElement | null>(null);
const scrollToSubst = () => substSection.value?.scrollIntoView?.({ block: 'nearest', behavior: 'smooth' });
// 開啟成功且有頂替：對話框不關，換成結果畫面與「到設計器調整」連結
const done = ref<{ name: string; substitutions: ApprovalSubstitution[] } | null>(null);
const closeOpen = () => { opening.value = null; done.value = null; };
function confirmOpen() {
  const p = opening.value;
  if (!p) return;
  openApp.mutate({ id: p.id, body: openBody.value }, {
    onSuccess: (r) => {
      if (r.approvalSubstitutions?.length) { done.value = { name: name(p.name), substitutions: r.approvalSubstitutions }; return; }
      opening.value = null;
      $q.notify({ type: 'positive', message: t('apps.opened') });
    },
    onError: (e) => fail(e, t('apps.openFailed')),
  });
}

// ── 關閉／重新開啟 ──
const closing = ref<AppInfo | null>(null);
function doClose(cascade: boolean) {
  const a = closing.value;
  if (!a) return;
  closeApp.mutate({ key: a.key, cascade }, {
    onSuccess: (r) => {
      closing.value = null;
      $q.notify({ type: 'positive', message: t('apps.closed', { n: r.closed.length }) });
      r.warnings.forEach((w) => $q.notify({ type: 'warning', message: w }));
    },
    onError: (e) => fail(e, t('apps.closeFailed')),
  });
}
const deleting = ref<AppInfo | null>(null);
const reopen = (key: string) => reopenApp.mutate(key, {
  onSuccess: () => $q.notify({ type: 'positive', message: t('apps.reopened') }),
  onError: (e) => fail(e, t('apps.reopenFailed')),
});
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <template v-else>
      <div class="row items-center q-mb-md q-gutter-sm">
        <div class="text-h6">{{ t('apps.title') }}</div>
        <q-space />
        <input ref="fileInput" type="file" accept=".json,application/json" class="hidden" data-testid="apps-file" @change="onFile" />
        <q-btn v-if="canWrite" outline icon="upload" no-caps :label="t('apps.import')" data-testid="apps-import" @click="fileInput?.click()" />
      </div>
      <p class="text-muted">{{ t('apps.description') }}</p>
      <div v-if="packages.data.value && !packages.data.value.length" class="text-muted" data-testid="apps-empty">{{ t('apps.empty') }}</div>

      <section v-for="sec in sections" :key="sec.id" class="q-mb-lg" :data-testid="`apps-section-${sec.id}`">
        <div class="text-subtitle1 text-weight-medium">{{ t(`apps.sections.${sec.id}`) }}</div>
        <p v-if="sec.id === 'templates'" class="text-muted" data-testid="apps-templates-hint">{{ t('apps.sections.templatesHint') }}</p>
      <q-list bordered separator>
        <q-item v-for="p in sec.items" :key="p.id" data-testid="app-row">
          <q-item-section avatar><q-icon :name="p.icon || 'inventory_2'" /></q-item-section>
          <q-item-section>
            <q-item-label>
              {{ name(p.name) }} <span class="text-caption text-muted" data-testid="app-version">v{{ appByKey.get(p.id)?.packageVersion ?? p.version }}</span>
              <q-badge v-if="p.upgrade" color="warning" class="q-ml-xs" data-testid="app-upgrade-badge">
                {{ p.upgrade.toVersion ? t('apps.upgrade.badge', { version: p.upgrade.toVersion }) : t('apps.upgrade.masterBadge') }}
                <q-tooltip v-if="p.status === 'Closed'">{{ t('apps.upgrade.reopenFirst') }}</q-tooltip>
              </q-badge>
            </q-item-label>
            <q-item-label v-if="p.description" caption>{{ name(p.description) }}</q-item-label>
            <q-item-label caption>
              {{ t('apps.modules', { n: p.modules.length }) }}
              <template v-if="p.requires.apps.length">・{{ t('apps.requires', { apps: joinList(p.requires.apps.map((r) => r.app)) }) }}</template>
            </q-item-label>
            <q-item-label v-if="p.status && appByKey.get(p.id)?.dependents.length" caption>
              {{ t('apps.dependents', { apps: joinList(appByKey.get(p.id)!.dependents) }) }}
            </q-item-label>
          </q-item-section>
          <q-item-section side>
            <div class="row items-center justify-end q-gutter-sm">
              <q-badge :color="statusColor(p.status)" :outline="!p.status" data-testid="app-status">
                {{ t(`apps.status.${p.status ?? 'none'}`) }}
              </q-badge>
              <q-btn v-if="canWrite && !p.status" color="primary" dense no-caps :label="t('apps.open')" data-testid="app-open" @click="startOpen(p)" />
              <q-btn v-if="canWrite && p.status === 'Open' && appByKey.get(p.id)" outline dense no-caps class="text-default" :label="t('apps.close')" data-testid="app-close" @click="closing = appByKey.get(p.id)!" />
              <q-btn v-if="canWrite && p.status === 'Closed'" color="primary" dense no-caps :label="t('apps.reopen')" data-testid="app-reopen" @click="reopen(p.id)" />
              <q-btn v-if="canDeleteApp && p.status === 'Closed' && appByKey.get(p.id)" outline color="negative" dense no-caps :label="t('apps.delete.button')" data-testid="app-delete" @click="deleting = appByKey.get(p.id)!" />
              <q-btn v-if="canUpgrade && p.status === 'Open' && p.upgrade" flat color="primary" dense no-caps :label="t('apps.upgrade.open')"
                :to="`/system/apps/${encodeURIComponent(p.id)}/upgrade`" data-testid="app-upgrade" />
            </div>
          </q-item-section>
        </q-item>
      </q-list>
      </section>

      <q-dialog :model-value="!!opening" @update:model-value="closeOpen">
        <q-card v-if="done" class="dialog-card" data-testid="open-done">
          <q-card-section class="text-subtitle1">{{ t('apps.openTitle', { name: done.name }) }}</q-card-section>
          <q-card-section>
            <p data-testid="open-done-intro">{{ t('apps.subst.doneIntro', { name: done.name }) }}</p>
            <AppSubstitutionList :substitutions="done.substitutions" links />
          </q-card-section>
          <q-card-actions align="right">
            <q-btn color="primary" no-caps :label="t('apps.subst.done')" data-testid="open-done-close" @click="closeOpen" />
          </q-card-actions>
        </q-card>
        <q-card v-else class="dialog-card" data-testid="open-dialog">
          <q-card-section class="text-subtitle1">{{ t('apps.openTitle', { name: opening ? name(opening.name) : '' }) }}</q-card-section>
          <q-card-section v-if="!result"><q-spinner /></q-card-section>
          <q-card-section v-else>
            <div v-if="blockers.length" class="text-negative" data-testid="open-blockers">
              <div>{{ t('apps.cannotOpen') }}</div>
              <ul><li v-for="b in blockers" :key="b">{{ b }}</li></ul>
            </div>
            <template v-else>
              <p>{{ t('apps.openHint') }}</p>
              <p v-if="opening?.kind === 'template'" data-testid="open-template-hint">{{ t('apps.template.openHint') }}</p>
            </template>
            <!-- 群組對應在被擋下時也列出：撞名等原因要在這裡改選才能解（#168） -->
            <div v-if="result.groups.length" class="q-mb-sm" data-testid="open-groups">
              <div v-for="g in result.groups" :key="g.code" class="row items-center q-col-gutter-sm q-mb-xs" data-testid="open-group">
                <div class="col-12 col-sm-5 text-body2">{{ name(g.name) }} <span class="text-muted">({{ g.code }})</span></div>
                <q-select class="col-12 col-sm-7" dense outlined emit-value map-options :options="groupOptions" :model-value="currentChoice(g, null)"
                  :aria-label="`${name(g.name)} (${g.code})`" data-testid="open-group-choice" @update:model-value="(v: string) => choose(null, g.code, v)" />
                <div v-if="skipHint(g)" class="col-12 text-caption text-warning">
                  <a href="#" class="text-warning" data-testid="open-skip-hint" @click.prevent="scrollToSubst">{{ t('apps.subst.hint', { n: skipHint(g) }) }}</a>
                </div>
              </div>
            </div>
            <div v-for="m in masterGroups" :key="m.id" class="q-mb-sm" data-testid="open-masters">
              <div class="text-caption text-muted">{{ t('apps.masterGroups', { name: name(m.name) }) }}</div>
              <div v-for="g in m.groups" :key="g.code" class="row items-center q-col-gutter-sm q-mb-xs" data-testid="open-group">
                <div class="col-12 col-sm-5 text-body2">{{ name(g.name) }} <span class="text-muted">({{ g.code }})</span></div>
                <q-select class="col-12 col-sm-7" dense outlined emit-value map-options :options="groupOptions" :model-value="currentChoice(g, m.id)"
                  :aria-label="`${name(g.name)} (${g.code})`" data-testid="open-master-group-choice" @update:model-value="(v: string) => choose(m.id, g.code, v)" />
              </div>
            </div>
            <div v-if="substitutions.length" ref="substSection" class="q-mb-sm" data-testid="open-substitutions">
              <div class="text-subtitle2">{{ t('apps.subst.title') }}</div>
              <AppSubstitutionList :substitutions="substitutions" />
            </div>
            <template v-if="!blockers.length">
              <q-expansion-item v-if="result.aiExcludedFields?.length" dense data-testid="open-ai-excluded"
                :label="t('apps.aiExcluded', { n: result.aiExcludedFields.length })">
                <ul><li v-for="f in result.aiExcludedFields" :key="f.field">{{ t('apps.aiExcludedItem', { module: name(f.module), field: name(f.label) }) }}</li></ul>
              </q-expansion-item>
            </template>
            <ul v-if="result.warnings.length" class="text-muted"><li v-for="w in result.warnings" :key="w">{{ w }}</li></ul>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn flat no-caps :label="t('dynamic.cancel')" @click="opening = null" />
            <q-btn color="primary" no-caps :label="t('apps.open')" :disable="!result?.canOpen || preview.isPending.value" :loading="openApp.isPending.value" data-testid="open-confirm" @click="confirmOpen" />
          </q-card-actions>
        </q-card>
      </q-dialog>

      <q-dialog :model-value="!!closing" @update:model-value="closing = null">
        <q-card class="dialog-card" data-testid="close-dialog">
          <q-card-section class="text-subtitle1">{{ t('apps.closeTitle', { name: closing ? name(closing.name) : '' }) }}</q-card-section>
          <q-card-section>
            <p>{{ t('apps.closeHint') }}</p>
            <div v-if="closing?.dependents.length" class="text-warning" data-testid="close-dependents">
              {{ t('apps.closeDependents', { apps: joinList(closing.dependents) }) }}
            </div>
            <div v-if="closing?.unaffiliatedReferrers.length" class="text-muted" data-testid="close-referrers">
              {{ t('apps.closeReferrers', { modules: joinList(closing.unaffiliatedReferrers) }) }}
            </div>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn flat no-caps :label="t('dynamic.cancel')" @click="closing = null" />
            <q-btn v-if="closing?.dependents.length" color="negative" no-caps :label="t('apps.closeCascade')" :loading="closeApp.isPending.value" data-testid="close-cascade" @click="doClose(true)" />
            <q-btn v-else color="negative" no-caps :label="t('apps.close')" :loading="closeApp.isPending.value" data-testid="close-confirm" @click="doClose(false)" />
          </q-card-actions>
        </q-card>
      </q-dialog>

      <AppDeleteDialog :model-value="!!deleting" :app="deleting" @update:model-value="deleting = null" />
    </template>
  </q-page>
</template>

<style scoped>
.dialog-card { width: 100%; max-width: 560px; }
</style>
