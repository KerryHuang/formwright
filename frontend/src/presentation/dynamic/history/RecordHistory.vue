<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRecordHistory } from 'src/application/dynamic/queries/records-queries';
import EmptyState from 'src/components/framework/EmptyState.vue';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { RecordHistoryEntry } from 'src/domain/dynamic/types';
import { formatLocalMinute } from 'src/presentation/format-minute';

const props = defineProps<{ recordId: number }>();
const { t, locale } = useI18n();
const SIZE = 20;

const recordId = computed(() => props.recordId);
const page = ref(1);
const size = ref(SIZE);
// 換記錄時回第 1 頁；sync 讓查詢不會先用新記錄配舊頁碼打一次
watch(recordId, () => { page.value = 1; }, { flush: 'sync' });
const query = useRecordHistory(recordId, page, size, locale);
const data = computed(() => (query.forbidden.value ? undefined : query.data.value));
const rows = computed(() => data.value?.items ?? []);
const pageCount = computed(() => Math.max(1, Math.ceil((data.value?.totalCount ?? 0) / SIZE)));

const columns = computed(() => ['time', 'user', 'field', 'oldValue', 'newValue'].map((name) => ({
  name, label: t(`dynamic.history.${name}`), field: name, align: 'left' as const,
})));

const timeText = (x: RecordHistoryEntry) => formatLocalMinute(x.changedTime);

function fieldText(x: RecordHistoryEntry) {
  // 註記列（補連動，s2e §4.14）沒有欄位：newText 是事件名稱
  if (x.operation === 'note') return t('dynamic.history.note', { name: x.newText ?? '' });
  const label = x.operation === 'create' ? t('dynamic.history.created')
    : x.operation === 'delete' ? t('dynamic.history.deleted')
      : x.operation === 'restore' ? t('dynamic.history.restored')
        : resolveI18n(x.fieldLabel, locale.value);
  if (!x.detail) return label;
  const name = resolveI18n(x.detail.moduleName, locale.value);
  return `${name}${x.detail.title ? ` › ${x.detail.title}` : ''}：${label}`;
}

/** 系統寫入的來由文字（s2e §4.9）；觸發單據另由 triggerText／triggerLink 呈現。 */
const causeLabel = (x: RecordHistoryEntry) => t(`dynamic.history.cause.${x.cause}`);

/** 觸發的單據：可讀時寫模組名稱與標題，不可讀時遮蔽。 */
function triggerText(x: RecordHistoryEntry) {
  if (!x.trigger?.readable) return t('dynamic.history.triggerHidden');
  return `${resolveI18n(x.trigger.moduleName, locale.value)}${x.trigger.title ? ` ${x.trigger.title}` : ''}`;
}

/** 可讀且帶得出位置的觸發單據才給連結；遮蔽的不給（審查 8）。 */
const triggerLink = (x: RecordHistoryEntry) => x.trigger?.readable && x.trigger.moduleKey && x.trigger.recordId
  ? `/dynamic/${x.trigger.moduleKey}/${x.trigger.recordId}` : null;
</script>

