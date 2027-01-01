<script setup lang="ts">
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useFileTooBig } from 'src/components/framework/useFileTooBig';
import { useQuasar } from 'quasar';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useAdminGroups } from 'src/application/dynamic/queries/admin-queries';
import {
  useAppPackages, useApps, useImportAppPackage, useOpenApp, usePreviewOpenApp,
} from 'src/application/dynamic/queries/apps-queries';
import AppCloseDialog from 'src/presentation/dynamic/apps/AppCloseDialog.vue';
import AppDeleteDialog from 'src/presentation/dynamic/apps/AppDeleteDialog.vue';
import AppSubstitutionList from 'src/presentation/dynamic/apps/AppSubstitutionList.vue';
import MasterNotAppliedList from 'src/presentation/dynamic/apps/MasterNotAppliedList.vue';
import { choiceValue, groupChoiceOptions, parseChoice } from 'src/presentation/dynamic/apps/group-choice';
import { useAppActions } from 'src/presentation/dynamic/apps/use-app-actions';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import DeniedField from 'src/components/framework/DeniedField.vue';
import { useDialogScope, useLockedWhenDenied, useSentFrom } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { AppInfo, AppPackageSummary, ApprovalSubstitution, GroupMap, GroupSuggestion, MasterNotApplied, OpenAppBody, OpenPreview } from 'src/services/api/dynamic-api';
import { isForbidden } from 'src/services/api/http';
import { useSessionNotify } from 'src/stores/session-notices';
import { joinList } from 'src/i18n/translate';

const { t, te, locale } = useI18n();
const $q = useQuasar();
const notifyKept = useSessionNotify();
const { canWrite, canDeleteApp, canUpgrade, fail, reopen } = useAppActions();
const packages = useAppPackages();
const apps = useApps();
const importPackage = useImportAppPackage();
const preview = usePreviewOpenApp();
const openApp = useOpenApp();

const forbidden = computed(() => packages.forbidden.value || apps.forbidden.value);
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

