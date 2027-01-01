<script setup lang="ts">
// POC uses a plain q-table; when merged into the main system, swap it for the framework's DataTable.
import { useQuasar, type QTableColumn } from 'quasar';
import { computed, nextTick, onBeforeUnmount, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { usePagedRecords, useSaveRecord, type RecordsState } from 'src/application/dynamic/queries/records-queries';
import { useRecordBoard, useRecordBoardPage } from 'src/application/dynamic/queries/record-board-queries';
import { useModuleSchema } from 'src/application/dynamic/queries/schema-queries';
import {
  pickDefaultView, useCreateView, useDeleteView, useUpdateView, useViews,
} from 'src/application/dynamic/queries/views-queries';
import { countConditions, pruneCondition, serializeFilter } from 'src/domain/dynamic/condition';
import type { ApprovalListFilter } from 'src/domain/dynamic/approval-types';
import { isCodeTitle } from 'src/domain/dynamic/code-title';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { listColumnFields } from 'src/domain/dynamic/list-columns';
import {
  appendPage, configSignature, defaultBoardConfig, dropTarget, groupableFields, landedIn, moveValue, needsForm,
  type RecordBoard, type RecordBoardCard, type RecordBoardConfig, type RecordBoardQuery, type ViewDisplay,
} from 'src/domain/dynamic/record-board';
import type { ConditionNode, DynamicRecord, I18nText, ListView, PagedResponse, ViewSort } from 'src/domain/dynamic/types';
import BoardMoveFormDialog from 'src/presentation/dynamic/board/BoardMoveFormDialog.vue';
import RecordBoardSettingsDialog from 'src/presentation/dynamic/board/RecordBoardSettingsDialog.vue';
import RecordBoardView from 'src/presentation/dynamic/board/RecordBoardView.vue';
import { columnLabel, dropReasonText } from 'src/presentation/dynamic/board/board-text';
import { isNumericField } from 'src/presentation/dynamic/numeric-field';
import { expiryChipOf, statusChipOf } from 'src/presentation/dynamic/status-chip';
import RecordCard from 'src/presentation/dynamic/components/RecordCard.vue';
import StatusChip from 'src/presentation/dynamic/components/StatusChip.vue';
import UrlValue from 'src/presentation/dynamic/components/UrlValue.vue';
import ColumnChooser from 'src/presentation/dynamic/list/ColumnChooser.vue';
import ExportMenu from 'src/presentation/dynamic/list/ExportMenu.vue';
import { cardColumnsOf, cellClass, fieldColumn, modifierColumns } from 'src/presentation/dynamic/list/field-column';
import FilterPanel from 'src/presentation/dynamic/list/FilterPanel.vue';
import ImportDialog from 'src/presentation/dynamic/list/ImportDialog.vue';
import ListMoreMenu from 'src/presentation/dynamic/list/ListMoreMenu.vue';
import SortEditor from 'src/presentation/dynamic/list/SortEditor.vue';
import ToolbarPanel from 'src/presentation/dynamic/list/ToolbarPanel.vue';
import ViewMenu from 'src/presentation/dynamic/list/ViewMenu.vue';
import EmptyState from 'src/components/framework/EmptyState.vue';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { isStale } from 'src/presentation/dynamic/designer/api-error';
import { formatLocalMinute } from 'src/presentation/format-minute';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useSessionToast } from 'src/stores/session-notices';

const { t, locale } = useI18n();
const identity = useIdentityStore();
const $q = useQuasar();
const toast = useSessionToast();
const route = useRoute();
const router = useRouter();
const moduleKey = computed(() => String(route.params.moduleKey));
const size = 20;

const page = ref(1);
const filter = ref<ConditionNode>();
const sort = ref<ViewSort[]>([]);
const q = ref('');
/** System filter (approval design §13.4.1); not part of a saved view. Undefined = all. */
const approval = ref<ApprovalListFilter>();
/** 檢視選項「只看我負責的」：跟著檢視走，套用檢視時帶進清單查詢與匯出。 */
const mineOnly = ref(false);
/** null = the schema's ShowInList fields. */
const columnIds = ref<number[] | null>(null);
const currentViewId = ref<number | null>(null);
/** 清單或看板（階段 5 設計 §6）；看板的設定跟著檢視走，未存時是畫面上的臨時設定。 */
const display = ref<ViewDisplay>('list');
const boardConfig = ref<RecordBoardConfig>();
/** Module the current state was initialised for; the records query only runs when it matches the route. */
const initializedFor = ref<string | null>(null);
const initialized = computed(() => initializedFor.value === moduleKey.value);
/** Last successful page, shown while the query is in error (placeholderData only covers pending). */
const lastGood = ref<PagedResponse<DynamicRecord>>();

