<script setup lang="ts">
import { useQuasar } from 'quasar';
import { useI18n } from 'vue-i18n';
import { useCloseApp } from 'src/application/dynamic/queries/apps-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { joinList } from 'src/i18n/translate';
import type { AppInfo } from 'src/services/api/dynamic-api';
import { useAppActions } from './use-app-actions';

/** 關閉積木包的確認（清單與詳細頁共用）：有依賴它的積木包時只能連帶關閉。app 有值就打開。 */
const props = defineProps<{ app: AppInfo | null }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const closeApp = useCloseApp();
const { fail } = useAppActions();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);

function submit(cascade: boolean) {
  if (!props.app) return;
  closeApp.mutate({ key: props.app.key, cascade }, {
    onSuccess: (r) => {
      emit('close');
      $q.notify({ type: 'positive', message: t('apps.closed', { n: r.closed.length }) });
      r.warnings.forEach((w) => $q.notify({ type: 'warning', message: w }));
    },
    onError: (e) => fail(e, t('apps.closeFailed')),
  });
}
</script>

<template>
  <q-dialog :model-value="!!app" @update:model-value="emit('close')">
    <q-card class="close-card" data-testid="close-dialog">
      <q-card-section class="text-subtitle1">{{ t('apps.closeTitle', { name: app ? name(app.name) : '' }) }}</q-card-section>
      <q-card-section>
        <p>{{ t('apps.closeHint') }}</p>
        <div v-if="app?.dependents.length" class="text-warning" data-testid="close-dependents">
          {{ t('apps.closeDependents', { apps: joinList(app.dependents) }) }}
        </div>
        <div v-if="app?.unaffiliatedReferrers.length" class="text-muted" data-testid="close-referrers">
          {{ t('apps.closeReferrers', { modules: joinList(app.unaffiliatedReferrers) }) }}
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" @click="emit('close')" />
        <q-btn v-if="app?.dependents.length" color="negative" no-caps :label="t('apps.closeCascade')" :loading="closeApp.isPending.value" data-testid="close-cascade" @click="submit(true)" />
        <q-btn v-else color="negative" no-caps :label="t('apps.close')" :loading="closeApp.isPending.value" data-testid="close-confirm" @click="submit(false)" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.close-card { width: 100%; max-width: 560px; overflow-wrap: anywhere; }
</style>
