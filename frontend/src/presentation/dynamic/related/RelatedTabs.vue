<script setup lang="ts">
import { type QTableColumn } from 'quasar';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRouter } from 'vue-router';
import { useRelatedPaged, useRelatedTabs } from 'src/application/dynamic/queries/relation-queries';
import { useModuleSchema } from 'src/application/dynamic/queries/schema-queries';
import { isCodeTitle } from 'src/domain/dynamic/code-title';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { listColumnFields } from 'src/domain/dynamic/list-columns';
import type { DynamicRecord, FieldType } from 'src/domain/dynamic/types';
import RecordCard from 'src/presentation/dynamic/components/RecordCard.vue';
import StatusChip from 'src/presentation/dynamic/components/StatusChip.vue';
import UrlValue from 'src/presentation/dynamic/components/UrlValue.vue';
import { cardColumnsOf, fieldColumn } from 'src/presentation/dynamic/list/field-column';
import { statusChipOf } from 'src/presentation/dynamic/status-chip';
import { formatLocalMinute } from 'src/presentation/format-minute';

const props = defineProps<{ recordId: number }>();
const { t, locale } = useI18n();
const router = useRouter();
const SIZE = 10;

const recordId = computed(() => props.recordId);
const tabsQuery = useRelatedTabs(recordId);
const tabs = computed(() => tabsQuery.data.value ?? []);
const selected = ref<number>();
const active = computed(() => tabs.value.find((x) => x.fieldId === selected.value) ?? tabs.value[0]);
const page = ref(1);
const size = ref(SIZE);
const activeId = computed(() => active.value?.fieldId);
const pagedQuery = useRelatedPaged(recordId, activeId, page, size);
const paged = computed(() => (pagedQuery.forbidden.value ? undefined : pagedQuery.data.value));
const items = computed(() => paged.value?.items ?? []);
const pageCount = computed(() => Math.max(1, Math.ceil((paged.value?.totalCount ?? 0) / SIZE)));

// 欄位取來源模組的表單結構（後端只回讀者看得到的欄位）；取不到時只剩標題與修改時間
const schemaQuery = useModuleSchema(computed(() => active.value?.moduleKey ?? ''), computed(() => !!active.value));
// 重抓失敗時查詢仍留著上次的資料（權限可能已收回），不能拿來畫欄
const schema = computed(() => (schemaQuery.isError.value ? undefined : schemaQuery.data.value));
const fields = computed(() =>
  schema.value && active.value ? listColumnFields(schema.value, [schema.value.titleFieldKey, active.value.fieldKey]) : []);
const urlColumns = computed(() => new Set(fields.value.filter((f) => f.type === 'url').map((f) => f.key)));
const codeTitle = computed(() => !!schema.value && isCodeTitle(schema.value));
/** 可能出現很長、沒有空白字串的欄：允許任意處換行，表格才不會被撐寬；數字與時間不拆。 */
const LONG_TEXT = new Set<FieldType>(['text', 'textarea', 'email', 'url']);
const wrapColumns = computed(() => new Set(['title', ...fields.value.filter((f) => LONG_TEXT.has(f.type)).map((f) => f.key)]));

const titleOf = (r: DynamicRecord) => r.title || `#${r.id}`;
const columns = computed<QTableColumn<DynamicRecord>[]>(() => {
  const s = schema.value;
  const title = s?.blocks.flatMap((b) => b.fields).find((f) => f.key === s.titleFieldKey);
  return [
    {
      name: 'title', label: title && !s?.hasTitleTemplate ? resolveI18n(title.label, locale.value) : t('dynamic.titleColumn'),
      align: 'left', field: titleOf, classes: codeTitle.value ? 'code' : undefined,
    },
    ...fields.value.map((f) => ({ ...fieldColumn(f, t, locale.value), sortable: false })),
    {
      name: 'modifiedTime', label: t('dynamic.modifiedTime'), align: 'left',
      field: (r) => formatLocalMinute(r.modifiedTime),
    },
  ];
});
const statusChip = (r: DynamicRecord) => statusChipOf(schema.value, r.values, locale.value);