<template>
  <q-card flat bordered class="q-mt-md" data-testid="record-history">
    <q-card-section class="text-subtitle1">{{ t('dynamic.history.title') }}</q-card-section>
    <q-table flat dense hide-pagination :rows="rows" :columns="columns" row-key="id" :rows-per-page-options="[0]"
      :no-data-label="t('dynamic.history.empty')" :grid="$q.screen.lt.sm">
      <template #no-data>
        <!-- 目前條件的查詢成功回來才說沒有紀錄（暫時沿用的前次結果也算載入中；同一條件背景重抓不算，避免閃「載入中」）；讀取失敗另外說明 -->
        <div v-if="query.isError.value" class="full-width text-negative">{{ t('dynamic.loadFailed') }}</div>
        <div v-else-if="!query.isSuccess.value || query.isPlaceholderData.value" class="full-width text-muted">{{ t('designer.loading') }}</div>
        <EmptyState v-else :message="t('dynamic.history.empty')" :hint="t('dynamic.history.emptyHint')" />
      </template>
      <template #body="{ row }">
        <q-tr :props="{ row }" data-testid="history-row">
          <q-td>
            {{ timeText(row) }}
            <q-badge v-if="row.amendmentSeq" outline color="accent" class="q-ml-xs" :label="t('dynamic.history.inAmendment', { n: row.amendmentSeq })" data-testid="history-amendment" />
          </q-td>
          <!-- AI（MCP）代使用者寫入的列，在名稱旁標「經 AI」（#81）；其他來源與舊列不標 -->
          <q-td>
            {{ row.changedUserName }}
            <q-badge v-if="row.channel === 'mcp'" outline color="primary" class="q-ml-xs" role="img" :label="t('dynamic.history.viaAi')"
              :aria-label="t('dynamic.history.viaAiHint')" data-testid="history-via-ai"><q-tooltip>{{ t('dynamic.history.viaAiHint') }}</q-tooltip></q-badge>
          </q-td>
          <q-td v-if="row.operation === 'update'" style="overflow-wrap: anywhere; white-space: normal">
            {{ fieldText(row) }}
            <div v-if="row.cause" class="text-caption text-muted" style="overflow-wrap: anywhere; white-space: normal" data-testid="history-cause">
              <template v-if="!row.trigger">{{ causeLabel(row) }}</template>
              <i18n-t v-else keypath="dynamic.history.causeBy" tag="span" scope="global">
                <template #cause>{{ causeLabel(row) }}</template>
                <template #by><router-link v-if="triggerLink(row)" :to="triggerLink(row)!" data-testid="history-trigger-link">{{ triggerText(row) }}</router-link><template v-else>{{ triggerText(row) }}</template></template>
              </i18n-t>
            </div>
          </q-td>
          <q-td v-else colspan="3" style="overflow-wrap: anywhere; white-space: normal">{{ fieldText(row) }}</q-td>
          <template v-if="row.operation === 'update'">
            <q-td style="overflow-wrap: anywhere; white-space: normal">{{ row.oldText }}</q-td>
            <q-td style="overflow-wrap: anywhere; white-space: normal">{{ row.newText }}</q-td>
          </template>
        </q-tr>
      </template>
      <!-- 手機寬度改卡片，不在表格內橫捲 -->
      <template #item="{ row }">
        <div class="col-12 q-px-sm q-pb-sm">
          <q-card flat bordered data-testid="history-row">
            <q-card-section class="q-py-sm" style="overflow-wrap: anywhere">
              <div class="text-weight-medium">{{ fieldText(row) }}</div>
              <div v-if="row.cause && row.operation !== 'note'" class="text-caption text-muted" style="overflow-wrap: anywhere; white-space: normal" data-testid="history-cause">
              <template v-if="!row.trigger">{{ causeLabel(row) }}</template>
              <i18n-t v-else keypath="dynamic.history.causeBy" tag="span" scope="global">
                <template #cause>{{ causeLabel(row) }}</template>
                <template #by><router-link v-if="triggerLink(row)" :to="triggerLink(row)!" data-testid="history-trigger-link">{{ triggerText(row) }}</router-link><template v-else>{{ triggerText(row) }}</template></template>
              </i18n-t>
            </div>
              <template v-if="row.operation === 'update'">
                <div><span class="text-muted">{{ t('dynamic.history.oldValue') }}：</span>{{ row.oldText }}</div>
                <div><span class="text-muted">{{ t('dynamic.history.newValue') }}：</span>{{ row.newText }}</div>
              </template>
              <div class="text-caption text-muted">
                {{ row.changedUserName }}<q-badge v-if="row.channel === 'mcp'" outline color="primary" class="q-mx-xs" role="img"
                  :label="t('dynamic.history.viaAi')" :aria-label="t('dynamic.history.viaAiHint')" data-testid="history-via-ai"><q-tooltip>{{ t('dynamic.history.viaAiHint') }}</q-tooltip></q-badge>・{{ timeText(row) }}
                <q-badge v-if="row.amendmentSeq" outline color="accent" class="q-ml-xs" :label="t('dynamic.history.inAmendment', { n: row.amendmentSeq })" data-testid="history-amendment" />
              </div>
            </q-card-section>
          </q-card>
        </div>
      </template>
    </q-table>
    <div v-if="pageCount > 1" class="flex flex-center q-pa-sm">
      <q-pagination v-model="page" :max="pageCount" direction-links data-testid="history-pagination" />
    </div>
  </q-card>
</template>
