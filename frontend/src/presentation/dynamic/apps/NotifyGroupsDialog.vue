<script setup lang="ts">
import { useQuery } from '@tanstack/vue-query';
import { useQuasar } from 'quasar';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSetIntegrationNotify } from 'src/application/dynamic/queries/apps-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { joinList } from 'src/i18n/translate';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import { dynamicApi, type AppIntegrationNotifyEvent } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import LoadFailed from './LoadFailed.vue';

/** 調整整合事件的變更通知群組（#576）：多選，全部拿掉就是不通知任何人。 */
const props = defineProps<{ appKey: string; code: string; event: AppIntegrationNotifyEvent }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);
const adminGroups = useQuery({ queryKey: ['admin-groups'], queryFn: dynamicApi.getAdminGroups });
const save = useSetIntegrationNotify(computed(() => props.appKey));

const options = computed(() => (adminGroups.data.value ?? []).map((g) => ({ value: g.id, label: name(g.nameI18n) })));
const picked = ref<number[]>(props.event.groups.map((g) => g.id));
const error = ref('');

function submit() {
  error.value = '';
  save.mutate({ code: props.code, event: props.event.event, groupIds: picked.value }, {
    onSuccess: () => {
      $q.notify({ type: 'positive', message: t('apps.detail.integration.notify.saved') });
      emit('close');
    },
    onError: (e) => {
      error.value = joinList(leftoverMessages(e as unknown as ApiError, [])) || t('apps.detail.integration.notify.failed');
      // 群組可能剛被刪掉：重抓選項讓使用者重選
      void adminGroups.refetch();
    },
  });
}
</script>

<template>
  <q-dialog :model-value="true" :persistent="save.isPending.value" @update:model-value="emit('close')">
    <q-card class="notify-dialog" data-testid="integration-notify-dialog">
      <q-card-section class="text-subtitle1">{{ t('apps.detail.integration.notify.title', { event: name(event.name) }) }}</q-card-section>
      <q-card-section class="q-pt-none">
        <LoadFailed v-if="adminGroups.isError.value" class="q-mb-sm" :message="t('apps.detail.groupMap.groupsFailed')" :loading="adminGroups.isFetching.value"
          data-testid="integration-notify-groups-failed" @retry="adminGroups.refetch()" />
        <q-select v-model="picked" dense outlined multiple use-chips emit-value map-options :options="options" :loading="adminGroups.isLoading.value"
          :label="t('apps.detail.integration.notify.groups')" :disable="save.isPending.value || !adminGroups.data.value" data-testid="integration-notify-groups" />
        <p class="text-caption text-muted q-mt-sm q-mb-none">{{ t('apps.detail.integration.notify.hint') }}</p>
        <div v-if="error" class="text-negative q-mt-sm" role="alert" data-testid="integration-notify-error">{{ error }}</div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" :disable="save.isPending.value" @click="emit('close')" />
        <q-btn color="primary" no-caps :label="t('dynamic.save')" :loading="save.isPending.value" :disable="!adminGroups.data.value" data-testid="integration-notify-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.notify-dialog { width: 100%; max-width: 480px; overflow-wrap: anywhere; }
</style>