const schemaQuery = useModuleSchema(moduleKey);
const viewsQuery = useViews(moduleKey);
const schema = computed(() => schemaQuery.data.value);
const views = computed(() => viewsQuery.data.value ?? []);
const currentView = computed(() => views.value.find((v) => v.id === currentViewId.value));

const state = computed<RecordsState>(() => ({
  page: page.value, size, filter: pruneCondition(filter.value), sort: sort.value, q: q.value.trim() || undefined, approval: approval.value, mineOnly: mineOnly.value || undefined,
}));
/** 空清單的原因分兩種：有篩選、關鍵字或簽核切換時是「沒有符合」，否則是還沒有資料。 */
const filtered = computed(() => !!(state.value.filter || state.value.q || state.value.approval || state.value.mineOnly));
const exportQuery = computed(() => ({
  filter: serializeFilter(filter.value), sort: sort.value, q: q.value.trim() || undefined, approval: approval.value, mineOnly: mineOnly.value || undefined,
}));
const importing = ref(false);
// 擴充模組的記錄掛在既有實體上，後端不支援匯入（決策 6）
// 計畫的執行紀錄（s4p4）只由計畫寫入，也不能匯入
const canImport = computed(() => !!schema.value?.permissions.add && schema.value.kind !== 'extension' && !schema.value.plan);
/** 新增鈕：計畫的執行紀錄用計畫自己的執行鈕文字（新增就是執行）。 */
const newButton = computed(() => {
  const plan = schema.value?.plan;
  return plan ? { icon: 'play_arrow', label: resolveI18n(plan.action ?? undefined, locale.value) || t('plans.run') } : { icon: 'add', label: t('dynamic.new') };
});
/** 計畫的排程狀態（s4p4）：開、關、因內容變更被關掉。 */
const SCHEDULE_COLOR = { on: 'positive', off: 'muted', changed: 'warning' };
/** 有可分欄的欄位（參照，或開了篩選或排序的單選、使用者欄）才給切換看板。 */
const canBoard = computed(() => !!schema.value && groupableFields(schema.value).length > 0);
const isBoard = computed(() => display.value === 'board' && canBoard.value && !!boardConfig.value);
const recordsQuery = usePagedRecords(moduleKey, state, computed(() => initialized.value && !isBoard.value));
// 沒改過的已存看板檢視直接用 viewId（後端讀檢視自己的設定，含只看我負責的）；改過就送目前的設定
const boardBody = computed<RecordBoardQuery | undefined>(() => {
  if (!initialized.value || !isBoard.value) return undefined;
  const v = currentView.value;
  const qText = q.value.trim() || undefined;
  // 簽核切換不屬於檢視，兩種來源都帶（#503）
  if (v && v.display === 'board' && !modified.value) return { viewId: v.id, q: qText, approval: approval.value };
  return { config: boardConfig.value!, filter: pruneCondition(filter.value) ?? null, sort: sort.value, q: qText, mineOnly: mineOnly.value || undefined, approval: approval.value };
});
const boardQuery = useRecordBoard(moduleKey, boardBody);

const allFields = computed(() => schema.value?.blocks.flatMap((b) => b.fields) ?? []);
const defaultColumns = computed(() =>
  schema.value ? listColumnFields(schema.value, [schema.value.titleFieldKey]).map((f) => f.id) : []);
const effectiveColumns = computed(() => {
  const ids = (columnIds.value ?? []).filter((id) => allFields.value.some((f) => f.id === id && f.key !== schema.value?.titleFieldKey));
  return ids.length ? columnIds.value! : defaultColumns.value;
});

