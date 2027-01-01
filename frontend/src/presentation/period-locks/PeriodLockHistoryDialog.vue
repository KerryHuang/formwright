<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuery } from '@tanstack/vue-query';
import { hideDenied } from 'src/application/dynamic/queries/denied-queries';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { PeriodLockGroup } from 'src/domain/dynamic/period-lock-types';
import PeriodLockHistoryList from 'src/presentation/period-locks/PeriodLockHistoryList.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';

// 「看全部」：鎖定組的完整歷程，分頁讀取。
const props = defineProps<{ group: PeriodLockGroup }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const PAGE_SIZE = 20;
const page = ref(1);
const history = hideDenied(computed(() => ['period-lock-history', props.group.code, page.value]), (o) => useQuery({
  ...o,
  queryFn: () => dynamicApi.getPeriodLockHistory(props.group.code, page.value, PAGE_SIZE),
}), 2);
useDialogScope({ denied: () => history.forbidden.value }, () => emit('close'));
const pages = computed(() => Math.max(1, Math.ceil((history.data.value?.total ?? 0) / PAGE_SIZE)));
</script>

<template>
  <q-dialog :model-value="true" :maximized="$q.screen.lt.sm" @update:model-value="emit('close')">
    <q-card :style="$q.screen.lt.sm ? undefined : 'width: 640px; max-width: 95vw'" data-testid="period-lock-history-dialog">
      <q-card-section class="text-h6" style="overflow-wrap: anywhere">
        {{ t('periodLocks.historyTitle', { name: resolveI18n(group.name, locale) }) }}
      </q-card-section>
      <q-card-section>
        <div v-if="history.isError.value" class="text-negative">{{ t('dynamic.loadFailed') }}</div>
        <div v-else-if="!history.data.value" class="text-muted">{{ t('designer.loading') }}</div>
        <PeriodLockHistoryList v-else :items="history.data.value.items" />
      </q-card-section>
      <q-card-actions align="between">
        <q-pagination v-if="pages > 1" v-model="page" :max="pages" :max-pages="5" boundary-numbers dense />
        <q-space />
        <q-btn flat no-caps :label="t('designer.close')" @click="emit('close')" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
