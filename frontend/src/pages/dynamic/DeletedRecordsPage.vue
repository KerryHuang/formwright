<script setup lang="ts">
import type { QTableColumn } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute } from 'vue-router';
import { useDeletedBatch, useDeletedBatches, useRestoreBatch } from 'src/application/dynamic/queries/deleted-records-queries';
import { useModuleSchema } from 'src/application/dynamic/queries/schema-queries';
import EmptyState from 'src/components/framework/EmptyState.vue';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useCloseWhenDenied, useDialogScope } from 'src/components/framework/useDialogScope';
import type { DeletedBatch, RestoreMissing, RestoreResult } from 'src/domain/dynamic/deleted-records';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { formatTime } from 'src/domain/ops/ops-format';
import DynamicDetail from 'src/presentation/dynamic/components/DynamicDetail.vue';
import DetailTables from 'src/presentation/dynamic/details/DetailTables.vue';
import type { ApiError } from 'src/services/api/http';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useSessionToast } from 'src/stores/session-notices';

/** 已刪除的記錄（階段 5 設計 §8.2）：列出、唯讀預覽、逐筆還原。能不能還原由後端判斷，這裡只顯示原因。 */
const SIZE = 20;
const route = useRoute();
const { t, locale } = useI18n();
const moduleKey = computed(() => String(route.params.moduleKey));
const page = ref(1);
const schemaQuery = useModuleSchema(moduleKey);
const schema = computed(() => schemaQuery.data.value);
const list = useDeletedBatches(moduleKey, page, SIZE);
const rows = computed(() => list.data.value?.items ?? []);
const pageCount = computed(() => Math.max(1, Math.ceil((list.data.value?.totalCount ?? 0) / SIZE)));
const forbidden = computed(() => list.forbidden.value || schemaQuery.forbidden.value);
// 最後一頁的最後一筆還原後，那一頁就不存在了；被拒時不知道有幾頁，不改目前頁碼
watch(pageCount, (n) => { if (!forbidden.value && page.value > n) page.value = n; });

const titleOf = (b: DeletedBatch) => b.title || t('dynamic.deletedRecords.untitled', { id: b.recordId });
const alsoText = (b: DeletedBatch) => (b.alsoDeleted > 0 ? t('dynamic.deletedRecords.also', { n: b.alsoDeleted }) : '');
const daysText = (b: DeletedBatch) => t('dynamic.deletedRecords.days', { n: b.daysLeft });
const columns = computed<QTableColumn<DeletedBatch>[]>(() => [
  { name: 'title', label: t('dynamic.titleColumn'), align: 'left', field: titleOf },
  { name: 'also', label: t('dynamic.deletedRecords.alsoColumn'), align: 'left', field: alsoText },
  { name: 'by', label: t('dynamic.deletedRecords.by'), align: 'left', field: 'deletedBy' },
  { name: 'time', label: t('dynamic.deletedRecords.time'), align: 'left', field: (b) => formatTime(b.deletedUtc) },
  { name: 'days', label: t('dynamic.deletedRecords.daysLeft'), align: 'left', field: daysText },
  { name: 'actions', label: '', align: 'right', field: 'id' },
]);

const previewId = ref<number | null>(null);
const previewOpen = computed({ get: () => previewId.value !== null, set: (v) => { if (!v) previewId.value = null; } });
const preview = useDeletedBatch(previewId);

/** 上一次還原的結果留在頁面上：沒接回的參照、被擋的原因都要看得完，不用會消失的提示。 */
const done = ref<{ title: string; result: RestoreResult }>();
const blocked = ref<{ title: string; message: string; missing?: RestoreMissing | undefined }>();
/** 缺少的參照目標：清單有上限、看不到的只有筆數；只有一筆時訊息本身就說完了。清單是空的時候，訊息已經講掉看不到的其中一筆。 */
const missingInfo = computed(() => {
  const m = blocked.value?.missing;
  if (!m) return undefined;
  const more = m.missingTotal - m.hiddenMissing - m.missing.length;
  const hidden = m.missing.length ? m.hiddenMissing : m.hiddenMissing - 1;
  // 只有一筆時訊息已經講了，不重複列；認不出目標模組的例外，要說明
  return m.missing.length > 1 || more > 0 || hidden > 0 || m.missing.some((x) => !x.targetModuleKey) ? { items: m.missing, more, hidden } : undefined;
});
watch(moduleKey, () => { page.value = 1; });
const dialogs = useDialogScope({ denied: () => forbidden.value, target: () => moduleKey.value }, () => { previewId.value = null; done.value = undefined; blocked.value = undefined; });
useCloseWhenDenied(() => previewId.value, () => preview.losses.value, () => { previewId.value = null; });