function applyView(v?: ListView) {
  currentViewId.value = v?.id ?? null;
  filter.value = v?.filter;
  sort.value = v?.sort ?? [];
  columnIds.value = v && v.display !== 'board' ? v.columns : null;
  display.value = v?.display ?? 'list';
  boardConfig.value = v?.config ?? undefined;
  mineOnly.value = !!v?.mineOnly;
  page.value = 1;
}
function setDisplay(v: ViewDisplay) {
  if (v === 'board' && !boardConfig.value && schema.value) boardConfig.value = defaultBoardConfig(schema.value);
  display.value = v;
  page.value = 1;
}
const displayOptions = computed(() => (['list', 'board'] as const).map((value) => ({
  value, icon: value === 'list' ? 'view_list' : 'view_kanban', label: t(`recordBoard.display.${value}`),
})));
function resetAll() {
  applyView();
  q.value = '';
  approval.value = undefined;
  initializedFor.value = null;
  lastGood.value = undefined;
}
watch(moduleKey, resetAll);
// Only initialise from data fetched after mount: cached views/schema may predate a designer change (stripped filters).
const fresh = computed(() => viewsQuery.isFetchedAfterMount.value && !viewsQuery.isFetching.value && !schemaQuery.isFetching.value);
watch([schema, fresh, moduleKey], () => {
  if (initialized.value || schema.value?.key !== moduleKey.value || !fresh.value) return;
  applyView(pickDefaultView(views.value));
  initializedFor.value = moduleKey.value;
}, { immediate: true });

const signature = (d: ViewDisplay, f: ConditionNode | undefined, s: ViewSort[], c: number[], cfg: RecordBoardConfig | null | undefined, mine: boolean) =>
  JSON.stringify([d, pruneCondition(f) ?? null, s, d === 'board' ? [] : c, d === 'board' ? configSignature(cfg) : '', mine]);
const shownDisplay = computed<ViewDisplay>(() => (isBoard.value ? 'board' : 'list'));
const modified = computed(() => {
  const v = currentView.value;
  return !!v && signature(shownDisplay.value, filter.value, sort.value, effectiveColumns.value, boardConfig.value, mineOnly.value)
    !== signature(v.display ?? 'list', v.filter, v.sort, v.columns, v.config, !!v.mineOnly);
});

watch(() => recordsQuery.data.value, (d) => {
  if (d && !recordsQuery.isPlaceholderData.value) lastGood.value = d;
});
const pageData = computed(() => recordsQuery.data.value ?? lastGood.value);

const notFound = computed(() => (schemaQuery.error.value as ApiError | null)?.status === 404);
const recordsError = computed(() => (isBoard.value ? boardQuery.error.value : recordsQuery.error.value) as ApiError | null);
const forbidden = computed(() => schemaQuery.forbidden.value || (isBoard.value ? boardQuery : recordsQuery).forbidden.value);
const failed = computed(() => !notFound.value && !forbidden.value
  && (!!schemaQuery.error.value || (!!recordsError.value && recordsError.value.status !== 400)));

function notifyApiError(e: unknown) {
  const err = e as ApiError | null;
  if (err?.status !== 400) return;
  const message = Object.values(err.errors ?? {}).flat().find((m) => !!m);
  if (message) toast({ type: 'negative', message });
}
watch(recordsError, notifyApiError);
/** View writes: 403 = shared views need designer Edit (or reference fields the editor cannot see). */
function notifyViewError(e: unknown) {
  if (isForbidden(e)) toast({ type: 'negative', message: t('dynamic.forbidden') });
  else notifyApiError(e);
}

const codeTitle = computed(() => !!schema.value && isCodeTitle(schema.value));

const columns = computed<QTableColumn<DynamicRecord>[]>(() => {
  const s = schema.value;
  if (!s) return [];
  const title = s.titleFieldKey ? allFields.value.find((f) => f.key === s.titleFieldKey) : undefined;
  const listed = effectiveColumns.value
    .map((id) => allFields.value.find((f) => f.id === id))
    .filter((f): f is NonNullable<typeof f> => !!f && f.key !== s.titleFieldKey);
  return [
    ...(s.kind === 'extension' ? [{
      name: 'title', label: t('designer.extension.hostEntity'), align: 'left' as const, sortable: false,
      field: (r: DynamicRecord) => r.title,
    }] : []),
    ...(s.titleFieldKey ? [{
      name: title?.key ?? 'title', label: s.hasTitleTemplate ? t('dynamic.titleColumn') : resolveI18n(title?.label, locale.value),
      align: title && isNumericField(title) ? 'right' as const : 'left' as const, sortable: title?.config.isSortable,
      field: (r: DynamicRecord) => r.title, classes: codeTitle.value ? 'code' : title && cellClass(title.type) === 'cell-code' ? 'cell-code' : undefined,
    }] : []),
    ...listed.map((f) => fieldColumn(f, t, locale.value)),
    ...modifierColumns(schema.value, t),
    {
      name: 'modifiedTime', label: t('dynamic.modifiedTime'), align: 'left',
      field: (r) => formatLocalMinute(r.modifiedTime),
    },
  ];
});

