<script setup lang="ts" generic="T">
import { useQuasar } from 'quasar';
import { computed, onMounted, ref, useId, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { layoutFor, TOGGLE_WIDTH } from './table-layout';

// POC thin wrapper; replaced by the framework component of the same name when merged.
const props = defineProps<{
  /**
   * align: 'right' 只作用在表格模式（數字欄），手機卡片不改對齊。
   * minWidth（px）、secondary 只在電腦寬度作用：放不下時先把 secondary 的欄收到列下方，再不行就改卡片（#278）。
   */
  columns: { name: string; label: string; align?: 'right'; minWidth?: number; secondary?: boolean }[]; rows: T[]; rowKey: (row: T) => string; readonly?: boolean;
  /** 手機卡片用：有錯誤的列一律展開，錯誤才不會藏在收合的卡片裡。 */
  hasError?: (row: T) => boolean;
  /** 手機卡片用：這一列不顯示的欄位，連欄名一起略過（表格模式照舊留空格）。 */
  isCellHidden?: (row: T, name: string) => boolean;
  /** 放在比螢幕窄的容器（例如對話框）裡時傳容器寬度（px）：改以它套同一組門檻，不看螢幕寬度。 */
  containerWidth?: number;
  /** 收起唯讀欄時用：這一格有沒有錯誤；收起的欄有錯誤，該列一律展開。 */
  hasCellError?: (row: T, name: string) => boolean;
  /** 操作欄大約的寬度（px），選版面時算進去。 */
  actionsWidth?: number;
  /** 唯讀明細用：平板與手機也把 secondary 的欄收進展開區（平板用收起的表格，手機卡片只列其餘的欄）。 */
  collapseSecondary?: boolean;
}>();
const emit = defineEmits<{ add: [] }>();
defineSlots<Record<`cell-${string}`, (p: {
  row: T; index: number;
  /** 卡片與展開區上欄名元素的 id，給輸入元件的 aria-labelledby；表格的格子沒有。 */
  labelId?: string;
}) => unknown> & {
  'row-actions'?: (p: { row: T; index: number }) => unknown;
  /** 手機寬度可編輯時，收合卡片上的值摘要。 */
  summary?: (p: { row: T; index: number }) => unknown;
}>();
const { t } = useI18n();
const $q = useQuasar();
/** 平板寬度放得下的欄數上限（版面技術限制）：超過就跟手機一樣改卡片，表格才不會橫捲。 */
const TABLET_MAX_COLUMNS = 8;
/** 容器變寬不到這個量（px）時不換版面：捲軸出現又消失時才不會來回切換；捲軸寬度在瀏覽器縮到 50% 時約 34px。 */
const GROW_STEP = 40;
const root = ref<HTMLElement | null>(null);
const width = ref(0);
function measure(w: number) {
  if (w && (w < width.value || w >= width.value + GROW_STEP)) width.value = w;
}
onMounted(() => measure(root.value!.offsetWidth));
const desktop = computed(() => !(props.containerWidth ? props.containerWidth < $q.screen.sizes.md : $q.screen.lt.md));
/** 有主要欄也有收起的欄才收。 */
const collapsing = computed(() => !!props.collapseSecondary && props.columns.some((c) => c.secondary) && props.columns.some((c) => !c.secondary));
const layout = computed(() => {
  if (desktop.value) return layoutFor(props.columns, width.value, props.actionsWidth ?? 0);
  const w = props.containerWidth;
  const phone = w ? w < $q.screen.sizes.sm : $q.screen.lt.sm;
  if (!phone && collapsing.value) return 'compact';
  return phone || props.columns.length > TABLET_MAX_COLUMNS ? 'cards' : 'table';
});
const compact = computed(() => layout.value === 'compact');
const tableColumns = computed(() => (compact.value ? props.columns.filter((c) => !c.secondary) : props.columns));
const collapsedCards = computed(() => layout.value === 'cards' && collapsing.value);
const cardColumns = computed(() => (collapsedCards.value ? props.columns.filter((c) => !c.secondary) : props.columns));
const collapsedColumns = computed(() => (compact.value || collapsedCards.value ? props.columns.filter((c) => c.secondary) : []));
/** 這一列展開區實際看得到的欄：規則隱藏的略過。 */
const detailColumns = (row: T) => collapsedColumns.value.filter((c) => !props.isCellHidden?.(row, c.name));
const collapsedLabels = (row: T) => detailColumns(row).map((c) => c.label).join(' · ');
/** 只讀又指定欄寬的表格：數字不從中間斷行，其他文字放不下就換行，才不會把表格撐出畫面。 */
const cellStyle = (c: (typeof props.columns)[number]) => (props.readonly && desktop.value && c.minWidth
  ? (c.align === 'right' ? { whiteSpace: 'nowrap' as const } : { overflowWrap: 'anywhere' as const }) : undefined);
const uid = useId();
const labelId = (row: T, name: string) => `${uid}-${props.rowKey(row)}-${name}`;

/** 手機卡片展開中的列（rowKey）。 */
const opened = ref(new Set<string>());
const isOpen = (row: T) => props.readonly || !!props.hasError?.(row) || opened.value.has(props.rowKey(row));
function toggle(row: T) {
  if (props.hasError?.(row)) return;
  const key = props.rowKey(row);
  if (!opened.value.delete(key)) opened.value.add(key);
}
// 有過錯誤的列記成展開：錯誤隨編輯消失時卡片不會在輸入中途收起來
watch(
  () => props.rows.filter((r) => props.hasError?.(r)).map(props.rowKey),
  (keys) => keys.forEach((k) => opened.value.add(k)),
  { immediate: true },
);

/** 收起唯讀欄時，展開中的列（rowKey）；和卡片分開記，新增的列不自動展開。 */
const detailOpened = ref(new Set<string>());
const collapsedError = (row: T) => detailColumns(row).some((c) => props.hasCellError?.(row, c.name));
const isDetailOpen = (row: T) => collapsedError(row) || detailOpened.value.has(props.rowKey(row));
function toggleDetail(row: T) {
  if (collapsedError(row)) return;
  const key = props.rowKey(row);
  if (!detailOpened.value.delete(key)) detailOpened.value.add(key);
}
watch(
  () => props.rows.filter(collapsedError).map(props.rowKey),
  (keys) => keys.forEach((k) => detailOpened.value.add(k)),
  { immediate: true },
);
// 只有按「新增一列」帶進來的列自動展開；重新載入的列維持收合
let adding = false;
function add() {
  adding = true;
  emit('add');
}
watch(() => props.rows.map(props.rowKey), (keys, before) => {
  if (!adding) return;
  adding = false;
  keys.filter((k) => !before.includes(k)).forEach((k) => opened.value.add(k));
});
</script>

<template>
  <div ref="root">
    <q-resize-observer @resize="(s) => measure(s.width)" />
    <template v-if="layout === 'cards'">
      <q-card v-for="(row, index) in rows" :key="rowKey(row)" flat bordered class="q-mb-sm" data-testid="row-card">
        <div
          v-if="!readonly" class="row items-center no-wrap q-pa-sm cursor-pointer card-clickable" role="button" tabindex="0"
          :aria-expanded="isOpen(row)" style="min-height: 44px" data-testid="row-card-toggle" @click="toggle(row)"
          @keydown.enter.self.prevent="toggle(row)" @keydown.space.self.prevent="toggle(row)"
        >
          <div class="text-muted q-mr-sm">#{{ index + 1 }}</div>
          <div class="col" style="overflow-wrap: anywhere" data-testid="row-card-summary">
            <slot v-if="!isOpen(row)" name="summary" :row="row" :index="index" />
          </div>
          <q-icon :name="isOpen(row) ? 'expand_less' : 'expand_more'" size="sm" aria-hidden="true" />
        </div>
        <!-- v-show：收合時保留編輯元件的狀態（例如參照欄位剛挑到的標題） -->
        <div v-show="isOpen(row)" class="q-pa-sm" data-testid="row-card-body">
          <div class="row q-col-gutter-x-md">
            <template v-for="c in cardColumns" :key="c.name">
              <div v-if="!isCellHidden?.(row, c.name)" class="col-12 col-sm-6 q-mb-sm" role="group" :aria-label="c.label">
                <div :id="labelId(row, c.name)" class="text-caption text-muted" data-cell-label>{{ c.label }}</div>
                <div style="overflow-wrap: anywhere"><slot :name="`cell-${c.name}`" :row="row" :index="index" :label-id="labelId(row, c.name)" /></div>
              </div>
            </template>
          </div>
          <template v-if="collapsedCards && detailColumns(row).length">
            <div v-show="isDetailOpen(row)" :id="`${uid}-${rowKey(row)}-detail`" class="row q-col-gutter-x-md" data-testid="row-detail">
              <div v-for="c in detailColumns(row)" :key="c.name" class="col-6 q-mb-sm" role="group" :aria-label="c.label">
                <div :id="labelId(row, c.name)" class="text-caption text-muted" data-cell-label>{{ c.label }}</div>
                <div style="overflow-wrap: anywhere"><slot :name="`cell-${c.name}`" :row="row" :index="index" :label-id="labelId(row, c.name)" /></div>
              </div>
            </div>
            <q-btn
              flat no-caps class="full-width" :label="t(isDetailOpen(row) ? 'dynamic.details.less' : 'dynamic.details.more')" :icon-right="isDetailOpen(row) ? 'expand_less' : 'expand_more'"
              :aria-expanded="isDetailOpen(row)" :aria-controls="`${uid}-${rowKey(row)}-detail`" data-testid="row-detail-toggle" @click="toggleDetail(row)"
            />
          </template>
          <div v-if="$slots['row-actions']"><slot name="row-actions" :row="row" :index="index" /></div>
        </div>
      </q-card>
      <div v-if="!rows.length" class="text-muted q-pa-sm">{{ t('dynamic.noData') }}</div>
    </template>
    <q-markup-table v-else flat bordered dense separator="cell" wrap-cells>
      <thead>
        <tr>
          <th v-if="compact" :style="{ width: `${TOGGLE_WIDTH}px` }" />
          <th
            v-for="c in tableColumns" :key="c.name" :class="c.align === 'right' ? 'text-right' : 'text-left'"
            :style="desktop && c.minWidth ? { minWidth: `${c.minWidth}px`, overflowWrap: 'anywhere' } : undefined"
          >{{ c.label }}</th>
          <th v-if="$slots['row-actions']" />
        </tr>
      </thead>
      <tbody>
        <template v-for="(row, index) in rows" :key="rowKey(row)">
          <tr>
            <td v-if="compact">
              <q-btn
                flat dense no-caps size="sm" :label="`#${index + 1}`" :icon-right="isDetailOpen(row) ? 'expand_less' : 'expand_more'"
                :aria-label="`#${index + 1} ${collapsedLabels(row)}`" :title="collapsedLabels(row)" :aria-disabled="collapsedError(row) || undefined" :aria-expanded="isDetailOpen(row)"
                :aria-controls="`${uid}-${rowKey(row)}-detail`" data-testid="row-detail-toggle" @click="toggleDetail(row)"
              />
            </td>
            <td v-for="c in tableColumns" :key="c.name" :class="{ 'text-right': c.align === 'right' }" :style="cellStyle(c)"><slot :name="`cell-${c.name}`" :row="row" :index="index" /></td>
            <td v-if="$slots['row-actions']"><slot name="row-actions" :row="row" :index="index" /></td>
          </tr>
          <!-- v-show：收合時保留編輯元件的狀態，同卡片 -->
          <tr v-if="compact" v-show="isDetailOpen(row)" :id="`${uid}-${rowKey(row)}-detail`" data-testid="row-detail">
            <td :colspan="tableColumns.length + 2">
              <div class="row q-col-gutter-x-md">
                <div v-for="c in detailColumns(row)" :key="c.name" class="col-3 col-lg-2 q-mb-sm" role="group" :aria-label="c.label">
                  <div :id="labelId(row, c.name)" class="text-caption text-muted" data-cell-label>{{ c.label }}</div>
                  <div style="overflow-wrap: anywhere"><slot :name="`cell-${c.name}`" :row="row" :index="index" :label-id="labelId(row, c.name)" /></div>
                </div>
              </div>
            </td>
          </tr>
        </template>
        <tr v-if="!rows.length">
          <td :colspan="tableColumns.length + (compact ? 2 : 1)" class="text-muted">{{ t('dynamic.noData') }}</td>
        </tr>
      </tbody>
    </q-markup-table>
    <q-btn v-if="!readonly" flat dense color="primary" icon="add" :label="t('dynamic.details.addRow')" data-testid="add-row" class="q-mt-xs" @click="add" />
  </div>
</template>

<style scoped>
/* 下拉的輸入框有固有寬度，會把欄撐到兩百多 px；表格裡讓它跟著欄寬縮 */
td :deep(.q-select input.q-field__input) { width: 0; min-width: 0 !important; }
</style>
