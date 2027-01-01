<script setup lang="ts">
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { useQueryClient } from '@tanstack/vue-query';
import { useQuasar } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRecordLedger, useReverseRecord } from 'src/application/dynamic/queries/ledger-queries';
import { useLeaveNotify } from 'src/presentation/dynamic/use-leave-notify';
import { newIdempotencyKey } from 'src/services/api/idempotency';
import type { ApiError } from 'src/services/api/http';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { DynamicRecord } from 'src/domain/dynamic/types';

/**
 * periodLocked：這筆記錄在已鎖定的期間，沖銷單的日期由伺服器改填今天（s3b §4.9），對話框先說明；
 * 伺服器回了會改填的日期（reverseDates）就照列，沒有（欄位看不到）時用通用說明。
 */
const props = defineProps<{ recordId: number; moduleKey: string; periodLocked?: boolean }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const qc = useQueryClient();
const { watchLeave, notifyLeft, openResult } = useLeaveNotify();

const ledger = useRecordLedger(() => props.recordId);
const reverse = useReverseRecord();
const confirming = ref(false);
// 確認框關掉就不再屬於進行中的那次送出
let closed = 0;
watch(confirming, (open) => { if (!open) closed++; }, { flush: 'sync' });
// One key per record (the component is reused between records). Kept across a failed attempt so a resend takes effect once;
// dropped after a success or a 422 (key used for other content).
const idempotencyKeys = new Map<number, string>();
// 換到另一筆而元件沿用時收掉，開著的確認框不能拿來沖銷別筆
watch(() => props.recordId, () => { confirming.value = false; });

const info = computed(() => ledger.data.value);
// A reversing entry is itself never reversed, whatever the server says about a stale cache.
const canReverse = computed(() => !!info.value?.reversible && !info.value.reverses);
// 日期時間顯示到分鐘：沖銷當下的時間由伺服器決定，這裡只說明會改成今天
const reverseDates = computed(() => (info.value?.reverseDates ?? []).map((d) => ({
  field: resolveI18n(d.label, locale.value), date: d.value.length > 10 ? d.value.slice(0, 16).replace('T', ' ') : d.value,
})));
const link = (r: { id: number; title: string }) => ({ to: `/dynamic/${props.moduleKey}/${r.id}`, text: r.title || `#${r.id}` });

async function submit() {
  // 換到另一筆時元件可能沿用：通知要用的字送出前就記下
  const id = props.recordId;
  const label = { source: qc.getQueryData<DynamicRecord>(['record', id])?.title || `#${id}` };
  const idempotencyKey = idempotencyKeys.get(id) ?? newIdempotencyKey();
  idempotencyKeys.set(id, idempotencyKey);
  const mine = closed;
  const trip = watchLeave(() => closed === mine);
  try {
    const rec = await reverse.mutateAsync({ id, idempotencyKey });
    idempotencyKeys.delete(id);
    const place = await trip.where();
    if (place === 'ended') return;
    if (place === 'left') {
      notifyLeft('positive', t('ledger.reverse.leftDone', label), rec.title ? [rec.title] : []);
      return;
    }
    confirming.value = false;
    $q.notify({ type: 'positive', message: t('ledger.reverse.done') });
    await openResult(`/dynamic/${rec.moduleKey}/${rec.id}`, rec.title || `#${rec.id}`);
  } catch (e) {
    const err = e as ApiError;
    if (err.status === 422) idempotencyKeys.delete(id);
    const place = await trip.where();
    if (place === 'ended') return;
    // a conflict means the entry changed, so show its real state (the record that was sent, which may not be the one on screen)
    const changed = err.status === 409 || err.status === 403 || err.status === 404;
    if (changed) void qc.invalidateQueries({ queryKey: ['record-ledger', id] });
    if (place === 'left') {
      const reason = Object.values(err.errors ?? {}).flat().join('\n') || err.message || t('designer.saveFailed');
      notifyLeft('negative', t('ledger.reverse.leftFailed', label), [reason]);
      return;
    }
    // a network failure or a rejected input leaves the dialog open for another try
    if (changed) confirming.value = false;
    notifyError(err, t('designer.saveFailed'));
  } finally {
    trip.stop();
  }
}
</script>

<template>
  <div class="q-mb-md q-gutter-y-sm" data-testid="record-ledger">
    <div class="row items-center no-wrap text-muted">
      <q-icon name="lock" class="q-mr-sm" />
      <span>{{ t('ledger.entryNotice') }}</span>
    </div>
    <div v-if="info?.reverses" data-testid="ledger-reverses">
      <span class="text-muted">{{ t('ledger.reverse.reverses') }}：</span>
      <router-link :to="link(info.reverses).to">{{ link(info.reverses).text }}</router-link>
    </div>
    <div v-if="info?.reversedBy" data-testid="ledger-reversed-by">
      <span class="text-muted">{{ t('ledger.reverse.reversedBy') }}：</span>
      <router-link :to="link(info.reversedBy).to">{{ link(info.reversedBy).text }}</router-link>
    </div>
    <q-btn v-if="canReverse" outline color="primary" icon="undo" :label="t('ledger.reverse.button')" data-testid="reverse-open" @click="confirming = true" />

    <q-dialog v-model="confirming">
      <q-card class="record-ledger__dialog" data-testid="reverse-dialog">
        <q-card-section class="text-h6">{{ t('ledger.reverse.title') }}</q-card-section>
        <q-card-section>{{ t('ledger.reverse.confirm') }}</q-card-section>
        <q-card-section v-if="reverseDates.length" class="q-pt-none text-warning" data-testid="reverse-period-hint">
          <div v-for="d in reverseDates" :key="d.field">{{ t('periodLocks.reverseDateHint', d) }}</div>
        </q-card-section>
        <q-card-section v-else-if="periodLocked" class="q-pt-none text-warning" data-testid="reverse-period-hint">{{ t('periodLocks.reverseHint') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat :label="t('dynamic.cancel')" data-testid="reverse-cancel" />
          <q-btn color="primary" :label="t('ledger.reverse.ok')" :loading="reverse.isPending.value" data-testid="reverse-confirm" @click="submit" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </div>
</template>

<style scoped>
.record-ledger__dialog { width: 440px; max-width: 95vw; }
</style>
