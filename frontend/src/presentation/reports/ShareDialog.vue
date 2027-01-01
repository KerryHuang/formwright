<script setup lang="ts">
import { ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useReportShareTargets, useSetReportShares } from 'src/application/dynamic/queries/reports-queries';
import DeniedField from 'src/components/framework/DeniedField.vue';
import { useLockedWhenDenied, useSentFrom } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import type { ApiError } from 'src/services/api/http';
import { joinList } from 'src/i18n/translate';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useSessionToast } from 'src/stores/session-notices';

const props = defineProps<{ reportId: number; open: boolean; groupIds: number[] }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const groups = useReportShareTargets();
const save = useSetReportShares();
const toast = useSessionToast();
const late = useLateNotify(() => [['report', props.reportId], ['report-share-targets']]);
const selected = ref<number[]>([]);
const error = ref('');
const opened = () => (props.open ? props.reportId : null);
// 每次開啟、換報表都從目前的分享狀態起算
watch(opened, (id) => {
  if (id === null) return;
  selected.value = [...props.groupIds];
  error.value = '';
}, { immediate: true });
// 名單是唯一的內容：這次開著的期間被拒過就不能再送；正在送的那一次照常有結果（#634）
const locked = useLockedWhenDenied(opened, groups);
const sentFrom = useSentFrom(opened);

async function submit() {
  if (!groups.data.value || locked.value) return;
  error.value = '';
  const here = sentFrom();
  const notifyLate = late();
  try {
    await save.mutateAsync({ id: props.reportId, groupIds: selected.value });
    toast({ type: 'positive', message: t('reports.shareSaved') });
    if (here()) emit('close');
  } catch (e) {
    const message = joinList(leftoverMessages(e as ApiError, [])) || t('reports.saveFailed');
    if (here()) error.value = message;
    else notifyLate({ type: 'negative', message });
  }
}
</script>

<template>
  <q-dialog :model-value="open" @update:model-value="emit('close')">
    <q-card style="width: 480px; max-width: 95vw">
      <q-card-section class="text-h6">{{ t('reports.shareTitle') }}</q-card-section>
      <q-card-section class="column">
        <div v-if="groups.isError.value" class="text-negative" data-testid="share-load-error">
          {{ t('reports.shareLoadFailed') }}
          <q-btn flat dense no-caps color="primary" :label="t('reports.shareRetry')" data-testid="share-retry" @click="groups.refetch()" />
        </div>
        <DeniedField v-if="locked" :label="t('reports.shareTitle')" reopen />
        <q-checkbox
          v-for="g in locked ? [] : groups.data.value ?? []" :key="g.id" v-model="selected" :val="g.id" dense
          :label="resolveI18n(g.name, locale)" :data-testid="`share-group-${g.id}`"
        />
        <div v-if="!locked && groups.data.value && groups.data.value.length === 0" class="text-muted">{{ t('reports.noGroups') }}</div>
        <div v-if="error" class="text-negative q-mt-sm" data-testid="share-error">{{ error }}</div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('reports.cancel')" data-testid="share-cancel" @click="emit('close')" />
        <q-btn color="primary" :label="t('reports.save')" :loading="save.isPending.value" :disable="!groups.data.value || locked" data-testid="share-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
