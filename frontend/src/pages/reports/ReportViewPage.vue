<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useCopyReport, useDeleteReport, useReport, useRunReport, useSourceCatalog } from 'src/application/dynamic/queries/reports-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope, useSentFrom } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { NO_RUN_FILTER, type ReportFilter, type ReportRunFilter, type StatementDrill } from 'src/domain/dynamic/report-types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { saveBlob } from 'src/services/file/save-blob';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useSameSession } from 'src/stores/session-notices';
import TaskDialog from 'src/presentation/dynamic/tasks/TaskDialog.vue';
import DrillDialog from 'src/presentation/reports/DrillDialog.vue';
import ReportFilterBar from 'src/presentation/reports/ReportFilterBar.vue';
import ReportResultView from 'src/presentation/reports/ReportResultView.vue';
import { findEntry, listFields, valueText } from 'src/presentation/reports/report-catalog';
import ShareDialog from 'src/presentation/reports/ShareDialog.vue';

const { t, locale } = useI18n();
const route = useRoute();
const router = useRouter();
const id = computed(() => Number(route.params.id));
const report = useReport(id);
// 暫時篩選（期間、部門）只存頁面狀態，不進網址、不存檔；換報表就重置（看板設計 §8.2）
const runFilter = ref<ReportRunFilter>({ ...NO_RUN_FILTER });
watch(id, () => { runFilter.value = { ...NO_RUN_FILTER }; });
const run = useRunReport(id, locale, runFilter);
const forbidden = computed(() => isForbidden(report.error.value));
const notFound = computed(() => (report.error.value as ApiError | null)?.status === 404);
const detail = computed(() => report.data.value);
const me = useMe();
// 系統管理員可刪所有共用報表（spec §7）；編輯與分享仍限擁有者；內建報表誰都不能刪（看板設計 §8.3）
const canDelete = computed(() => !!detail.value && !detail.value.builtIn && (detail.value.isOwner || !!me.data.value?.isSystemAdmin));
const ownerName = computed(() => (detail.value?.builtIn ? t('reports.builtIn.owner') : detail.value?.ownerName ?? ''));

// 條件：被遮蔽的只知道有條件，看不到內容
const filters = computed<ReportFilter[]>(() => [
  ...(detail.value?.definition.filters ?? []),
  ...(detail.value?.definition.measures.flatMap((m) => (m.condition ? [m.condition] : [])) ?? []),
]);
const opText = (op: string) => t(`dynamic.op.${op}`, op);
// 欄位名稱與選項標籤取自欄位目錄；目錄沒有的欄位（被刪、不可讀）退回 #id
const catalog = useSourceCatalog(computed(() => detail.value?.definition.dataset), computed(() => detail.value?.definition.mainModuleKey), locale);
// 部門篩選只有任務資料來源有；期間篩選要報表有主要日期欄位才作用
const isTaskSource = computed(() => !!detail.value?.definition.dataset && detail.value.definition.dataset !== 'module');
const rangeAvailable = computed(() => !!detail.value?.definition.primaryDateField);
const entries = computed(() => (catalog.data.value ? listFields(catalog.data.value, detail.value?.definition.child, t('reports.titleField')) : []));
const boolText = computed(() => ({ yes: t('reports.designer.yes'), no: t('reports.designer.no') }));
const filterText = (f: ReportFilter) => {
  const e = findEntry(entries.value, f.field);
  return `${e ? e.label : t('reports.fieldNo', { id: f.field.fieldId })} ${opText(f.op)} ${valueText(f.value, e?.field, t('reports.inactiveMark'), boolText.value)}`.trim();
};

const drillKeys = ref<string[] | null>(null);
// 列結構報表點格子下鑽：沒有分組鍵，用 statement 指出哪一列哪一欄（drillKeys 給空陣列只是開啟對話框）
const drillStatement = ref<StatementDrill | null>(null);
function drillCell(d: StatementDrill) { drillStatement.value = d; drillKeys.value = []; }
function closeDrill() { drillKeys.value = null; drillStatement.value = null; }
// 點明細列（任務資料來源）在原頁開任務詳細；下鑽清單留在底下，關掉就回到它。任務改過數字會變，關閉時重算
const openTaskId = ref<number | null>(null);
const qc = useQueryClient();
function setOpenTask(v: number | null) {
  openTaskId.value = v;
  if (v === null) void Promise.all([qc.invalidateQueries({ queryKey: ['report-run'] }), qc.invalidateQueries({ queryKey: ['report-drill'] })]);
}
const shareOpen = ref(false);

