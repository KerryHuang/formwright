<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query';
import { copyToClipboard, useQuasar, type QTableColumn } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useCheckOpsCenterUpdate, useOpsCenter, useOpsCenterSent, useSentPage } from 'src/application/dynamic/queries/ops-queries';
import { useSaveSystemPolicy } from 'src/application/dynamic/queries/policies-queries';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { formatTime, labelOr } from 'src/domain/ops/ops-format';
import type { SentLogItem } from 'src/domain/ops/ops-types';
import SentLogDetailDialog from 'src/presentation/ops/SentLogDetailDialog.vue';
import TelemetryWhitelist from 'src/presentation/ops/TelemetryWhitelist.vue';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { useDialogScope } from 'src/components/framework/useDialogScope';

// 維運中心分頁（O3 設計 §13.1）：地端版的匿名錯誤回報、新版本通知；雲端版的事件推送（沒有開關，O3-U4）；兩版都有最近送出內容。
// 間隔、冷卻秒數都從 API 取（鐵則 2），前端不留常數。
const { t, te } = useI18n();
const $q = useQuasar();
const qc = useQueryClient();
const notifyError = useNotifyError();
const center = useOpsCenter();
const sent = useOpsCenterSent();
const c = computed(() => center.data.value);
const tel = computed(() => c.value?.telemetry);
const upd = computed(() => c.value?.update);
const push = computed(() => c.value?.push);
const pushStatus = computed(() => (push.value ? t(`ops.center.push.state.${push.value.state}`, { n: push.value.clockSkewSeconds ?? 0 }) : ''));

const telemetryStatus = computed(() => {
  const x = tel.value;
  if (!c.value || !x) return '';
  if (!c.value.configured) return t('ops.center.telemetry.notConfigured');
  if (!x.enabled) return t('ops.center.telemetry.off');
  if (x.consent === 'waiting') return t('ops.center.telemetry.waiting', { time: formatTime(x.startsAtUtc) });
  if (x.consent === 'notAsked') return t('ops.center.telemetry.notAsked');
  // 間隔整除 60 分鐘顯示小時，否則顯示分鐘
  return x.intervalMinutes % 60 === 0
    ? t('ops.center.telemetry.runningHours', { n: x.intervalMinutes / 60 })
    : t('ops.center.telemetry.runningMinutes', { n: x.intervalMinutes });
});

const resultText = (code: string) => labelOr(t, te, `ops.center.result.${code}`, code);
const sentSummary = (i: SentLogItem | undefined) => (i ? `${formatTime(i.sentUtc)}　${resultText(i.resultCode)}` : t('ops.center.never'));

// 開關寫政策；成功後刷新本分頁狀態與總覽
const savePolicy = useSaveSystemPolicy();
function setPolicy(code: string, value: boolean) {
  savePolicy.mutate({ code, value }, {
    onSuccess: () => Promise.all(['ops-center', 'ops-overview'].map((k) => qc.invalidateQueries({ queryKey: [k] }))),
    onError: (e) => notifyError(e, errorText(e)),
  });
}

/** 後端錯誤代碼 → 在地化訊息；沒登記的代碼用後端訊息。 */
function errorText(e: unknown): string {
  const err = e as Partial<ApiError> | null;
  if (err?.code && te(`ops.center.error.${err.code}`)) return t(`ops.center.error.${err.code}`, { seconds: upd.value?.checkCooldownSeconds ?? 0 });
  return err?.message || t('ops.saveFailed');
}

const check = useCheckOpsCenterUpdate();
function checkNow() {
  check.mutate(undefined, {
    // 429 沿用後端訊息（已帶剩餘秒數）；其他代碼照對照表
    onError: (e) => {
      const err = e as unknown as Partial<ApiError>;
      $q.notify({ type: 'negative', message: err.status === 429 && err.message ? err.message : errorText(e) });
    },
    onSuccess: () => $q.notify({ type: 'positive', message: t('ops.center.update.checked') }),
  });
}

async function copyId() {
  const id = tel.value?.installationId;
  if (!id) return;
  try {
    await copyToClipboard(id);
    $q.notify({ type: 'positive', message: t('ops.center.telemetry.copied') });
  } catch {
    $q.notify({ type: 'negative', message: t('ops.center.telemetry.copyFailed') });
  }
}

// 送出紀錄：第一頁走查詢，「載入更多」的後續頁接在後面；第一頁重新讀回時（立即檢查後）重新開始
const extra = ref<SentLogItem[]>([]);
const nextBefore = ref<number | undefined>(undefined);
const moreLoading = ref(false);
watch(() => sent.data.value, (v) => { extra.value = []; nextBefore.value = v?.nextBeforeId; }, { immediate: true });
const rows = computed(() => [...(sent.data.value?.items ?? []), ...extra.value]);
const loadPage = useSentPage();
async function loadMore() {
  if (nextBefore.value === undefined) return;
  moreLoading.value = true;
  try {
    const page = await loadPage(nextBefore.value);
    extra.value = [...extra.value, ...page.items];
    nextBefore.value = page.nextBeforeId;
  } catch (e) {
    notifyError(e, t('ops.loadFailed'));
  } finally {
    moreLoading.value = false;
  }
}