// ── 匯入 ──
const fileInput = ref<HTMLInputElement | null>(null);
const identity = useIdentityStore();
const fileTooBig = useFileTooBig();
async function onFile(ev: Event) {
  const input = ev.target as HTMLInputElement;
  const file = input.files?.[0];
  input.value = '';
  if (!file) return;
  const tooBig = fileTooBig(file, identity.nameLimits?.appPackageBytes);
  if (tooBig) {
    $q.notify({ type: 'negative', message: tooBig });
    return;
  }
  importPackage.mutate(await file.text(), {
    onSuccess: (r) => {
      $q.notify({ type: 'positive', message: t(r.merged ? 'apps.merged' : 'apps.imported') });
      (r.warnings ?? []).forEach((w) => notifyKept({ type: 'warning', message: w }));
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
const adminGroups = useAdminGroups({ enabled: computed(() => !!opening.value) });
const groupOptions = computed(() => groupChoiceOptions(adminGroups.data.value ?? [],
  { mapTo: t('apps.group.map'), colon: t('tasks.colon'), create: t('apps.group.create'), skip: t('apps.group.skip') }, name));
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
    // 預覽被拒：對話框裡的對應與影響已經不能再看
    onError: (e) => { if (isForbidden(e)) closeOpen(); fail(e, t('apps.previewFailed')); },
  });
}
const openBody = computed<OpenAppBody>(() => (result.value ? bodyOf(result.value) : { groupMap: {}, locale: locale.value }));
const masterGroups = computed(() => (result.value?.masters ?? []).filter((m) => m.action === 'open' && m.groups.length));

const sentOpen = useSentFrom(() => opening.value);
function startOpen(p: AppPackageSummary) {
  opening.value = p;
  result.value = null;
  chosen.value = { groupMap: {}, masters: {} };
  const here = sentOpen();
  const failed = (e: unknown) => { if (here()) opening.value = null; fail(e, t('apps.previewFailed')); };
  // 第一次不帶對應只為取得建議；警告要以「套用建議後」的結果為準，所以再預覽一次
  preview.mutate({ id: p.id, body: { locale: locale.value } }, {
    onError: failed,
    onSuccess: (first) => {
      if (!here()) return;
      preview.mutate({ id: p.id, body: bodyOf(first) }, { onSuccess: (r) => { if (here()) result.value = r; }, onError: failed });
    },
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
// 開啟成功且有頂替或有主檔權限沒套用：對話框不關，換成結果畫面與「到設計器調整」連結
const done = ref<{ name: string; substitutions: ApprovalSubstitution[]; notApplied: MasterNotApplied[] } | null>(null);
const closeOpen = () => { opening.value = null; done.value = null; };
function confirmOpen() {
  const p = opening.value;
  if (!p || groupsDenied.value) return;
  const here = sentOpen();
  openApp.mutate({ id: p.id, body: openBody.value }, {
    onSuccess: (r) => {
      const [substitutions, notApplied] = [r.approvalSubstitutions ?? [], r.masterNotApplied ?? []];
      if (here() && (substitutions.length || notApplied.length)) { done.value = { name: name(p.name), substitutions, notApplied }; return; }
      if (here()) opening.value = null;
      $q.notify({ type: 'positive', message: t('apps.opened') });
    },
    onError: (e) => fail(e, t('apps.openFailed')),
  });
}

// ── 關閉、刪除 ──
const closing = ref<AppInfo | null>(null);
const deleting = ref<AppInfo | null>(null);

useDialogScope({ denied: () => forbidden.value }, () => {
  closeOpen();
  result.value = null;
  closing.value = null;
  deleting.value = null;
});
// 對應群組要讀得到群組名單；這次開框期間被拒過就不能改選，有群組要對應就不讓開啟，重開才恢復
const groupsLocked = useLockedWhenDenied(() => opening.value, adminGroups);
const groupsDenied = computed(() => groupsLocked.value && (!!result.value?.groups.length || masterGroups.value.length > 0));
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
              <!-- 開過的（使用中或已關閉）才有詳細頁 -->
              <router-link v-if="p.status" :to="`/system/apps/${encodeURIComponent(p.id)}`" class="text-primary" data-testid="app-link">{{ name(p.name) }}</router-link>
              <template v-else>{{ name(p.name) }}</template>
              <span class="text-caption text-muted" data-testid="app-version">v{{ appByKey.get(p.id)?.packageVersion ?? p.version }}</span>
              <q-badge v-if="p.upgrade" color="warning" class="q-ml-xs" data-testid="app-upgrade-badge">
                {{ p.upgrade.toVersion ? t('apps.upgrade.badge', { version: p.upgrade.toVersion }) : t('apps.upgrade.masterBadge') }}
                <q-tooltip v-if="p.status === 'Closed'">{{ t('apps.upgrade.reopenFirst') }}</q-tooltip>
              </q-badge>
            </q-item-label>
            <q-item-label v-if="p.description" caption>{{ name(p.description) }}</q-item-label>
            <q-item-label caption>
              {{ t('apps.modules', { n: p.modules.length }) }}
              <template v-if="p.requires.apps.length">・{{ t('apps.requires', { apps: joinList(p.requires.apps.map((r) => r.id)) }) }}</template>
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

      <!-- 開啟中與看結果時不會點到背景就關：沒套用的清單關掉就看不回來了 -->
      <q-dialog :model-value="!!opening" :persistent="!!done || openApp.isPending.value" @update:model-value="closeOpen">
        <q-card v-if="done" class="dialog-card" data-testid="open-done">
          <q-card-section class="text-subtitle1">{{ t('apps.openTitle', { name: done.name }) }}</q-card-section>
          <q-card-section>
            <p data-testid="open-done-intro">{{ t(done.substitutions.length ? 'apps.subst.doneIntro' : 'apps.masterNotApplied.doneIntro', { name: done.name }) }}</p>
            <AppSubstitutionList v-if="done.substitutions.length" :substitutions="done.substitutions" links />
            <MasterNotAppliedList :rows="done.notApplied" done />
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
            <div v-if="groupsDenied" class="text-negative q-mb-sm" data-testid="open-groups-denied">{{ t('apps.detail.groupMap.groupsFailed') }}</div>
            <div v-if="result.groups.length" class="q-mb-sm" data-testid="open-groups">
              <div v-for="g in result.groups" :key="g.code" class="row items-center q-col-gutter-sm q-mb-xs" data-testid="open-group">
                <div class="col-12 col-sm-5 text-body2">{{ name(g.name) }} <span class="text-muted">({{ g.code }})</span></div>
                <DeniedField v-if="groupsLocked" reopen class="col-12 col-sm-7" :aria-label="`${name(g.name)} (${g.code})`" />
                <q-select v-else class="col-12 col-sm-7" dense outlined emit-value map-options :options="groupOptions" :model-value="currentChoice(g, null)"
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
                <DeniedField v-if="groupsLocked" reopen class="col-12 col-sm-7" :aria-label="`${name(g.name)} (${g.code})`" />
                <q-select v-else class="col-12 col-sm-7" dense outlined emit-value map-options :options="groupOptions" :model-value="currentChoice(g, m.id)"
                  :aria-label="`${name(g.name)} (${g.code})`" data-testid="open-master-group-choice" @update:model-value="(v: string) => choose(m.id, g.code, v)" />
              </div>
            </div>
            <div v-if="substitutions.length" ref="substSection" class="q-mb-sm" data-testid="open-substitutions">
              <div class="text-subtitle2">{{ t('apps.subst.title') }}</div>
              <AppSubstitutionList :substitutions="substitutions" />
            </div>
            <template v-if="!blockers.length">
              <MasterNotAppliedList :rows="result.masterNotApplied ?? []" />
              <q-expansion-item v-if="result.aiExcludedFields?.length" dense data-testid="open-ai-excluded"
                :label="t('apps.aiExcluded', { n: result.aiExcludedFields.length })">
                <ul><li v-for="f in result.aiExcludedFields" :key="f.field">{{ t('apps.aiExcludedItem', { module: name(f.module), field: name(f.label) }) }}</li></ul>
              </q-expansion-item>
            </template>
            <ul v-if="result.warnings.length" class="text-muted"><li v-for="w in result.warnings" :key="w">{{ w }}</li></ul>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn flat no-caps :label="t('dynamic.cancel')" :disable="openApp.isPending.value" data-testid="open-cancel" @click="opening = null" />
            <q-btn color="primary" no-caps :label="t('apps.open')" :disable="!result?.canOpen || preview.isPending.value || groupsDenied" :loading="openApp.isPending.value" data-testid="open-confirm" @click="confirmOpen" />
          </q-card-actions>
        </q-card>
      </q-dialog>

      <AppCloseDialog :app="closing" @close="closing = null" />
      <AppDeleteDialog :model-value="!!deleting" :app="deleting" @update:model-value="deleting = null" />
    </template>
  </q-page>
</template>

<style scoped>
.dialog-card { width: 100%; max-width: 560px; }
</style>