function select(id: number) {
  selected.value = id;
  page.value = 1;
}
const recordPath = (r: DynamicRecord) => `/dynamic/${r.moduleKey}/${r.id}`;
const openRecord = (r: DynamicRecord) => router.push(recordPath(r));
const tabLabel = (x: { moduleName: Record<string, string | undefined>; fieldLabel: Record<string, string | undefined> }) =>
  `${resolveI18n(x.moduleName, locale.value)} · ${resolveI18n(x.fieldLabel, locale.value)}`;
</script>

<template>
  <q-card v-if="tabs.length > 0 && active" flat bordered class="q-mt-md" data-testid="related-tabs">
    <!-- 分頁多時左右滑動（#175）：兩側箭頭手機也顯示，看得出還有分頁 -->
    <q-tabs :model-value="active.fieldId" align="left" dense outside-arrows mobile-arrows @update:model-value="select">
      <q-tab v-for="x in tabs" :key="x.fieldId" :name="x.fieldId" :label="tabLabel(x)" :data-testid="`related-tab-${x.fieldId}`" />
    </q-tabs>
    <q-separator />
    <div v-if="active.canAdd" class="q-pa-sm">
      <q-btn color="primary" dense icon="add" :label="t('dynamic.related.add')" data-testid="related-add"
        :to="`/dynamic/${active.moduleKey}/new?prefill=${active.fieldKey}:${recordId}`" />
    </div>
    <!-- 欄多時在格內換行，不在表格裡左右捲 -->
    <q-table
      flat dense wrap-cells hide-pagination row-key="id" :no-data-label="pagedQuery.forbidden.value ? t('dynamic.loadFailed') : t('dynamic.related.empty')"
      :rows="items" :columns="columns" :grid="$q.screen.lt.sm" :pagination="{ rowsPerPage: 0 }"
      :loading="pagedQuery.isFetching.value || schemaQuery.isLoading.value"
    >
      <template #body="cell">
        <q-tr :props="cell" class="row-clickable cursor-pointer" tabindex="0" data-testid="related-row"
          @click="openRecord(cell.row)" @keydown.enter.self.prevent="openRecord(cell.row)">
          <q-td v-for="c in cell.cols" :key="c.name" :props="cell" :style="wrapColumns.has(c.name) ? 'overflow-wrap: anywhere' : undefined">
            <template v-if="c.name === schema?.workflow?.statusFieldKey">
              <StatusChip v-if="statusChip(cell.row)" v-bind="statusChip(cell.row)!" />
            </template>
            <!-- 標題是真正的連結，可中鍵或 Ctrl 點開新分頁；stop：不再觸發整列的開啟 -->
            <router-link v-else-if="c.name === 'title'" :to="recordPath(cell.row)" @click.stop>{{ c.value }}</router-link>
            <UrlValue v-else-if="urlColumns.has(c.name)" :value="c.value" />
            <template v-else>{{ c.value }}</template>
          </q-td>
        </q-tr>
      </template>
      <template #item="{ row, cols }">
        <div class="col-12 q-px-sm q-py-xs" :data-testid="`related-card-${row.id}`">
          <RecordCard
            :title="titleOf(row)" :code-title="codeTitle" :status="statusChip(row)" :columns="cardColumnsOf(cols, schema)" :url-columns="urlColumns"
            testid="related-row" header-testid="related-card-header" fields-testid="related-card-fields" @open="openRecord(row)"
          />
        </div>
      </template>
    </q-table>
    <div v-if="pageCount > 1" class="flex flex-center q-pa-sm">
      <q-pagination v-model="page" :max="pageCount" direction-links data-testid="related-pagination" />
    </div>
  </q-card>
</template>