const sameSession = useSameSession();
const late = useLateNotify(() => [['report', id.value]]);
const exporting = ref(false);
const exportError = ref('');
async function exportXlsx() {
  const here = dialogs.mark();
  const notifyLate = late();
  exporting.value = true;
  exportError.value = '';
  try {
    const { blob, fileName } = await dynamicApi.exportReport(id.value, locale.value, runFilter.value);
    if (sameSession()) saveBlob(blob, fileName); // 上一次登入取得的檔案不下載（#628）；同一次登入內離開頁面照樣下載
  } catch (e) {
    const message = isForbidden(e) ? t('reports.exportForbidden') : t('reports.exportFailed');
    if (here()) exportError.value = message;
    else notifyLate({ type: 'negative', message });
  } finally {
    exporting.value = false;
  }
}

const reportName = computed(() => resolveI18n(detail.value?.name, locale.value));
// 另存：400 是報表用到觀看者看不到的欄位，不是一般錯誤
const copy = useCopyReport();
const copyError = ref('');
async function saveAsCopy() {
  copyError.value = '';
  const here = dialogs.mark();
  const notifyLate = late();
  const name = reportName.value;
  try {
    const d = await copy.mutateAsync(id.value);
    if (here()) void router.push(`/reports/${d.id}`);
    else notifyLate({ type: 'positive', message: t('reports.copiedAfterLeaving', { name }) });
  } catch (e) {
    const message = [400, 403].includes((e as ApiError).status) ? t('reports.copyUnseeable') : t('reports.saveFailed');
    if (here()) copyError.value = message;
    else notifyLate({ type: 'negative', message: `${name}${t('tasks.colon')}${message}` });
  }
}

// 這一次進入這張報表：刪除成功後的導頁只看它。自己刪掉的那一張會先讀到 404，那不算離開
const entered = useSentFrom(() => id.value);
const confirmDelete = ref(false);
const remove = useDeleteReport();
const deleteError = ref('');
async function doDelete() {
  deleteError.value = '';
  const here = dialogs.mark();
  const still = entered();
  const notifyLate = late({ deletes: true });
  const name = reportName.value;
  try {
    await remove.mutateAsync(id.value);
    if (still()) {
      confirmDelete.value = false;
      void router.push('/reports');
    } else notifyLate({ type: 'positive', message: t('reports.deletedAfterLeaving', { name }) });
  } catch {
    if (here()) deleteError.value = t('reports.saveFailed');
    else notifyLate({ type: 'negative', message: `${name}${t('tasks.colon')}${t('reports.saveFailed')}` });
  }
}