// 表格放不下（內容寬超過可見寬）就改用卡片；記住當時表格需要的寬，容器寬到了才切回表格，避免臨界寬度來回閃。
const tableRef = ref<{ $el: HTMLElement } | null>(null);
const overflowNeed = ref<number>();
const asCards = computed(() => $q.screen.lt.sm || overflowNeed.value !== undefined);
function measureOverflow() {
  const el = tableRef.value?.$el;
  if (!el || $q.screen.lt.sm) return;
  if (overflowNeed.value !== undefined) {
    if (el.clientWidth < overflowNeed.value) return;
    overflowNeed.value = undefined; // 先切回表格，等畫面更新後再量一次
    void nextTick(measureOverflow);
    return;
  }
  const middle = el.querySelector<HTMLElement>('.q-table__middle');
  if (middle && middle.scrollWidth > middle.clientWidth) overflowNeed.value = middle.scrollWidth + TABLE_BORDER;
}
// 表格模式的容器左右各有 1px 邊框、grid 沒有：切回門檻要把邊框算進需要的寬
const TABLE_BORDER = 2;
let frame = 0;
const scheduleMeasure = () => {
  cancelAnimationFrame(frame);
  frame = requestAnimationFrame(measureOverflow); // 版面改動排到下一個 frame，避免 ResizeObserver loop 錯誤
};
const tableObserver = new ResizeObserver(scheduleMeasure);
// 表格元素的生命週期（清單 ⇄ 看板會卸載重建 q-table）：換元素就重新觀察並重量，不靠資料變更觸發
watch(() => tableRef.value?.$el, (el) => {
  tableObserver.disconnect();
  overflowNeed.value = undefined;
  if (el) { tableObserver.observe(el); measureOverflow(); }
}, { flush: 'post' });
onBeforeUnmount(() => { tableObserver.disconnect(); cancelAnimationFrame(frame); });
// 欄位或資料變了，表格需要的寬也會變：丟掉記住的寬度，同一輪更新內重新量
watch([pageData, () => columns.value, () => $q.screen.lt.sm], () => {
  overflowNeed.value = undefined;
  void nextTick(measureOverflow);
});

/** 網址欄的值顯示成連結（表格與手機卡片共用）；標題欄不算，它是開記錄用的。 */
const urlColumns = computed(() => new Set(allFields.value
  .filter((f) => f.type === 'url' && f.key !== schema.value?.titleFieldKey).map((f) => f.key)));

/** 狀態欄不在目前顯示的欄裡也要出現在卡片上，所以直接從記錄值取。 */
const statusChip = (row: DynamicRecord) => statusChipOf(schema.value, row.values, locale.value);
/** 快到期、已過期（s2g5 §10.5）：伺服器回 dueState 才標；手機卡片沒有狀態章時放在狀態章的位置，表格放在標題欄。 */
const expiryChip = (row: DynamicRecord) => expiryChipOf(row.dueState, t);
const titleColumn = computed(() => {
  const s = schema.value;
  return s?.titleFieldKey ? (allFields.value.find((f) => f.key === s.titleFieldKey)?.key ?? 'title') : null;
});

/** q-table shows a sort arrow only when exactly one column is sorted. */
const tableSort = computed(() => {
  const only = sort.value.length === 1 ? sort.value[0]! : undefined;
  const f = only && allFields.value.find((x) => x.id === only.field);
  return f ? { sortBy: f.key, descending: only.order === 'desc' } : { sortBy: null, descending: false };
});
const pagination = computed(() => ({
  page: page.value, rowsPerPage: size, rowsNumber: pageData.value?.totalCount ?? 0, ...tableSort.value,
}));

/** Header click replaces the sort with that single column; paging only moves the page. Idempotent, so safe for both events. */
function onPagination(p: { page?: number; sortBy?: string | null; descending?: boolean }) {
  const sortBy = p.sortBy ?? null;
  const descending = !!p.descending;
  if (sortBy !== tableSort.value.sortBy || (sortBy !== null && descending !== tableSort.value.descending)) {
    const f = allFields.value.find((x) => x.key === sortBy);
    sort.value = f ? [{ field: f.id, order: descending ? 'desc' : 'asc' }] : [];
    page.value = 1;
  } else {
    page.value = p.page ?? page.value;
  }
}

