<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { useOpsCenterSentItem } from 'src/application/dynamic/queries/ops-queries';
import { useCloseWhenDenied } from 'src/components/framework/useDialogScope';
import { formatTime, labelOr, prettyJson } from 'src/domain/ops/ops-format';

// 送出紀錄詳細（O3 設計 §13.1）：與事件詳細同一種寫法，手機全螢幕、其他寬度右側抽屜；原文 JSON 等寬字型、框內自己捲動
const props = defineProps<{ sentId: number | null }>();
const emit = defineEmits<{ close: [] }>();
const { t, te } = useI18n();
const $q = useQuasar();
const query = useOpsCenterSentItem(() => props.sentId);
const d = computed(() => query.data.value);
useCloseWhenDenied(() => props.sentId, () => query.losses.value, () => emit('close'));
const item = computed(() => d.value?.item);

const fields = computed(() => {
  const i = item.value;
  if (!i) return [];
  return [
    [t('ops.center.detail.time'), formatTime(i.sentUtc)],
    [t('ops.center.sent.kind'), labelOr(t, te, `ops.center.kind.${i.kind}`, i.kind)],
    [t('ops.center.detail.endpoint'), i.endpoint],
    [t('ops.center.sent.count'), String(i.itemCount)],
    [t('ops.center.detail.httpStatus'), i.httpStatus === undefined ? '—' : String(i.httpStatus)],
    [t('ops.center.sent.result'), labelOr(t, te, `ops.center.result.${i.resultCode}`, i.resultCode)],
    [t('ops.center.detail.summary'), i.responseSummary ?? '—'],
    [t('ops.center.detail.duration'), i.durationMs === undefined ? '—' : t('ops.center.detail.ms', { n: i.durationMs })],
  ] as [string, string][];
});
</script>

<template>
  <q-dialog
    :model-value="sentId !== null" :maximized="$q.screen.lt.sm" :position="$q.screen.lt.sm ? 'standard' : 'right'" full-height
    @update:model-value="(v) => { if (!v) emit('close'); }"
  >
    <q-card class="sent-detail column no-wrap" data-testid="sent-detail">
      <q-card-section class="row no-wrap items-start q-gutter-sm">
        <div class="col text-subtitle1">{{ t('ops.center.detail.title') }}</div>
        <q-btn flat round dense icon="close" :aria-label="t('designer.close')" data-testid="sent-detail-close" @click="emit('close')" />
      </q-card-section>
      <q-separator />
      <q-card-section v-if="query.isError.value" class="text-negative" data-testid="sent-detail-failed">{{ t('ops.loadFailed') }}</q-card-section>
      <q-card-section v-else-if="item" class="col scroll column no-wrap q-gutter-y-md">
        <q-list dense bordered separator>
          <q-item v-for="[k, v] in fields" :key="k">
            <q-item-section>
              <q-item-label caption>{{ k }}</q-item-label>
              <q-item-label style="overflow-wrap: anywhere">{{ v }}</q-item-label>
            </q-item-section>
          </q-item>
        </q-list>
        <div>
          <div class="text-subtitle2">{{ t('ops.center.detail.payload') }}</div>
          <pre v-if="d?.payloadJson" class="sent-pre" data-testid="sent-detail-payload">{{ prettyJson(d.payloadJson) }}</pre>
          <div v-else class="text-muted" data-testid="sent-detail-no-payload">{{ t('ops.center.detail.noPayload') }}</div>
        </div>
      </q-card-section>
      <q-card-section v-else class="text-muted">{{ t('designer.loading') }}</q-card-section>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.sent-detail { width: 560px; max-width: 100vw; }
.sent-pre {
  font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace;
  font-size: 12px;
  white-space: pre;
  overflow: auto;
  max-height: 60vh;
  margin: 0;
  padding: 8px;
  border: 1px solid var(--t-border);
  border-radius: 4px;
}
</style>
