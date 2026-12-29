<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import type { CardResult } from 'src/domain/dynamic/dashboard-types';
import type { ReportColumn, ReportGroupResult, ReportOthers, ReportResult, ReportSubtotal, StatementColumn, StatementDrill, StatementLine } from 'src/domain/dynamic/report-types';
import ReportChart from './ReportChart.vue';
import { formatValue } from './report-format';

/** openableTasks：任務資料來源的明細列可以點開任務（taskIds 逐列對齊）；儀表板卡片不開。 */
const props = defineProps<{ result: ReportResult; viz: string; chartHeight?: string; drillable?: boolean; openableTasks?: boolean }>();
const emit = defineEmits<{ drill: [groupKeys: string[]]; drillCell: [cell: StatementDrill]; openTask: [taskId: number] }>();
const hasTaskLinks = computed(() => !!props.openableTasks && !!props.result.taskIds?.length);
const taskIdAt = (ri: number) => (props.openableTasks ? (props.result.taskIds?.[ri] ?? null) : null);
const { t, locale } = useI18n();

const STATE_KEYS = { empty: 'reports.state.empty', restricted: 'reports.state.restricted', fieldMissing: 'reports.state.fieldMissing',
  moduleDisabled: 'reports.state.moduleDisabled', tooMany: 'reports.state.tooMany', unshared: 'reports.state.unshared',
  reportGone: 'reports.state.reportGone' } as const;
// 這幾種狀態的後端訊息帶了具體原因（欄位名稱、哪一個上限），優先顯示
const stateText = computed(() => {
  const s = props.result.state;
  if (s === 'ok') return '';
  const key = STATE_KEYS[s];
  return (s === 'restricted' || s === 'fieldMissing' || s === 'tooMany') && props.result.message ? props.result.message : t(key);
});

// 列結構報表（s3b4）：損益表式表格，只有表格、沒有圖；第一欄（列名）固定，欄多時只在 .report-table-scroll 內橫捲
const statement = computed(() => props.result.statement ?? null);
type StatementRow = { line: StatementLine; parent: StatementLine | null };
const statementRows = computed<StatementRow[]>(() =>
  (statement.value?.lines ?? []).flatMap((l) => [{ line: l, parent: null }, ...(l.children ?? []).map((c) => ({ line: c, parent: l }))]));
const manyColumns = computed(() => (statement.value?.columns.length ?? 0) > 3);
function statementText(v: number | null | undefined, l: StatementLine, c: StatementColumn) {
  if (v === null || v === undefined) return '';
  return l.format === 'percent' ? formatValue(v * 100, 'percent', locale.value, l.decimals ?? 1)
    : formatValue(v, 'number', locale.value, l.decimals, c.amountDecimals);
}
function drillStatementCell(r: StatementRow, ci: number) {
  if (!props.drillable || r.line.type === 'heading' || r.line.type === 'formula') return;
  const col = statement.value!.columns[ci]!;
  const total = col.key === '__total';
  emit('drillCell', {
    lineId: (r.parent ?? r.line).id, columnKey: total || col.key === col.measureId ? null : col.key,
    expandKey: r.parent ? (r.line.expandKey ?? null) : null, measureId: col.measureId,
  });
}
const groupCols = computed(() => props.result.columns.filter((c) => c.role === 'group'));
const measureCols = computed(() => props.result.columns.filter((c) => c.role === 'measure'));
const fieldCols = computed(() => props.result.columns.filter((c) => c.role === 'field'));
const groups = computed(() => props.result.groups ?? []);
const hasGroups = computed(() => groups.value.length > 0);
const hasDetail = computed(() => !!props.result.detailRows?.length);
// 前 N 名：多一欄名次；小計列接在每個上層分組之後（粗體，只在表格）；其他列接在所屬上層的最後一個分組之後、小計之前（s3b3 §5.3、§6）
const hasRank = computed(() => groups.value.some((g) => g.rank != null));
type TableRow =
  | { kind: 'group'; g: ReportGroupResult; i: number }
  | { kind: 'subtotal'; s: ReportSubtotal }
  | { kind: 'others'; o: ReportOthers };
