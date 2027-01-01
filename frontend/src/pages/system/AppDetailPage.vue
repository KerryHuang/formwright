<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { useApp, useAppPackages, useApps } from 'src/application/dynamic/queries/apps-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { joinList } from 'src/i18n/translate';
import AppCloseDialog from 'src/presentation/dynamic/apps/AppCloseDialog.vue';
import AppDeleteDialog from 'src/presentation/dynamic/apps/AppDeleteDialog.vue';
import AppGroupMapSection from 'src/presentation/dynamic/apps/AppGroupMapSection.vue';
import AppIntegrationsSection from 'src/presentation/dynamic/apps/AppIntegrationsSection.vue';
import LoadFailed from 'src/presentation/dynamic/apps/LoadFailed.vue';
import { useAppActions } from 'src/presentation/dynamic/apps/use-app-actions';
import ExportNameFillDialog from 'src/presentation/dynamic/upgrade/ExportNameFillDialog.vue';
import { useAppExport } from 'src/presentation/dynamic/upgrade/use-app-export';
import type { AppInfo } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { useDeniedKey } from 'src/application/dynamic/queries/denied-queries';

/** 積木包詳細頁（階段 5 設計 §9）：摘要與開關、成員模組、相依、整合、匯出、群組對應。各區的動作照各自的權限，後端另外擋。 */
const { t, locale } = useI18n();
const route = useRoute();
const router = useRouter();
// 從相依區點到另一個積木包時元件會沿用，代號要跟著路由變
const key = computed(() => String(route.params.key ?? ''));
const query = useApp(key);
const apps = useApps();
const packages = useAppPackages();
const { canWrite, canDeleteApp, canUpgrade, reopen } = useAppActions();
// 讀到過又不存在（404）：維持到再次讀到，快取裡的舊內容不再用（#634）
const app = computed(() => (query.gone.value ? undefined : query.data.value));
const error = computed(() => (query.error.value as ApiError | null));
const forbidden = query.forbidden;
const isDenied = useDeniedKey();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);

const appByKey = computed(() => new Map((apps.data.value ?? []).map((a) => [a.key, a])));
// 沒開過的積木包名稱在目錄裡；都找不到才顯示代號
const appName = (id: string) => {
  const hit = appByKey.value.get(id)?.name ?? packages.data.value?.find((p) => p.id === id)?.name;
  return hit ? name(hit) : id;
};
const isOpen = (id: string) => appByKey.value.get(id)?.status === 'Open';
const partnersState = computed(() => (apps.data.value ? 'ready' : apps.isError.value ? 'failed' : 'loading'));
const relations = computed(() => (app.value ? [
  { id: 'requiresApps', ids: app.value.requires.apps.map((r) => r.id) },
  { id: 'requiresMasters', ids: app.value.requires.masters.map((r) => r.id) },
  { id: 'dependents', ids: app.value.dependents },
] : []));
const facts = computed(() => {
  const a = app.value;
  if (!a) return [];
  return [
    { label: t('apps.detail.version'), value: a.packageVersion },
    { label: t('apps.detail.source'), value: t(a.source === 'imported' ? 'apps.detail.sourceImported' : 'apps.detail.sourceBuiltIn') },
    { label: t('apps.detail.format'), value: String(a.formatVersion) },
    { label: t('apps.detail.kind'), value: t(`apps.detail.kind${a.kind[0]!.toUpperCase()}${a.kind.slice(1)}`) },
  ];
});
const statusColor = (on: boolean) => (on ? 'positive' : 'secondary');
// 共用主檔由使用它的積木包帶著開關與更新，後端不收直接操作
const isMaster = computed(() => app.value?.kind === 'master');

const isOpenApp = computed(() => app.value?.status === 'Open');
const activeModule = (s: string) => s === 'Active';

const closing = ref<AppInfo | null>(null);
const deleting = ref<AppInfo | null>(null);
const { downloading, nameFills, otherWarnings, download, closeExportWarnings } = useAppExport(() => key.value, { denied: (k) => isDenied(['apps', k]), name: () => (app.value ? name(app.value.name) : key.value) });
useDialogScope({ denied: () => query.losses.value, target: () => key.value }, () => {
  closing.value = null;
  deleting.value = null;
});
</script>