function setFilter(v: ConditionNode | undefined) { filter.value = v; page.value = 1; }
function setSort(v: ViewSort[]) { sort.value = v; page.value = 1; }
function setQ(v: string | number | null) { q.value = v == null ? '' : String(v); page.value = 1; }
const approvalOptions = computed(() => (['all', 'pending', 'none'] as const).map((value) => ({ value, label: t(`dynamic.approvalFilter.${value}`) })));
function setApproval(v: 'all' | ApprovalListFilter) { approval.value = v === 'all' ? undefined : v; page.value = 1; }
// 切換列隨 schema 消失（最後一條需簽核轉移被關掉）時，看不到也解不掉的條件要一起清掉，清單與匯出才不會帶著它
watch(() => !!schema.value?.approvalEnabled, (enabled) => {
  if (!enabled && approval.value) { approval.value = undefined; page.value = 1; }
});

const createView = useCreateView();
const updateView = useUpdateView();
const deleteView = useDeleteView();
/** 存檢視的本文：看板存 display、config，columns 傳空陣列（§6.5）；清單照舊不帶 display。 */
const currentBody = (isDefault: boolean) => ({
  filter: pruneCondition(filter.value) ?? null, sort: sort.value, isDefault, mineOnly: mineOnly.value,
  ...(isBoard.value ? { columns: [], display: 'board' as const, config: boardConfig.value } : { columns: effectiveColumns.value }),
});

function saveAs(v: { name: I18nText; shared: boolean; isDefault: boolean; mineOnly: boolean }) {
  createView.mutate({ moduleKey: moduleKey.value, body: { ...currentBody(v.isDefault), ...v } }, {
    onSuccess: (created) => { currentViewId.value = created.id; mineOnly.value = !!created.mineOnly; },
    onError: notifyViewError,
  });
}
function updateCurrent() {
  const v = currentView.value;
  if (v) updateView.mutate({ moduleKey: moduleKey.value, id: v.id, body: { name: v.name, ...currentBody(v.isDefault) } }, { onError: notifyViewError });
}
function setDefault() {
  const v = currentView.value;
  if (!v) return;
  const body = {
    name: v.name, columns: v.columns, filter: v.filter ?? null, sort: v.sort, isDefault: true, mineOnly: !!v.mineOnly,
    ...(v.display === 'board' ? { display: 'board' as const, config: v.config } : {}),
  };
  updateView.mutate({ moduleKey: moduleKey.value, id: v.id, body }, { onError: notifyViewError });
}
function removeCurrent() {
  const v = currentView.value;
  if (!v) return;
  deleteView.mutate({ moduleKey: moduleKey.value, id: v.id }, {
    onSuccess: () => applyView(),
    onError: notifyViewError,
  });
}

/**
 * 看板畫面上的資料：第一屏來自查詢，「載入更多」接在各欄後面；重新查詢時整份換掉，世代加一，
 * 還在路上的「載入更多」回來時對不上世代就丟掉（審查 r1 必修 3）。
 */
const board = ref<RecordBoard>();
const loadingColumns = ref(new Set<string>());
let boardGeneration = 0;
// 看 dataUpdatedAt：重抓回來的內容一樣時 vue-query 會沿用同一個物件，但仍算重新載入
watch([() => boardQuery.data.value, () => boardQuery.dataUpdatedAt.value], ([d]) => {
  boardGeneration += 1;
  loadingColumns.value = new Set();
  board.value = d ? { ...d, columns: [...d.columns] } : undefined;
}, { immediate: true });
const settingsOpen = ref(false);
function applyBoardConfig(c: RecordBoardConfig) { boardConfig.value = c; }

const loadBoardPage = useRecordBoardPage();
async function loadMore(key: string) {
  const col = board.value?.columns.find((c) => c.key === key);
  const body = boardBody.value;
  if (!col?.next || !body || loadingColumns.value.has(key)) return;
  // 查詢身分（模組＋看板本文）與世代都要對得上，回應才接得回去：切換檢視、改設定、重新整理都會讓舊請求失效
  const generation = boardGeneration;
  const identity = JSON.stringify([moduleKey.value, body]);
  const current = () => generation === boardGeneration && identity === JSON.stringify([moduleKey.value, boardBody.value]);
  loadingColumns.value = new Set(loadingColumns.value).add(key);
  try {
    const page = await loadBoardPage(moduleKey.value, key, { ...body, after: col.next });
    const b = board.value;
    if (b && current()) board.value = { ...b, columns: b.columns.map((c) => (c.key === key ? appendPage(c, page) : c)) };
  } catch (e) {
    const err = e as ApiError;
    if (current()) toast({ type: 'negative', message: err.message ?? t('recordBoard.loadFailed') });
  } finally {
    // 世代變了：新的看板已經重設過載入中的欄，不去動它
    if (generation === boardGeneration) {
      const next = new Set(loadingColumns.value);
      next.delete(key);
      loadingColumns.value = next;
    }
  }
}