const tableRows = computed<TableRow[]>(() => {
  const gs = groups.value;
  const depth = groupCols.value.length;
  const subs = props.result.subtotals ?? [];
  const others = props.result.others ?? [];
  const sameKeys = (a: string[], b: string[]) => a.length === b.length && a.every((k, i) => k === b[i]);
  const ends = (i: number, level: number) => i + 1 >= gs.length || !sameKeys(gs[i + 1]!.groupKeys.slice(0, level), gs[i]!.groupKeys.slice(0, level));
  const out: TableRow[] = [];
  gs.forEach((g, i) => {
    out.push({ kind: 'group', g, i });
    if (depth >= 2 && ends(i, depth - 1)) {
      for (const o of others.filter((x) => sameKeys(x.parentKeys, g.groupKeys.slice(0, depth - 1)))) out.push({ kind: 'others', o });
    }
    for (let level = depth - 1; level >= 1; level--) {
      if (!ends(i, level)) continue;
      const s = subs.find((x) => x.level === level && sameKeys(x.keys, g.groupKeys.slice(0, level)));
      if (s) out.push({ kind: 'subtotal', s });
    }
  });
  for (const o of others.filter((x) => x.parentKeys.length === 0)) out.push({ kind: 'others', o });
  return out;
});
const labelColspan = computed(() => Math.max(groupCols.value.length, 1));
// 圖表要把「其他」畫成一塊（環圈圖、占比沒有它會誤導，U-09）；累計占比與分組對齊，有累計時不加
const chartGroups = computed<ReportGroupResult[]>(() => {
  const others = props.result.others ?? [];
  if (others.length === 0 || cumulative.value) return groups.value;
  // 每個上層的「其他」也畫進去，標籤帶上層值（依業務 → 客戶且每位業務各排前 N 名時，各業務被截掉的客戶不能憑空消失）
  return [...groups.value, ...others.map((o, i) => ({
    groupKeys: ['__others', ...o.parentKeys, String(i)],
    groupLabels: [...o.parentLabels, t('reports.others')],
    values: o.values,
  }))];
});
const chartViz = computed(() => (['line', 'bar', 'donut'] as const).find((v) => v === props.viz));
const showChart = computed(() => !!chartViz.value && hasGroups.value && measureCols.value.length > 0);
// 指標卡，或沒有分組也沒有明細時只剩總計可看
const showIndicator = computed(() => measureCols.value.length > 0 && (props.viz === 'indicator' || (!hasGroups.value && !hasDetail.value)));
const showGroupTable = computed(() => hasGroups.value && !showChart.value && !showIndicator.value);
// 儀表板卡片（給了 chartHeight）很窄：表格可換行，只有文字欄能斷在任何位置，數字與日期不拆行（#183）
const compact = computed(() => props.chartHeight !== undefined);
const cellClass = (c: ReportColumn | undefined) => (!c || c.valueType === 'text' ? 'report-cell-text' : 'report-cell-value');
const fmt = (v: string | number | null | undefined, c: ReportColumn, cellDecimals?: number | null) =>
  formatValue(v, c.valueType, locale.value, c.decimals, cellDecimals ?? c.amountDecimals);
const range = computed(() => props.result.appliedRange);
// 儀表板卡片才有累計占比
const cumulative = computed(() => (props.result as CardResult).cumulative ?? null);
const countText = (n: number | null | undefined) => (n ?? 0).toLocaleString(locale.value);
</script>