const dialogs = useDialogScope({ denied: () => report.losses.value, target: () => id.value }, () => {
  shareOpen.value = false;
  confirmDelete.value = false;
  deleteError.value = '';
  copyError.value = '';
  exportError.value = '';
  closeDrill();
  openTaskId.value = null;
});
// 結果被拒就看不到下鑽的來源了；報表本身還讀得到，其他框不動
useDialogScope({ denied: () => isForbidden(run.error.value) }, closeDrill);
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="notFound" data-testid="report-not-found">{{ t('reports.notFound') }}</div>
    <div v-else-if="report.isError.value" class="text-negative" data-testid="report-error">{{ t('reports.loadFailed') }}</div>
    <template v-else-if="detail">
      <div class="row items-center q-mb-md q-gutter-x-sm">
        <q-btn flat dense icon="arrow_back" to="/reports" :aria-label="t('reports.back')" />
        <div class="text-h6" data-testid="report-name">{{ resolveI18n(detail.name, locale) }}</div>
        <span v-if="!detail.isOwner" class="text-caption text-muted" data-testid="report-owner">{{ t('reports.ownedBy', { name: ownerName }) }}</span>
        <q-space />
        <q-btn v-if="detail.isOwner" outline dense no-caps :label="t('reports.edit')" :to="`/reports/${detail.id}/edit`" data-testid="report-edit" />
        <q-btn v-if="detail.isOwner" outline dense no-caps :label="t('reports.share')" data-testid="report-share" @click="shareOpen = true" />
        <q-btn
          v-if="!detail.isOwner" outline dense no-caps :label="t('reports.saveAsCopy')" :loading="copy.isPending.value"
          data-testid="report-copy" @click="saveAsCopy"
        />
        <span>
          <q-btn
            outline dense no-caps icon="download" :label="t('reports.exportExcel')" :loading="exporting"
            :disable="!detail.canExport" data-testid="report-export" @click="exportXlsx"
          />
          <q-tooltip v-if="!detail.canExport">{{ t('reports.exportNoPermission') }}</q-tooltip>
        </span>
        <q-btn v-if="canDelete" outline dense no-caps color="negative" :label="t('reports.delete')" data-testid="report-delete" @click="confirmDelete = true" />
      </div>
      <div v-if="detail.builtIn && detail.description" class="text-body2 text-muted q-mb-sm" data-testid="report-description">
        {{ resolveI18n(detail.description, locale) }}
      </div>
      <div v-if="detail.builtIn" class="text-caption text-muted q-mb-sm" data-testid="builtin-readonly-hint">{{ t('reports.builtIn.readonlyHint') }}</div>
      <div v-if="copyError" class="text-negative q-mb-sm" data-testid="copy-error">{{ copyError }}</div>
      <div v-if="exportError" class="text-negative q-mb-sm" data-testid="export-error">{{ exportError }}</div>

      <q-expansion-item v-if="filters.length" dense :label="t('reports.conditions', { n: filters.length })" class="q-mb-md" data-testid="report-conditions">
        <ul class="q-my-sm">
          <li v-for="(f, i) in filters" :key="i" :data-testid="f.hidden ? 'condition-hidden' : 'condition'">
            {{ f.hidden ? t('reports.hiddenCondition') : filterText(f) }}
          </li>
        </ul>
      </q-expansion-item>

      <ReportFilterBar v-model="runFilter" :show-department="isTaskSource" :range-available="rangeAvailable" />

      <q-inner-loading :showing="run.isFetching.value" />
      <div v-if="run.isError.value" class="text-negative" data-testid="run-error">
        {{ t('reports.loadFailed') }}
        <q-btn flat dense color="primary" :label="t('reports.retry')" data-testid="run-retry" @click="run.refetch()" />
      </div>
      <ReportResultView
        v-else-if="run.data.value" drillable openable-tasks :result="run.data.value" :viz="detail.definition.viz" @drill="drillKeys = $event; drillStatement = null"
        @drill-cell="drillCell" @open-task="setOpenTask"
      />

      <DrillDialog
        :report-id="detail.id" :group-keys="drillKeys" :filter="runFilter" :statement="drillStatement" openable-tasks @close="closeDrill" @open-task="setOpenTask"
      />
      <TaskDialog :task-id="openTaskId" :unavailable-text="t('reports.drillTaskUnavailable')" @update:task-id="setOpenTask" />
      <ShareDialog :report-id="detail.id" :open="shareOpen" :group-ids="detail.sharedGroupIds" @close="shareOpen = false" />
      <q-dialog v-model="confirmDelete">
        <q-card style="width: 420px; max-width: 95vw">
          <q-card-section class="text-h6">{{ t('reports.deleteTitle', { name: resolveI18n(detail.name, locale) }) }}</q-card-section>
          <q-card-section v-if="deleteError" class="text-negative">{{ deleteError }}</q-card-section>
          <q-card-actions align="right">
            <q-btn flat :label="t('reports.cancel')" data-testid="delete-cancel" @click="confirmDelete = false" />
            <q-btn color="negative" :label="t('reports.delete')" :loading="remove.isPending.value" data-testid="delete-confirm" @click="doDelete" />
          </q-card-actions>
        </q-card>
      </q-dialog>
    </template>
  </q-page>
</template>