/** 拖拉或「移到…」：送既有的 PUT 只改分欄欄位（D-03）；要補欄位時開表單，其他錯誤退回原欄並顯示訊息（§6.4）。 */
const saveRecord = useSaveRecord();
type MoveForm = { open: boolean; recordId: number; groupByKey: string; value: unknown; columnLabel: string; errors?: Record<string, string[]> };
const noMove = (): MoveForm => ({ open: false, recordId: 0, groupByKey: '', value: null, columnLabel: '' });
const moveForm = ref(noMove());
useDialogScope({ denied: () => forbidden.value, target: () => moduleKey.value }, () => {
  settingsOpen.value = false;
  importing.value = false;
});
// 移動只屬於開始時的那個看板（檢視與分欄欄位）：同一個模組換看板後，晚到的結果不能在新看板上打開補填表單
const moves = useDialogScope({
  denied: () => forbidden.value,
  target: () => (isBoard.value ? `${moduleKey.value}/${currentViewId.value ?? ''}/${boardConfig.value?.groupBy}` : ''),
}, () => { moveForm.value = noMove(); });
async function moveCard(card: RecordBoardCard, fromKey: string, toKey: string) {
  const b = board.value;
  const column = b?.columns.find((c) => c.key === toKey);
  if (!b || !column) return;
  const target = dropTarget(card, fromKey, column, b.transitions);
  if (!target.droppable) {
    if (!target.current) toast({ type: 'warning', message: dropReasonText(target, t) ?? t('recordBoard.moveFailed') });
    return;
  }
  const value = moveValue(column);
  const here = moves.mark();
  try {
    const saved = await saveRecord.mutateAsync({
      moduleKey: moduleKey.value, id: card.record.id, values: { [b.groupByKey]: value }, rowVersion: card.record.rowVersion,
    });
    if (!landedIn(saved, b.groupByKey, value)) {
      toast({ type: 'negative', message: t('recordBoard.moveIgnored') });
      if (here()) void boardQuery.refetch();
      return;
    }
    toast({ type: 'positive', message: t('recordBoard.moved', { column: columnLabel(column, t) }) });
  } catch (e) {
    const err = e as ApiError;
    if (err.status === 400 && needsForm(err.errors, b.groupByKey) && here()) {
      moveForm.value = { open: true, recordId: card.record.id, groupByKey: b.groupByKey, value, columnLabel: columnLabel(column, t), errors: err.errors };
    } else if (err.status === 400) {
      const message = Object.values(err.errors ?? {}).flat().find((m) => !!m);
      toast({ type: 'negative', message: message ?? t('recordBoard.moveFailed') });
    } else if (err.status === 409 && isStale(err)) {
      toast({ type: 'warning', message: t('recordBoard.stale') });
      if (here()) void boardQuery.refetch();
    } else toast({ type: 'negative', message: err.message ?? t('recordBoard.moveFailed') });
  }
}