const restoring = useRestoreBatch();
const restoringId = ref<number>();
const toast = useSessionToast();
const late = useLateNotify(() => [['deleted-batches', moduleKey.value]]);
async function restore(b: DeletedBatch) {
  const title = titleOf(b);
  const here = dialogs.mark();
  const notifyLate = late();
  done.value = undefined;
  blocked.value = undefined;
  restoringId.value = b.id;
  try {
    const result = await restoring.mutateAsync({ id: b.id, rowVersion: b.rowVersion });
    if (here()) done.value = { title, result };
    (here() ? toast : notifyLate)({ type: 'positive', message: t('dynamic.deletedRecords.restored', { title }) });
  } catch (e) {
    const err = e as ApiError;
    const field = Object.values(err.errors ?? {}).flat().find((m) => !!m);
    const message = field ?? err.message ?? t('dynamic.deletedRecords.failed');
    if (here()) blocked.value = { title, message, missing: err.restoreMissing };
    else notifyLate({ type: 'negative', message: t('dynamic.deletedRecords.blocked', { title }), caption: message });
  } finally {
    restoringId.value = undefined;
    if (here() && previewId.value === b.id) previewId.value = null;   // 途中可能已經打開另一批的預覽
  }
}
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <template v-else>
      <div class="row items-center no-wrap q-mb-sm" style="gap: 8px">
        <q-btn flat round dense icon="arrow_back" :aria-label="t('dynamic.backTo', { name: resolveI18n(schema?.name, locale) })" :to="`/dynamic/${moduleKey}`" data-testid="deleted-back" />
        <div class="text-h6" style="min-width: 0; overflow-wrap: anywhere">{{ t('dynamic.deletedRecords.titleOf', { name: resolveI18n(schema?.name, locale) }) }}</div>
      </div>
      <div class="text-caption text-muted q-mb-md">{{ t('dynamic.deletedRecords.hint') }}</div>

      <q-banner v-if="blocked" class="bg-negative-soft q-mb-md" rounded role="alert" data-testid="restore-blocked">
        <template #avatar><q-icon name="block" color="negative" /></template>
        <div style="overflow-wrap: anywhere">{{ t('dynamic.deletedRecords.blocked', { title: blocked.title }) }}</div>
        <div style="overflow-wrap: anywhere">{{ blocked.message }}</div>
        <ul v-if="missingInfo" class="q-my-xs q-pl-md" data-testid="restore-missing">
          <li v-for="m in missingInfo.items" :key="`${m.recordId}-${m.fieldLabel}-${m.targetId}`" style="overflow-wrap: anywhere">
            {{ t('dynamic.deletedRecords.missing', { field: m.fieldLabel, title: m.targetTitle || t('dynamic.deletedRecords.untitled', { id: m.targetId }) }) }}<template v-if="!m.targetModuleKey">{{ t('dynamic.deletedRecords.missingUnknown') }}</template>
          </li>
          <li v-if="missingInfo.more > 0" data-testid="restore-missing-more">{{ t('dynamic.deletedRecords.moreMissing', { n: missingInfo.more }) }}</li>
          <li v-if="missingInfo.hidden > 0" data-testid="restore-missing-hidden">{{ t('dynamic.deletedRecords.hiddenMissing', { n: missingInfo.hidden }) }}</li>
        </ul>
        <template #action><q-btn flat :label="t('dynamic.deletedRecords.dismiss')" @click="blocked = undefined" /></template>
      </q-banner>

      <q-banner v-if="done" class="bg-info-soft q-mb-md" rounded role="status" data-testid="restore-done">
        <template #avatar><q-icon name="restore_from_trash" /></template>
        <div style="overflow-wrap: anywhere">{{ t('dynamic.deletedRecords.restored', { title: done.title }) }}</div>
        <template v-if="done.result.skippedRelinks.length || done.result.hiddenSkipped">
          <div>{{ t('dynamic.deletedRecords.skipped') }}</div>
          <ul class="q-my-xs q-pl-md">
            <li v-for="s in done.result.skippedRelinks" :key="`${s.recordId}-${s.fieldLabel}`" style="overflow-wrap: anywhere" data-testid="restore-skipped">
              <router-link :to="`/dynamic/${s.moduleKey}/${s.recordId}`">{{ s.title || t('dynamic.deletedRecords.untitled', { id: s.recordId }) }}</router-link>
              {{ t('dynamic.deletedRecords.skippedReason', { field: s.fieldLabel, reason: s.reason }) }}
            </li>
            <li v-if="done.result.hiddenSkipped" data-testid="restore-hidden">{{ t('dynamic.deletedRecords.hiddenSkipped', { n: done.result.hiddenSkipped }) }}</li>
          </ul>
        </template>
        <template #action>
          <q-btn flat :label="t('dynamic.deletedRecords.open')" :to="`/dynamic/${done.result.moduleKey}/${done.result.recordId}`" data-testid="restore-open" />
          <q-btn flat :label="t('dynamic.deletedRecords.dismiss')" @click="done = undefined" />
        </template>
      </q-banner>

      <div v-if="list.isError.value" class="text-negative" data-testid="deleted-error">{{ (list.error.value as ApiError | null)?.message ?? t('dynamic.loadFailed') }}</div>
      <q-table
        v-else flat bordered row-key="id" :rows="rows" :columns="columns" :loading="list.isFetching.value" :rows-per-page-options="[0]" hide-pagination
        :no-data-label="t('dynamic.deletedRecords.empty')" :grid="$q.screen.lt.sm" :table-row-class-fn="() => 'row-clickable'" data-testid="deleted-table"
        @row-click="(_e, row) => { previewId = row.id; }"
      >
        <template #no-data>
          <EmptyState v-if="list.isSuccess.value && !list.isPlaceholderData.value" :message="t('dynamic.deletedRecords.empty')" />
          <div v-else class="full-width text-muted">{{ t('designer.loading') }}</div>
        </template>
        <template #body-cell-title="cell">
          <q-td :props="cell" style="white-space: normal; overflow-wrap: anywhere">
            <a href="#" class="text-primary" :data-testid="`deleted-open-${cell.row.id}`" @click.prevent.stop="previewId = cell.row.id">{{ cell.value }}</a>
          </q-td>
        </template>
        <template #body-cell-actions="cell">
          <q-td :props="cell">
            <q-btn
              outline dense no-caps color="primary" icon="restore_from_trash" :label="t('dynamic.deletedRecords.restore')" :loading="restoringId === cell.row.id"
              :disable="restoring.isPending.value" :data-testid="`restore-${cell.row.id}`" @click.stop="restore(cell.row)"
            />
          </q-td>
        </template>
        <!-- 手機寬度改卡片，操作鈕放卡片下方 -->
        <template #item="{ row }">
          <div class="col-12 q-py-xs">
            <q-card flat bordered :data-testid="`deleted-card-${row.id}`">
              <q-card-section class="q-py-sm" style="overflow-wrap: anywhere">
                <a href="#" class="text-subtitle2 text-primary" @click.prevent="previewId = row.id">{{ titleOf(row) }}</a>
                <div v-if="alsoText(row)">{{ alsoText(row) }}</div>
                <div class="text-caption text-muted">{{ row.deletedBy }}・{{ formatTime(row.deletedUtc) }}</div>
                <div class="text-caption text-muted">{{ t('dynamic.deletedRecords.daysLeft') }}：{{ daysText(row) }}</div>
              </q-card-section>
              <q-separator />
              <q-card-actions align="right">
                <q-btn
                  flat no-caps color="primary" icon="restore_from_trash" :label="t('dynamic.deletedRecords.restore')" :loading="restoringId === row.id"
                  :disable="restoring.isPending.value" :data-testid="`restore-${row.id}`" @click="restore(row)"
                />
              </q-card-actions>
            </q-card>
          </div>
        </template>
      </q-table>
      <div v-if="pageCount > 1" class="flex flex-center q-pa-sm">
        <q-pagination v-model="page" :max="pageCount" :max-pages="6" direction-links data-testid="deleted-pagination" />
      </div>

      <q-dialog v-model="previewOpen" :maximized="$q.screen.lt.sm">
        <q-card class="column no-wrap" style="width: 960px; max-width: 95vw" data-testid="deleted-preview">
          <q-card-section class="row items-center no-wrap q-pb-sm" style="gap: 8px">
            <div class="col text-h6" style="min-width: 0; overflow-wrap: anywhere">
              {{ preview.data.value ? titleOf(preview.data.value.batch) : t('dynamic.deletedRecords.preview') }}
            </div>
            <q-btn v-close-popup flat round dense icon="close" :aria-label="t('dynamic.deletedRecords.dismiss')" />
          </q-card-section>
          <q-card-section class="col scroll">
            <div v-if="preview.isError.value" class="text-negative" data-testid="preview-error">{{ (preview.error.value as ApiError | null)?.message ?? t('dynamic.loadFailed') }}</div>
            <template v-else-if="preview.data.value && schema">
              <DynamicDetail :schema="schema" :record="preview.data.value.record" />
              <DetailTables v-if="schema.details?.length" class="q-mt-md" :details="schema.details" :rows="preview.data.value.record.details ?? {}" />
            </template>
            <div v-else class="text-muted">{{ t('designer.loading') }}</div>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn
              v-if="preview.data.value" color="primary" no-caps icon="restore_from_trash" :label="t('dynamic.deletedRecords.restore')"
              :loading="restoring.isPending.value" data-testid="preview-restore" @click="restore(preview.data.value.batch)"
            />
          </q-card-actions>
        </q-card>
      </q-dialog>
    </template>
  </q-page>
</template>