<template>
  <q-page padding class="app-detail">
    <ForbiddenNotice v-if="forbidden" />
    <template v-else>
      <div class="row items-center no-wrap q-mb-md">
        <q-btn flat dense icon="arrow_back" to="/system/apps" :aria-label="t('apps.upgrade.back')" data-testid="app-detail-back" />
        <div class="text-h6 q-ml-sm app-detail__wrap" data-testid="app-detail-title">
          <q-icon v-if="app" :name="app.icon || 'inventory_2'" class="q-mr-xs" />{{ app ? name(app.name) : t('apps.title') }}
        </div>
      </div>
      <q-inner-loading :showing="query.isLoading.value" />
      <div v-if="query.gone.value || error?.status === 404" class="text-negative" data-testid="app-detail-not-found">{{ t('apps.detail.notFound') }}</div>
      <LoadFailed v-else-if="error" :message="error.message || t('dynamic.loadFailed')" :loading="query.isFetching.value" data-testid="app-detail-error" @retry="query.refetch()" />

      <template v-else-if="app">
        <LoadFailed v-if="apps.isError.value" class="q-mb-sm" :message="t('apps.detail.namesFailed')" :loading="apps.isFetching.value"
          data-testid="app-names-failed" @retry="apps.refetch()" />
        <section class="q-mb-lg" data-testid="app-detail-summary">
          <dl class="app-facts">
            <div>
              <dt class="text-caption text-muted">{{ t('apps.detail.status') }}</dt>
              <dd><q-badge :color="statusColor(isOpenApp)" data-testid="app-status">{{ t(`apps.status.${app.status}`) }}</q-badge></dd>
            </div>
            <div v-for="f in facts" :key="f.label"><dt class="text-caption text-muted">{{ f.label }}</dt><dd>{{ f.value }}</dd></div>
          </dl>
          <div v-if="isMaster" class="text-caption text-muted" data-testid="app-master-hint">{{ t('apps.detail.masterHint') }}</div>
          <div v-else class="app-detail__actions">
            <q-btn v-if="canUpgrade && app.status === 'Open' && app.upgrade" color="primary" dense no-caps :label="t('apps.upgrade.open')"
              :to="`/system/apps/${encodeURIComponent(app.key)}/upgrade`" data-testid="app-upgrade" />
            <q-btn v-if="canWrite && app.status === 'Closed'" color="primary" dense no-caps :label="t('apps.reopen')" data-testid="app-reopen" @click="reopen(app.key)" />
            <q-btn v-if="canWrite && app.status === 'Open'" outline dense no-caps class="text-default" :label="t('apps.close')" data-testid="app-close" @click="closing = app" />
            <q-btn v-if="canDeleteApp && app.status === 'Closed'" outline color="negative" dense no-caps :label="t('apps.delete.button')" data-testid="app-delete" @click="deleting = app" />
          </div>
        </section>

        <section class="q-mb-lg" data-testid="app-members">
          <div class="text-subtitle1 text-weight-medium">{{ t('apps.detail.members') }}</div>
          <div v-if="!app.modules.length" class="text-muted">{{ t('apps.detail.none') }}</div>
          <q-list v-else bordered separator>
            <q-item v-for="m in app.modules" :key="m.id">
              <q-item-section>
                <q-item-label class="app-detail__wrap">
                  <router-link :to="`/system/dynamic-modules/${encodeURIComponent(m.key)}`" class="text-primary" data-testid="app-member-link">{{ name(m.name) }}</router-link>
                </q-item-label>
                <q-item-label caption class="app-detail__wrap">{{ m.key }}</q-item-label>
              </q-item-section>
              <q-item-section side><q-badge :color="statusColor(activeModule(m.status))">{{ t(`designer.moduleStatus.${m.status}`) }}</q-badge></q-item-section>
            </q-item>
          </q-list>
        </section>

        <section class="q-mb-lg" data-testid="app-relations">
          <div class="text-subtitle1 text-weight-medium">{{ t('apps.detail.relations') }}</div>
          <dl class="app-facts">
            <div v-for="r in relations" :key="r.id">
              <dt class="text-caption text-muted">{{ t(`apps.detail.${r.id}`) }}</dt>
              <dd class="app-detail__wrap">
                <template v-for="(id, i) in r.ids" :key="id">
                  <template v-if="i">{{ t('common.listSeparator') }}</template>
                  <router-link v-if="appByKey.has(id)" :to="`/system/apps/${encodeURIComponent(id)}`" class="text-primary">{{ appName(id) }}</router-link>
                  <template v-else>{{ appName(id) }}</template>
                </template>
                <template v-if="!r.ids.length">{{ t('apps.detail.none') }}</template>
              </dd>
            </div>
            <div>
              <dt class="text-caption text-muted">{{ t('apps.detail.referrers') }}</dt>
              <dd class="app-detail__wrap">{{ app.unaffiliatedReferrers.length ? joinList(app.unaffiliatedReferrers) : t('apps.detail.none') }}</dd>
            </div>
          </dl>
        </section>

        <AppIntegrationsSection :key="app.key" :app="app" :app-name="appName" :is-open="isOpen" :partners-state="partnersState" />

        <section class="q-mb-lg">
          <div class="text-subtitle1 text-weight-medium">{{ t('apps.detail.export') }}</div>
          <p class="text-caption text-muted q-mb-xs">{{ t('apps.detail.exportHint') }}</p>
          <q-btn outline no-caps icon="download" class="text-default" :label="t('apps.detail.exportButton')" :loading="downloading" data-testid="app-export" @click="download" />
        </section>

        <AppGroupMapSection :key="app.key" :app-key="app.key" />
      </template>

      <AppCloseDialog :app="closing" @close="closing = null" />
      <AppDeleteDialog :model-value="!!deleting" :app="deleting" @update:model-value="deleting = null" @deleted="(k) => { if (k === key) void router.push('/system/apps'); }" />
      <ExportNameFillDialog :groups="nameFills" :others="otherWarnings" @close="closeExportWarnings" />
    </template>
  </q-page>
</template>

<style scoped>
.app-detail__wrap { min-width: 0; overflow-wrap: anywhere; }
.app-detail__actions { display: flex; flex-wrap: wrap; gap: 0.5rem; }
.app-facts { display: grid; grid-template-columns: repeat(auto-fit, minmax(9rem, 1fr)); gap: 0.5rem 1rem; margin: 0.25rem 0 0.75rem; }
.app-facts > div { min-width: 0; }
.app-facts dd { margin: 0; overflow-wrap: anywhere; }
</style>