/** 點整列進明細：給 q-table 的列 class（hover、手指、手機箭頭） */
const rowClass = () => 'row-clickable row-chevron';
const openRecord = (row: DynamicRecord) => router.push(`/dynamic/${moduleKey.value}/${row.id}`);
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="notFound" class="text-negative">{{ t('dynamic.moduleNotFound') }}</div>
    <div v-else-if="failed" class="text-negative">{{ t('dynamic.loadFailed') }}</div>
    <template v-else-if="schema">
      <!-- 標題、檢視、搜尋、篩選／排序／欄位與新增／匯入／匯出併成一列；手機上檢視與三顆按鈕一列、關鍵字獨佔一列 -->
      <div class="row items-center q-mb-sm list-toolbar" data-testid="list-toolbar">
        <div class="row items-center no-wrap list-toolbar__title">
          <div class="text-h6 ellipsis">{{ resolveI18n(schema.name, locale) }}</div>
          <q-badge v-if="schema.plan?.schedule" class="q-ml-sm" :color="SCHEDULE_COLOR[schema.plan.schedule]" data-testid="plan-schedule">{{ t(`plans.${schema.plan.schedule}`) }}</q-badge>
          <q-btn-toggle
            v-if="canBoard" :model-value="shownDisplay" :options="displayOptions" dense no-caps unelevated toggle-color="primary" class="q-ml-sm"
            :aria-label="t('recordBoard.display.label')" role="group" data-testid="display-toggle" @update:model-value="setDisplay"
          />
        </div>
        <ViewMenu
          :key="moduleKey" class="list-toolbar__view" :views="views" :current="currentView" :modified="modified" :mine-only="mineOnly"
          @select="(id) => applyView(views.find((v) => v.id === id))"
          @save-as="saveAs" @update="updateCurrent" @remove="removeCurrent" @set-default="setDefault"
        />
        <q-input
          :model-value="q" :placeholder="t('dynamic.view.search')" :aria-label="t('dynamic.view.search')" :maxlength="identity.nameLimits?.recordSearch" debounce="300" clearable outlined dense
          class="list-toolbar__keyword" data-testid="keyword" @update:model-value="setQ"
        >
          <template #prepend><q-icon name="search" /></template>
        </q-input>
        <ToolbarPanel icon="filter_list" testid="toolbar-filter" :label="t('dynamic.filter.title')" :count="countConditions(filter)">
          <FilterPanel :schema="schema" :model-value="filter" expanded @update:model-value="setFilter" />
        </ToolbarPanel>
        <ToolbarPanel icon="sort" testid="toolbar-sort" :label="t('dynamic.sort.title')" :count="sort.length">
          <SortEditor :schema="schema" :model-value="sort" @update:model-value="setSort" />
        </ToolbarPanel>
        <q-btn
          v-if="isBoard" outline no-caps icon="tune" data-testid="toolbar-board-settings" :label="$q.screen.lt.sm ? undefined : t('recordBoard.settings.button')"
          :aria-label="t('recordBoard.settings.button')" @click="settingsOpen = true"
        />
        <ToolbarPanel v-else icon="view_column" testid="toolbar-columns" :label="t('dynamic.columns.button')">
          <ColumnChooser :schema="schema" :model-value="effectiveColumns" @update:model-value="(v) => (columnIds = v)" />
        </ToolbarPanel>
        <q-space class="list-toolbar__space" />
        <div class="row items-center list-toolbar__actions">
          <q-btn v-if="schema.permissions.add" color="primary" v-bind="newButton" data-testid="new-btn" :to="`/dynamic/${moduleKey}/new`" />
          <q-btn v-if="canImport" outline icon="upload" data-testid="import-btn" :label="t('dynamic.import.title')" @click="importing = true" />
          <q-btn v-if="schema.allocation" outline icon="inventory_2" data-testid="availability-btn" :label="t('ledger.availabilityOpen')" :to="`/dynamic/${moduleKey}/availability`" />
          <ExportMenu :schema="schema" :query="exportQuery" />
          <ListMoreMenu :schema="schema" />
        </div>
      </div>
      <div v-if="schema.readOnly" class="row items-center no-wrap q-mb-sm text-muted" data-testid="closed-banner">
        <q-icon name="lock" class="q-mr-sm" />
        <span>{{ t('dynamic.closedBanner') }}</span>
      </div>
      <div v-if="currentView?.staleFieldIds.length" class="text-warning q-mb-sm" data-testid="stale-notice">
        {{ t('dynamic.view.stale', { n: currentView.staleFieldIds.length }) }}
      </div>
      <div v-if="schema.approvalEnabled" class="row items-center q-mb-sm" style="gap: 8px" data-testid="approval-filter">
        <span class="text-muted">{{ t('dynamic.approvalFilter.label') }}</span>
        <q-btn-toggle
          :model-value="approval ?? 'all'" :options="approvalOptions" :dense="!$q.screen.lt.sm" no-caps unelevated toggle-color="primary"
          :aria-label="t('dynamic.approvalFilter.label')" role="group" data-testid="approval-toggle"
          @update:model-value="(v) => setApproval(v as 'all' | ApprovalListFilter)"
        />
      </div>
      <template v-if="isBoard">
        <RecordBoardView
          v-if="board" :schema="schema" :board="board" :phone="$q.screen.lt.sm" :loading-columns="loadingColumns"
          @open="(id) => router.push(`/dynamic/${moduleKey}/${id}`)" @move="moveCard" @load-more="loadMore"
        />
        <q-inner-loading v-else :showing="boardQuery.isFetching.value" />
        <RecordBoardSettingsDialog
          v-model="settingsOpen" :schema="schema" :config="boardConfig" :max-card-fields="identity.nameLimits?.boardCardFields" @apply="applyBoardConfig"
        />
        <BoardMoveFormDialog
          v-if="board" v-model="moveForm.open" :schema="schema" :record-id="moveForm.recordId" :group-by-key="moveForm.groupByKey" :value="moveForm.value"
          :column-label="moveForm.columnLabel" :initial-errors="moveForm.errors" @stale="boardQuery.refetch()"
        />
      </template>
      <q-table
        v-else ref="tableRef" flat bordered row-key="id" :rows="pageData?.items ?? []" :columns="columns" :grid="asCards"
        :loading="recordsQuery.isFetching.value" :pagination="pagination" :rows-per-page-options="[20]"
        :no-data-label="t('dynamic.noData')" :table-row-class-fn="rowClass"
        @request="(p) => onPagination(p.pagination)"
        @update:pagination="onPagination"
        @row-click="(_e, row) => openRecord(row)"
      >
        <template v-if="schema.workflow" #[`body-cell-${schema.workflow.statusFieldKey}`]="cell">
          <q-td :props="cell"><StatusChip v-if="statusChip(cell.row)" v-bind="statusChip(cell.row)!" /></q-td>
        </template>
        <template v-if="titleColumn && titleColumn !== schema.workflow?.statusFieldKey && !urlColumns.has(titleColumn)" #[`body-cell-${titleColumn}`]="cell">
          <q-td :props="cell">
            {{ cell.value }}
            <StatusChip v-if="expiryChip(cell.row)" v-bind="expiryChip(cell.row)!" class="q-ml-sm" :data-testid="`list-expiry-${cell.row.id}`" />
          </q-td>
        </template>
        <template v-for="key in urlColumns" :key="key" #[`body-cell-${key}`]="cell">
          <q-td :props="cell"><UrlValue :value="cell.value" /></q-td>
        </template>
        <template #no-data="{ message }">
          <!-- 只有目前條件的查詢成功回來才說沒有資料；載入中、失敗（含 400）、暫時沿用前次結果時照舊顯示表格的文字 -->
          <EmptyState
            v-if="recordsQuery.isSuccess.value && !recordsQuery.isPlaceholderData.value && !recordsQuery.isFetching.value"
            :message="filtered ? t('dynamic.list.emptyFiltered') : t('dynamic.list.emptyAll', { module: resolveI18n(schema.name, locale) })"
            :hint="filtered ? t('dynamic.list.emptyFilteredHint') : undefined"
          >
            <template v-if="!filtered && schema.permissions.add" #action>
              <q-btn color="primary" no-caps v-bind="newButton" data-testid="empty-new-btn" :to="`/dynamic/${moduleKey}/new`" />
            </template>
          </EmptyState>
          <div v-else class="full-width">{{ message }}</div>
        </template>
        <template #item="{ row, cols }">
          <div class="col-12 q-py-xs">
            <RecordCard
              :title="row.title" :code-title="codeTitle" :status="statusChip(row) ?? expiryChip(row)" :columns="cardColumnsOf(cols, schema)" :url-columns="urlColumns"
              :testid="`record-card-${row.id}`" header-testid="record-card-header" title-testid="record-card-title"
              status-testid="record-card-status" fields-testid="record-card-fields" @open="openRecord(row)"
            />
          </div>
        </template>
      </q-table>
      <ImportDialog v-if="canImport" v-model="importing" :schema="schema" />
    </template>
  </q-page>
</template>

<style scoped>
.list-toolbar { gap: 8px; }
.list-toolbar__keyword { min-width: 14rem; }
.list-toolbar__actions { gap: 8px; }
/* 手機（<600）：標題一列；檢視＋篩選／排序／欄位一列；關鍵字獨佔一列；其餘動作排在後面 */
@media (max-width: 599.98px) {
  .list-toolbar__title { flex: 0 0 100%; order: -1; }
  .list-toolbar__view { flex: 1 1 0; }
  .list-toolbar__keyword { flex: 0 0 100%; order: 1; }
  .list-toolbar__space { display: none; }
  .list-toolbar__actions { order: 2; }
}
</style>