<template>
  <div class="column q-gutter-y-sm report-result" :class="{ 'report-result--compact': compact }" data-testid="report-result">
    <div v-if="result.state !== 'ok' && result.state !== 'empty'" class="text-negative" :data-testid="`state-${result.state}`">
      {{ stateText }}
    </div>
    <template v-else>
      <div class="text-caption text-muted report-result-meta">
        <span v-if="range" data-testid="applied-range">{{ t('reports.appliedRange', { from: range.from, to: range.to }) }}</span>
        <span v-if="result.rowMeaning" class="q-ml-sm" data-testid="row-meaning">{{ t('reports.rowMeaning', { text: result.rowMeaning }) }}</span>
        <span v-if="result.basisIsFrozen" class="q-ml-sm" data-testid="basis-date">{{ t('reports.basisDate', { date: result.basisDate }) }}</span>
      </div>
      <div v-if="result.state === 'empty'" data-testid="state-empty">{{ stateText }}</div>
      <template v-else>
        <template v-if="statement">
          <div v-if="manyColumns" class="text-caption text-muted statement-scroll-hint" data-testid="statement-scroll-hint">{{ t('reports.statement.scrollHint') }}</div>
          <div class="report-table-scroll">
            <q-markup-table flat bordered dense :wrap-cells="compact" class="statement-table" data-testid="report-statement-table">
              <thead>
                <tr>
                  <th class="text-left statement-sticky" />
                  <th v-for="c in statement.columns" :key="c.key" class="text-right">{{ c.label }}</th>
                </tr>
              </thead>
              <tbody>
                <tr
                  v-for="(r, ri) in statementRows" :key="ri" :class="{ 'text-weight-bold': r.line.bold, 'statement-heading': r.line.type === 'heading' }"
                  :data-testid="`statement-row-${ri}`"
                >
                  <td class="statement-sticky" :style="{ paddingLeft: `${8 + r.line.indent * 16}px` }">{{ r.line.label }}</td>
                  <td
                    v-for="(c, ci) in statement.columns" :key="c.key" class="report-cell-value text-right"
                    :class="{ 'row-clickable': drillable && r.line.type === 'data' }" :data-testid="`statement-cell-${ri}-${ci}`"
                    @click="drillStatementCell(r, ci)"
                  >{{ r.line.type === 'heading' ? '' : statementText(r.line.values[ci], r.line, c) }}</td>
                </tr>
              </tbody>
            </q-markup-table>
          </div>
        </template>
        <div v-else-if="showIndicator" class="row q-gutter-md stat-tiles" data-testid="report-indicator">
          <q-card v-for="m in measureCols" :key="m.key" flat bordered class="q-pa-md">
            <div class="text-caption">{{ m.label }}</div>
            <div class="text-stat">{{ fmt(result.total?.[m.key], m) }}</div>
          </q-card>
        </div>
        <template v-else-if="showChart">
          <ReportChart
            :viz="chartViz!" :groups="chartGroups" :measures="measureCols" :locale="locale" :height="chartHeight ?? '360px'" :compact="chartHeight !== undefined"
            :cumulative="cumulative" :cumulative-label="t('dashboards.card.cumulative')"
            @pick="(i: number) => groups[i] && emit('drill', groups[i]!.groupKeys)"
          />
          <div v-if="result.total" class="row q-gutter-md text-weight-bold" data-testid="chart-total">
            <span v-for="m in measureCols" :key="m.key">{{ t('reports.total') }} {{ m.label }}: {{ fmt(result.total[m.key], m) }}</span>
          </div>
        </template>
        <div v-else-if="showGroupTable" class="report-table-scroll">
          <q-markup-table flat bordered dense :wrap-cells="compact" data-testid="report-group-table">
            <thead>
              <tr>
                <th v-if="hasRank" class="text-left report-rank-col" data-testid="rank-header">{{ t('reports.rank') }}</th>
                <th v-for="c in [...groupCols, ...measureCols]" :key="c.key" class="text-left">{{ c.label }}</th>
              </tr>
            </thead>
            <tbody>
              <template v-for="(row, ri) in tableRows" :key="ri">
                <tr
                  v-if="row.kind === 'group'" :class="{ 'row-clickable': drillable }" :data-testid="`group-row-${row.i}`"
                  @click="drillable && emit('drill', row.g.groupKeys)"
                >
                  <td v-if="hasRank" class="report-cell-value report-rank-col" :data-testid="`group-rank-${row.i}`">{{ row.g.rank ?? '' }}</td>
                  <td v-for="(c, ci) in groupCols" :key="c.key" :class="cellClass(c)">{{ row.g.groupLabels[ci] }}</td>
                  <td v-for="m in measureCols" :key="m.key" :class="cellClass(m)">{{ fmt(row.g.values[m.key], m) }}</td>
                </tr>
                <tr
                  v-else-if="row.kind === 'subtotal'" class="text-weight-bold report-subtotal-row" :class="{ 'row-clickable': drillable }"
                  :data-testid="`subtotal-row-${row.s.level}-${ri}`" @click="drillable && emit('drill', row.s.keys)"
                >
                  <td :colspan="labelColspan + (hasRank ? 1 : 0)">{{ t('reports.subtotal', { name: row.s.labels.join(' / ') }) }}</td>
                  <td v-for="m in measureCols" :key="m.key" :class="cellClass(m)">{{ fmt(row.s.values[m.key], m) }}</td>
                </tr>
                <tr v-else class="report-others-row" :data-testid="`others-row-${ri}`">
                  <td :colspan="labelColspan + (hasRank ? 1 : 0)">{{ t('reports.others') }}</td>
                  <td v-for="m in measureCols" :key="m.key" :class="cellClass(m)">{{ fmt(row.o.values[m.key], m) }}</td>
                </tr>
              </template>
              <tr v-if="result.total" class="text-weight-bold" data-testid="total-row">
                <td :colspan="labelColspan + (hasRank ? 1 : 0)">{{ t('reports.total') }}</td>
                <td v-for="m in measureCols" :key="m.key" :class="cellClass(m)">{{ fmt(result.total[m.key], m) }}</td>
              </tr>
            </tbody>
          </q-markup-table>
        </div>
        <div v-if="result.detailTruncated" class="text-warning" data-testid="detail-truncated">
          {{ t('reports.detailTruncated', { shown: countText(result.detailRows?.length), total: countText(result.detailTotal) }) }}
        </div>
        <div v-if="hasDetail" class="report-table-scroll">
          <q-markup-table flat bordered dense :wrap-cells="compact" data-testid="report-detail-table">
            <thead>
              <tr>
                <th v-for="c in fieldCols" :key="c.key" class="text-left">{{ c.label }}</th>
                <th v-if="hasTaskLinks" class="task-link-col" aria-hidden="true" />
              </tr>
            </thead>
            <tbody>
              <tr
                v-for="(row, ri) in result.detailRows" :key="ri" :class="{ 'row-clickable': taskIdAt(ri) !== null }" :data-testid="`detail-row-${ri}`"
                :tabindex="taskIdAt(ri) !== null ? 0 : undefined" :role="taskIdAt(ri) !== null ? 'button' : undefined"
                @click="taskIdAt(ri) !== null && emit('openTask', taskIdAt(ri)!)"
                @keydown.enter.prevent="taskIdAt(ri) !== null && emit('openTask', taskIdAt(ri)!)"
              >
                <td v-for="(c, ci) in fieldCols" :key="c.key" :class="cellClass(c)">{{ fmt(row[ci], c, result.detailDecimals?.[ri]?.[ci]) }}</td>
                <td v-if="hasTaskLinks" class="task-link-col text-right">
                  <q-icon v-if="taskIdAt(ri) !== null" name="chevron_right" color="muted" aria-hidden="true" data-testid="task-chevron" />
                </td>
              </tr>
            </tbody>
          </q-markup-table>
        </div>
        <div v-if="hasDetail && !showIndicator && measureCols.length && result.total" class="row q-gutter-md text-weight-bold" data-testid="detail-total">
          <span v-for="m in measureCols" :key="m.key">{{ t('reports.total') }} {{ m.label }}: {{ fmt(result.total[m.key], m) }}</span>
        </div>
      </template>
      <div v-if="result.dedupedNote" class="text-caption text-warning" data-testid="deduped-note">{{ t('reports.dedupedNote') }}</div>
    </template>
  </div>
</template>

<style scoped>
/* 走查 W1（kr3 r2）：欄位多的報表在窄螢幕不撐寬整頁——表格在自己的容器內橫捲，說明行可換行，元件本身可縮 */
.report-result { min-width: 0; }
.report-result-meta { overflow-wrap: anywhere; }
.report-table-scroll { overflow-x: auto; max-width: 100%; }
.statement-sticky { position: sticky; left: 0; z-index: 1; background: var(--q-bg-surface, inherit); text-align: left; min-width: 9rem; }
.statement-heading td { background: color-mix(in srgb, var(--t-text) 6%, var(--t-panel)); }
/* 標題列沒有數值，長說明（例：報表最後一列的頁尾說明）換行，不把表格撐寬（s3c6 走查 390） */
.statement-heading td.statement-sticky { white-space: normal; }
.report-result--compact .report-cell-text { overflow-wrap: anywhere; }
.report-result--compact .report-cell-value { white-space: nowrap; }
</style>
