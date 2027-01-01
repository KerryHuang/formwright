<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useAppGroupMap } from 'src/application/dynamic/queries/apps-queries';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { AppGroupMapRow } from 'src/services/api/dynamic-api';
import AppSubstitutionList from './AppSubstitutionList.vue';
import GroupMapDialog from './GroupMapDialog.vue';
import LoadFailed from './LoadFailed.vue';
import { useAppActions } from './use-app-actions';

/** 積木包詳細頁的群組對應區（階段 5 設計 §9.2、§9.3）：看得到頁面的人都看得到對應，調整要權限設定權（後端另外擋）。 */
const props = defineProps<{ appKey: string }>();
const { t, locale } = useI18n();
const { me } = useAppActions();
const map = useAppGroupMap(computed(() => props.appKey));
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);
const canAdjust = computed(() => !!me.data.value?.permissionAdmin);
const rows = computed(() => map.data.value?.groups ?? []);
const substitutions = computed(() => rows.value.flatMap((g) => g.substitutions));
const target = (g: AppGroupMapRow) => (g.status === 'mapped' ? name(g.groupName!) : t(`apps.detail.groupMap.${g.status}`));
const adjusting = ref<AppGroupMapRow | null>(null);
useDialogScope({ denied: () => map.forbidden.value }, () => { adjusting.value = null; });
</script>

<template>
  <section class="q-mb-lg" data-testid="app-group-map">
    <div class="text-subtitle1 text-weight-medium">{{ t('apps.detail.groupMap.title') }}</div>
    <div v-if="map.isLoading.value" class="text-center" data-testid="group-map-loading"><q-spinner /></div>
    <LoadFailed v-else-if="map.isError.value" :loading="map.isFetching.value" data-testid="group-map-failed" @retry="map.refetch()" />
    <div v-else-if="map.data.value && !map.data.value.available" class="text-muted" data-testid="group-map-unavailable">{{ t('apps.detail.groupMap.unavailable') }}</div>
    <div v-else-if="map.data.value && !rows.length" class="text-muted">{{ t('apps.detail.groupMap.empty') }}</div>
    <template v-else-if="map.data.value">
      <p class="text-caption text-muted q-mb-xs">{{ t('apps.detail.groupMap.hint') }}</p>
      <div v-if="me.data.value && !canAdjust" class="text-caption text-warning q-mb-xs" data-testid="group-map-no-permission">{{ t('apps.detail.groupMap.noPermission') }}</div>
      <div class="group-map" role="table" :aria-label="t('apps.detail.groupMap.title')">
        <div class="group-map__row group-map__row--head text-caption text-muted" role="row">
          <span role="columnheader">{{ t('apps.detail.groupMap.packageGroup') }}</span>
          <span role="columnheader">{{ t('apps.detail.groupMap.target') }}</span>
          <span role="columnheader">{{ t('apps.detail.actions') }}</span>
        </div>
        <div v-for="g in rows" :key="g.code" class="group-map__row" role="row" data-testid="group-map-row">
          <div role="cell">{{ name(g.name) }} <span class="text-muted">({{ g.code }})</span></div>
          <div role="cell" :class="{ 'text-warning': g.status !== 'mapped' }"><span class="group-map__arrow" aria-hidden="true">→ </span>{{ target(g) }}</div>
          <div role="cell">
            <q-btn outline dense no-caps class="text-default" :label="t('apps.detail.groupMap.adjust')" :aria-label="`${t('apps.detail.groupMap.adjust')} ${name(g.name)}`"
              :disable="!canAdjust" data-testid="group-map-adjust" @click="adjusting = g" />
          </div>
        </div>
      </div>
      <div v-if="substitutions.length" class="q-mt-sm" data-testid="group-map-substitutions">
        <p class="text-body2 q-mb-xs">{{ t('apps.detail.groupMap.substHint') }}</p>
        <AppSubstitutionList :substitutions="substitutions" links />
      </div>
    </template>
    <GroupMapDialog v-if="adjusting" :app-key="appKey" :group="adjusting" @close="adjusting = null" />
  </section>
</template>

<style scoped>
.group-map { border: 1px solid var(--t-border); border-radius: 4px; }
.group-map__row { display: grid; grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) minmax(5rem, auto); gap: 0.75rem; padding: 0.5rem 0.75rem; align-items: center; }
.group-map__row + .group-map__row { border-top: 1px solid var(--t-border); }
.group-map__row > * { min-width: 0; overflow-wrap: anywhere; }
.group-map__arrow { display: none; }
/* 390：積木包群組、對應的群組各一行的卡片，操作鈕在下方 */
@media (max-width: 599px) {
  .group-map { border: 0; }
  .group-map__row { grid-template-columns: minmax(0, 1fr); gap: 0.25rem; border: 1px solid var(--t-border); border-radius: 4px; margin-bottom: 0.5rem; }
  .group-map__row--head { display: none; }
  .group-map__arrow { display: inline; }
}
</style>
