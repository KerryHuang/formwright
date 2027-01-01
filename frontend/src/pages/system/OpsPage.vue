<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query';
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { useOpsOverview } from 'src/application/dynamic/queries/ops-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import OpsBackupTab from 'src/presentation/ops/OpsBackupTab.vue';
import OpsCenterTab from 'src/presentation/ops/OpsCenterTab.vue';
import OpsChannelTab from 'src/presentation/ops/OpsChannelTab.vue';
import OpsHealthTab from 'src/presentation/ops/OpsHealthTab.vue';
import OpsIncidentsTab from 'src/presentation/ops/OpsIncidentsTab.vue';
import OpsOverviewTab from 'src/presentation/ops/OpsOverviewTab.vue';
import { isForbidden, type ApiError } from 'src/services/api/http';

// 維運監控頁（維運設計 §17.3）：六個分頁，URL query `tab` 記住；通知連結帶 `tab=incidents&incident=<id>` 直接開事件詳細
const TABS = ['overview', 'incidents', 'health', 'backup', 'channel', 'center'] as const;
type Tab = (typeof TABS)[number];

const { t } = useI18n();
const route = useRoute();
const router = useRouter();
const overview = useOpsOverview();

const tab = computed<Tab>({
  get: () => (TABS as readonly string[]).includes(String(route.query.tab)) ? (route.query.tab as Tab) : 'overview',
  set: (v) => { void router.replace({ query: { ...route.query, tab: v, incident: undefined } }); },
});
const incidentId = computed(() => {
  const n = Number(route.query.incident);
  return Number.isInteger(n) && n > 0 ? n : null;
});
function openIncident(id: number | null) {
  void router.replace({ query: { ...route.query, tab: 'incidents', incident: id ?? undefined } });
}

const err = computed(() => overview.error.value as ApiError | null);
const dbDown = (e: unknown) => (e as ApiError | null)?.status === 503 && (e as ApiError).code === 'databaseUnavailable';
// 分頁裡的查詢（事件、健康檢查、趨勢、通道）先遇到 503 也立刻整頁提示，不等下一次總覽輪詢（審查修正 3）。
// 解除條件是「失敗之後才開始」的總覽請求成功；用事件序號比先後，不用時間戳（同一毫秒、或初次載入時總覽先發後到都會誤判）
let seq = 0;
let overviewFetchSeq = 0;
let subDownSeq = 0;
const subDown = ref(false);
const qc = useQueryClient();
// 沒有權限要維持到總覽成功一次：之後的 503、斷線只代表還沒再確認過，不能把分頁與快取裡的內容放回來。
// 記在查詢快取，離開再回來也算數
const DENIED = ['ops-denied'];
const forbidden = ref(!!qc.getQueryData(DENIED));
watch([overview.error, overview.status], ([e, status]) => {
  if (!isForbidden(e) && status !== 'success') return;
  forbidden.value = isForbidden(e);
  qc.setQueryData(DENIED, forbidden.value);
}, { immediate: true });
const markDown = () => {
  subDown.value = true;
  subDownSeq = seq;
};
const stop = qc.getQueryCache().subscribe((ev) => {
  if (ev.type !== 'updated') return;
  seq += 1;
  const isOverview = ev.query.queryKey[0] === 'ops-overview';
  if (isOverview && ev.action.type === 'fetch') overviewFetchSeq = seq;
  else if (isOverview && ev.action.type === 'success' && overviewFetchSeq > subDownSeq) subDown.value = false;
  else if (!isOverview && ev.action.type === 'error' && dbDown(ev.action.error)) markDown();
});
// 寫入時才遇到也一樣：設定存檔失敗不重抓，不看這裡就要等下一次總覽輪詢
const stopMutations = qc.getMutationCache().subscribe((ev) => {
  if (ev.type !== 'updated' || ev.action.type !== 'error' || !dbDown(ev.action.error)) return;
  seq += 1;
  markDown();
});
onBeforeUnmount(() => { stop(); stopMutations(); });
/** 資料庫連不上：所有需登入的 API 都回 503，整頁改成提示（§17.2.9）。 */
const unavailable = computed(() => dbDown(err.value) || subDown.value);
// 提示期間分頁只藏起來、不卸載，填到一半的設定才會還在（#624）；恢復後由這裡重抓，不然會停在中斷時的錯誤或舊資料
watch(unavailable, (down) => {
  if (!down) void qc.refetchQueries({ type: 'active', predicate: ({ queryKey: [key] }) => key !== 'ops-overview' && String(key).startsWith('ops-') });
});
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <template v-else>
      <q-banner v-if="unavailable" class="bg-negative-soft" data-testid="ops-unavailable">
        <template #avatar><q-icon name="cloud_off" color="negative" /></template>
        {{ t('ops.unavailable') }}
      </q-banner>
      <div v-show="!unavailable">
        <div class="text-h6 q-mb-sm">{{ t('ops.title') }}</div>
        <q-banner v-if="overview.data.value?.memoryOnly" dense class="bg-info-soft q-mb-sm" data-testid="ops-memory-only">
          {{ t('ops.memoryOnly') }}
          <span v-if="overview.data.value.pendingDropped > 0" data-testid="ops-pending-dropped">
            {{ t('ops.pendingDropped', { n: overview.data.value.pendingDropped }) }}
          </span>
        </q-banner>
        <q-tabs v-model="tab" dense align="left" outside-arrows mobile-arrows class="q-mb-md" data-testid="ops-tabs">
          <q-tab v-for="name in TABS" :key="name" :name="name" :label="t(`ops.tabs.${name}`)" :data-testid="`ops-tab-${name}`" />
        </q-tabs>
        <q-tab-panels v-model="tab" animated keep-alive>
          <q-tab-panel name="overview" class="q-pa-none">
            <OpsOverviewTab :overview="overview.data.value" :loading="overview.isFetching.value" :failed="overview.isError.value" @open-incident="openIncident" @open-center="tab = 'center'" />
          </q-tab-panel>
          <q-tab-panel name="incidents" class="q-pa-none">
            <OpsIncidentsTab :incident-id="incidentId" @open-incident="openIncident" />
          </q-tab-panel>
          <q-tab-panel name="health" class="q-pa-none">
            <OpsHealthTab />
          </q-tab-panel>
          <q-tab-panel name="backup" class="q-pa-none">
            <OpsBackupTab :paused="unavailable" />
          </q-tab-panel>
          <q-tab-panel name="channel" class="q-pa-none">
            <OpsChannelTab :paused="unavailable" />
          </q-tab-panel>
          <q-tab-panel name="center" class="q-pa-none">
            <OpsCenterTab />
          </q-tab-panel>
        </q-tab-panels>
      </div>
    </template>
  </q-page>
</template>