// 820 寬（sm）隱藏「件數」欄；390 寬改卡片
const columns = computed<QTableColumn<SentLogItem>[]>(() => [
  { name: 'sentUtc', label: t('ops.center.sent.time'), align: 'left', field: (i) => formatTime(i.sentUtc) },
  { name: 'kind', label: t('ops.center.sent.kind'), align: 'left', field: (i) => labelOr(t, te, `ops.center.kind.${i.kind}`, i.kind) },
  ...($q.screen.sm ? [] : [{ name: 'itemCount', label: t('ops.center.sent.count'), align: 'right' as const, field: (i: SentLogItem) => i.itemCount }]),
  { name: 'result', label: t('ops.center.sent.result'), align: 'left', field: (i) => resultText(i.resultCode) },
]);

const openId = ref<number | null>(null);
useDialogScope({ denied: () => sent.forbidden.value || isForbidden(center.error.value) }, () => { openId.value = null; });
</script>

<template>
  <div v-if="center.isError.value" class="text-negative" data-testid="center-failed">{{ t('ops.loadFailed') }}</div>
  <div v-else-if="!c" class="text-muted">{{ t('designer.loading') }}</div>
  <div v-else class="column no-wrap q-gutter-y-md">
    <div v-if="c.label">
      <q-chip dense outline color="primary" data-testid="center-label">{{ t('ops.center.label', { label: c.label }) }}</q-chip>
    </div>

    <div class="row q-col-gutter-md">
      <template v-if="c.edition === 'Cloud'">
        <div class="col-12 col-sm-6 col-xl-4">
          <q-card flat bordered class="full-height" data-testid="center-push">
            <q-card-section class="column no-wrap q-gutter-y-sm">
              <div class="text-subtitle1">{{ t('ops.center.push.title') }}</div>
              <div :class="{ 'text-negative': push && !['ok', 'pending'].includes(push.state) }" data-testid="center-push-status" style="overflow-wrap: anywhere">{{ pushStatus }}</div>
              <div v-if="push?.configured" class="text-body2" data-testid="center-push-interval">{{ t('ops.center.push.interval', { n: push.intervalMinutes }) }}</div>
              <div data-testid="center-push-success">
                <div class="text-caption text-muted">{{ t('ops.center.push.lastSuccess') }}</div>
                <div>{{ push?.lastSuccessUtc ? formatTime(push.lastSuccessUtc) : t('ops.center.never') }}</div>
              </div>
              <div v-if="push?.lastFailure" data-testid="center-push-failure">
                <div class="text-caption text-muted">{{ t('ops.center.push.lastFailure') }}</div>
                <div style="overflow-wrap: anywhere">{{ formatTime(push.lastFailure.atUtc) }}　{{ resultText(push.lastFailure.code) }}</div>
              </div>
              <div v-if="push?.keyId" data-testid="center-push-key">
                <div class="text-caption text-muted">{{ t('ops.center.push.keyId') }}</div>
                <code class="installation-id">{{ push.keyId }}</code>
              </div>
            </q-card-section>
          </q-card>
        </div>
        <div class="col-12 col-sm-6 col-xl-4">
          <q-card flat bordered class="full-height" data-testid="center-cloud-help">
            <q-card-section class="column no-wrap q-gutter-y-sm">
              <div class="text-subtitle1">{{ t('ops.center.help.title') }}</div>
              <div class="text-body2" data-testid="center-cloud-note">{{ t('ops.center.push.note') }}</div>
            </q-card-section>
          </q-card>
        </div>
      </template>
      <template v-else>
        <div class="col-12 col-sm-6 col-xl-4">
          <q-card flat bordered class="full-height" data-testid="center-telemetry">
            <q-card-section class="column no-wrap q-gutter-y-sm">
              <div class="text-subtitle1">{{ t('ops.center.telemetry.title') }}</div>
              <div data-testid="center-telemetry-status" style="overflow-wrap: anywhere">{{ telemetryStatus }}</div>
              <q-toggle
                v-if="tel" :model-value="tel.enabled" :label="t('ops.center.telemetry.enabled')" :disable="savePolicy.isPending.value"
                data-testid="center-telemetry-toggle" @update:model-value="(v: boolean) => setPolicy('ops.telemetryEnabled', v)"
              />
              <div v-if="tel?.installationId" data-testid="center-installation">
                <div class="text-caption text-muted">{{ t('ops.center.telemetry.installationId') }}</div>
                <code class="installation-id" data-testid="center-installation-id">{{ tel.installationId }}</code>
                <div>
                  <q-btn flat dense no-caps color="primary" icon="content_copy" :label="t('ops.center.telemetry.copy')" data-testid="center-installation-copy" @click="copyId" />
                </div>
                <div class="text-caption text-muted">{{ t('ops.center.telemetry.installationIdHint') }}</div>
              </div>
              <div data-testid="center-telemetry-last">
                <div class="text-caption text-muted">{{ t('ops.center.telemetry.lastSent') }}</div>
                <div style="overflow-wrap: anywhere">{{ sentSummary(tel?.lastSent) }}</div>
              </div>
              <div v-if="tel?.retryAfterUtc" class="text-body2" data-testid="center-retry-after">
                {{ t('ops.center.telemetry.retryAfter', { time: formatTime(tel.retryAfterUtc) }) }}
              </div>
              <TelemetryWhitelist />
            </q-card-section>
          </q-card>
        </div>

        <div class="col-12 col-sm-6 col-xl-4">
          <q-card flat bordered class="full-height" data-testid="center-update">
            <q-card-section class="column no-wrap q-gutter-y-sm">
              <div class="text-subtitle1">{{ t('ops.center.update.title') }}</div>
              <q-toggle
                v-if="upd" :model-value="upd.enabled" :label="t('ops.center.update.enabled')" :disable="savePolicy.isPending.value"
                data-testid="center-update-toggle" @update:model-value="(v: boolean) => setPolicy('ops.updateCheckEnabled', v)"
              />
              <div v-if="upd" data-testid="center-update-version">{{ t('ops.center.update.currentVersion', { version: upd.currentVersion }) }}</div>
              <div v-if="upd?.isDev" class="text-muted" data-testid="center-update-dev">{{ t('ops.center.update.dev') }}</div>
              <div v-else-if="upd?.latest" class="row items-center q-gutter-x-sm" data-testid="center-update-latest">
                <span>{{ t('ops.center.update.available', { version: upd.latest.version }) }}</span>
                <q-badge v-if="upd.latest.security" color="negative" data-testid="center-update-security">{{ t('ops.center.security') }}</q-badge>
                <a v-if="upd.latest.notesUrl" :href="upd.latest.notesUrl" target="_blank" rel="noopener" data-testid="center-update-notes">{{ t('ops.center.update.notes') }}</a>
              </div>
              <div v-else-if="upd" class="text-muted" data-testid="center-update-latest-none">{{ t('ops.center.update.upToDate') }}</div>
              <div data-testid="center-update-last">
                <div class="text-caption text-muted">{{ t('ops.center.update.lastCheck') }}</div>
                <div style="overflow-wrap: anywhere">{{ sentSummary(upd?.lastCheck) }}</div>
              </div>
              <div>
                <q-btn color="primary" outline no-caps :label="t('ops.center.update.checkNow')" :loading="check.isPending.value" data-testid="center-check-now" @click="checkNow" />
              </div>
            </q-card-section>
          </q-card>
        </div>

        <div class="col-12 col-sm-6 col-xl-4">
          <q-card flat bordered class="full-height" data-testid="center-help">
            <q-card-section class="column no-wrap q-gutter-y-sm">
              <div class="text-subtitle1">{{ t('ops.center.help.title') }}</div>
              <div class="text-body2">{{ t('ops.center.help.telemetry') }}</div>
              <div class="text-body2">{{ t('ops.center.help.update') }}</div>
            </q-card-section>
          </q-card>
        </div>
      </template>
    </div>

      <div>
        <div class="text-subtitle1 q-mb-xs">{{ t('ops.center.sent.title') }}</div>
        <div v-if="sent.isError.value || sent.forbidden.value" class="text-negative">{{ t('ops.loadFailed') }}</div>
        <q-table
          v-else flat bordered row-key="id" :rows="rows" :columns="columns" :rows-per-page-options="[0]" hide-pagination
          :no-data-label="t('ops.center.sent.empty')" :grid="$q.screen.lt.sm" data-testid="center-sent"
        >
          <template #body="props">
            <q-tr :props="props" class="cursor-pointer" :data-testid="`center-sent-${props.row.id}`" @click="openId = props.row.id">
              <q-td v-for="col in props.cols" :key="col.name" :props="props">{{ col.value }}</q-td>
            </q-tr>
          </template>
          <template #item="{ row, cols }">
            <div class="col-12 q-py-xs">
              <q-card flat bordered class="cursor-pointer" :data-testid="`center-sent-${row.id}`" @click="openId = row.id">
                <q-list dense>
                  <q-item v-for="col in cols" :key="col.name">
                    <q-item-section>
                      <q-item-label caption>{{ col.label }}</q-item-label>
                      <q-item-label style="overflow-wrap: anywhere">{{ col.value }}</q-item-label>
                    </q-item-section>
                  </q-item>
                </q-list>
              </q-card>
            </div>
          </template>
        </q-table>
        <div v-if="nextBefore !== undefined && !sent.forbidden.value" class="q-mt-sm">
          <q-btn flat no-caps color="primary" :label="t('ops.loadMore')" :loading="moreLoading" data-testid="center-sent-more" @click="loadMore" />
        </div>
      </div>

    <SentLogDetailDialog :sent-id="openId" @close="openId = null" />
  </div>
</template>

<style scoped>
.installation-id { display: block; overflow-wrap: anywhere; word-break: break-all; }
</style>
