<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import type { ModuleCatalog, ReportFieldRef } from 'src/domain/dynamic/report-types';
import { findEntry, listFields, refKey, valueText } from '../report-catalog';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import {
  addMeasure, clearStaleLabels, setLayoutOn, CONDITION_KINDS, defaultTopN, measureConditionKeys, normalizeStructure, operatorsOf, othersBlocker, removeGroup, removeMeasure,
  type DesignerState, type Unavailable,
} from './designer-state';
import { useMaxStatementLines, useMaxTopN } from '../use-max-top-n';
import { REPORT_WINDOWS, windowKey, type ReportWindow } from 'src/domain/dynamic/report-types';
import StepLayout from './StepLayout.vue';
import FilterRow from './FilterRow.vue';

const props = defineProps<{ state: DesignerState; catalog: ModuleCatalog; unavailable: Unavailable }>();
const { t, locale } = useI18n();
const s = props.state;
// 量值名稱：條件改了就清掉（kr3 Q3）
watch(() => measureConditionKeys(s), (_now, before) => clearStaleLabels(s, before));

const entries = computed(() => listFields(props.catalog, s.child, t('reports.titleField')));
// 小計與前 N 名（s3b3）：分組、量值、合併子模組改了就整理一次（分組不到兩個關小計、排名量值被刪改選第一個…）
watch(() => [s.groups.length, s.measures.map((m) => m.id).join(), s.child?.moduleKey, props.catalog], () => normalizeStructure(s, props.catalog));
const maxTopN = useMaxTopN();
const maxStatementLines = useMaxStatementLines();
// 列結構（s3b4）只有動態模組資料來源能用；開了之後一般分組、小計、前 N 名都不能並存
const canLayout = computed(() => s.dataset === 'module' && s.measures.length > 0);
// 量值的期間（s3b4 §7）：沒設是本期；設了欄分組的列結構只能用本期
const windowOptions = computed(() => REPORT_WINDOWS.map((w) => ({ value: w.key, label: t(`reports.designer.window.${w.key}`) })));
function setWindow(i: number, key: string) {
  const w: ReportWindow | null = REPORT_WINDOWS.find((x) => x.key === key)?.window ?? null;
  if (w) s.measures[i]!.window = { ...w };
  else delete s.measures[i]!.window;
}
// 設了欄分組時量值期間只能是本期（後端規則）：已經是本期就停用；不是本期要能選回本期，否則存檔被拒又改不回來
const windowConflicts = (i: number) => !!s.layout?.columnGroup && windowKey(s.measures[i]!.window) !== 'thisPeriod';
const windowLocked = (i: number) => !!s.layout?.columnGroup && !windowConflicts(i);
const canSubtotals = computed(() => s.groups.length >= 2);
const topNOn = computed(() => s.topN !== null);
function toggleTopN(on: boolean) {
  s.topN = on && s.groups.length > 0 && s.measures.length > 0 ? defaultTopN(s) : null;
}
const topNMeasures = computed(() => s.measures.map((m, i) => ({ value: m.id, label: measureText(i) })));
const topNScopes = computed(() => [
  { value: 'all', label: t('reports.designer.topNScopeAll') },
  ...(s.groups.length >= 2 ? [{ value: 'perParent', label: t('reports.designer.topNScopePerParent', { name: findEntry(entries.value, s.groups[0]!.field)?.label ?? '' }) }] : []),
]);
const othersReason = computed(() => {
  const b = othersBlocker(s, props.catalog);
  return b === null ? '' : t(b === 'noAdditive' ? 'reports.designer.topNOthersNoAdditive' : 'reports.designer.topNOthersDeduped');
});
const choice = (e: { ref: ReportFieldRef; label: string }) => ({ value: refKey(e.ref), label: e.label });
// 同一欄位只分組一次（日期欄位用兩種分桶會互相覆蓋，後端也不收）
const groupable = computed(() => entries.value
  .filter((e) => e.field.canGroup && !s.groups.some((g) => refKey(g.field) === refKey(e.ref))).map(choice));
const addingGroup = ref<string | null>(null);
function addGroup(key: string | null) {
  const e = entries.value.find((x) => refKey(x.ref) === key);
  if (e) s.groups.push({ field: e.ref, bucket: e.field.isDate ? 'month' : null });
  addingGroup.value = null;
}
const BUCKETS = ['day', 'week', 'month', 'quarter', 'year'];
const bucketOptions = computed(() => [{ value: '', label: t('reports.designer.bucket.none') }, ...BUCKETS.map((b) => ({ value: b, label: t(`reports.designer.bucket.${b}`) }))]);

// 量值的欄位選項依後端旗標限制：加總與平均限 canSum，最小與最大限 canMinMax；條件占比選條件欄位
const kind = ref('sum');
const measureField = ref<string | null>(null);
const needsField = (k: string) => ['sum', 'avg', 'median', 'min', 'max'].includes(k);
// 必填條件的量值（符合條件的筆數、條件占比）選的是條件欄位；加總、平均、中位數的條件是選填，加進去後在該列設定
const needsCondition = (k: string) => k === 'ratio' || k === 'countIf';
const optionalCondition = (k: string) => ['sum', 'avg', 'median'].includes(k);
const kinds = computed(() => ['sum', 'avg', 'median', 'min', 'max', 'countMain', ...(s.child ? ['countChild'] : []), 'countIf', 'ratio']
  .map((k) => ({ value: k, label: t(`reports.designer.kind.${k}`) })));
const fieldChoices = computed(() => entries.value
  .filter((e) => (['sum', 'avg', 'median'].includes(kind.value) ? e.field.canSum : e.field.canMinMax)).map(choice));
const conditionChoices = computed(() => entries.value.filter((e) => operatorsOf(e.field).length > 0).map(choice));
function pickKind(k: string) { kind.value = k; measureField.value = null; }
const canAddMeasure = computed(() => (!needsField(kind.value) && !needsCondition(kind.value)) || !!measureField.value);
function add() {
  const e = entries.value.find((x) => refKey(x.ref) === measureField.value);
  if (needsCondition(kind.value)) {
    if (e) addMeasure(s, kind.value, null, { field: e.ref, op: operatorsOf(e.field)[0]!, value: undefined });
  } else {
    addMeasure(s, kind.value, needsField(kind.value) ? (e?.ref ?? null) : null);
  }
  measureField.value = null;
}
// 加總、平均、中位數的選填條件：選條件欄位後掛到該量值；移除就回到不帶條件
function addCondition(i: number, key: string | null) {
  const e = entries.value.find((x) => refKey(x.ref) === key);
  if (e) s.measures[i]!.condition = { field: e.ref, op: operatorsOf(e.field)[0]!, value: undefined };
}
// 平均、中位數的小數位數（#153）：上限由目錄 API 給；null 是預設顯示，不寫進定義
const hasDecimals = (k: string) => k === 'avg' || k === 'median';
const decimalOptions = computed(() => [
  { value: null, label: t('reports.designer.decimalsDefault') },
  ...Array.from({ length: (props.catalog.maxDecimals ?? 0) + 1 }, (_, n) => ({ value: n, label: String(n) })),
]);
function setDecimals(i: number, n: number | null) {
  if (n === null) delete s.measures[i]!.decimals;
  else s.measures[i]!.decimals = n;
}
const fieldText = (r: ReportFieldRef) => {
  const e = findEntry(entries.value, r);
  return e ? e.label : `${t('reports.fieldNo', { id: r.fieldId })}${t('reports.unavailableMark')}`;
};
const measureText = (i: number) => {
  const m = s.measures[i]!;
  const c = m.condition;
  const cond = c
    ? `${fieldText(c.field)} ${t(`dynamic.op.${c.op}`, c.op)} ${valueText(c.value, findEntry(entries.value, c.field)?.field, t('reports.inactiveMark'), { yes: t('reports.designer.yes'), no: t('reports.designer.no') })}`.trim()
    : '';
  const auto = [t(`reports.designer.kind.${m.kind}`, m.kind), m.field ? fieldText(m.field) : '', cond].filter(Boolean).join(' ');
  return m.label ? `${resolveI18n(m.label, locale.value)}（${auto}）` : auto;
};
</script>

<template>
  <div class="column q-gutter-y-md" data-testid="designer-step-3">
    <div v-if="!s.layout" class="text-subtitle2">{{ t('reports.designer.groups') }}</div>
    <div v-if="!s.layout" class="text-caption text-muted">{{ t('reports.designer.groupsHint') }}</div>
    <div v-for="(g, i) in s.layout ? [] : s.groups" :key="i" class="row items-center q-gutter-x-sm" :data-testid="`group-row-${i}`">
      <template v-if="findEntry(entries, g.field)">
        <span>{{ findEntry(entries, g.field)!.label }}</span>
        <q-select
          v-if="findEntry(entries, g.field)!.field.isDate" dense outlined emit-value map-options style="min-width: 8rem" :model-value="g.bucket ?? ''"
          :options="bucketOptions" :disable="!!g.dueSoonDays" :data-testid="`group-bucket-${i}`" @update:model-value="g.bucket = $event || null; if (g.bucket !== 'age') delete g.ageBreaks"
        />
        <span v-if="g.dueSoonDays" class="text-caption text-muted" :data-testid="`group-bucket-due-${i}`">{{ t('reports.designer.bucketDueLocked') }}</span>
      </template>
      <span v-else class="text-negative" :data-testid="`group-unavailable-${i}`">{{ t('reports.fieldNo', { id: g.field.fieldId }) }}{{ t('reports.unavailableMark') }}</span>
      <q-btn flat dense round icon="close" :aria-label="t('reports.designer.remove')" :data-testid="`group-remove-${i}`" @click="removeGroup(s, i)" />
    </div>
    <q-select
      v-if="!s.layout" dense outlined emit-value map-options :label="t('reports.designer.addGroup')" :options="groupable" :model-value="addingGroup"
      data-testid="group-add" @update:model-value="addGroup"
    />

    <q-separator />
    <div class="text-subtitle2">{{ t('reports.designer.measures') }}</div>
    <div v-for="(m, i) in s.measures" :key="m.id" class="column" :data-testid="`measure-row-${i}`">
      <div class="row items-center q-gutter-x-sm">
        <span :class="{ 'text-negative': unavailable.measures.includes(i) }" :data-testid="`measure-text-${i}`">{{ measureText(i) }}</span>
        <q-btn flat dense round icon="close" :aria-label="t('reports.designer.remove')" :data-testid="`measure-remove-${i}`" @click="removeMeasure(s, i)" />
      </div>
      <q-select
        v-if="hasDecimals(m.kind)" dense outlined emit-value map-options class="q-ml-md q-mb-sm" style="max-width: 24rem"
        :label="t('reports.designer.decimals')" :options="decimalOptions" :model-value="m.decimals ?? null" :data-testid="`measure-decimals-${i}`"
        @update:model-value="setDecimals(i, $event)"
      />
      <q-select
        dense outlined emit-value map-options class="q-ml-md q-mb-sm" style="max-width: 24rem" :label="t('reports.designer.window.label')" :options="windowOptions"
        :model-value="windowKey(m.window)" :disable="windowLocked(i)" :data-testid="`measure-window-${i}`" @update:model-value="setWindow(i, $event)"
      />
      <div v-if="windowConflicts(i)" class="text-caption text-negative q-ml-md q-mb-sm" :data-testid="`measure-window-conflict-${i}`">
        {{ t('reports.designer.layout.conflict.window') }}
      </div>
      <FilterRow
        v-if="CONDITION_KINDS.includes(m.kind) && m.condition" class="q-ml-md" :filter="m.condition" :entries="entries" :tid="`measure-cond-${i}`"
        :removable="optionalCondition(m.kind)" @remove="m.condition = null"
      />
      <q-select
        v-else-if="optionalCondition(m.kind)" dense outlined emit-value map-options class="q-ml-md" style="max-width: 24rem"
        :label="t('reports.designer.measureConditionAdd')" :options="conditionChoices" :model-value="null" :data-testid="`measure-cond-add-${i}`"
        @update:model-value="addCondition(i, $event)"
      />
    </div>
    <div class="row q-gutter-x-sm items-start">
      <q-select
        dense outlined emit-value map-options class="col-3" :options="kinds" :model-value="kind" data-testid="measure-kind" @update:model-value="pickKind"
      />
      <q-select
        v-if="needsField(kind)" dense outlined emit-value map-options class="col" :label="t('reports.designer.measureField')" :options="fieldChoices"
        :model-value="measureField" data-testid="measure-field" @update:model-value="measureField = $event"
      />
      <q-select
        v-else-if="needsCondition(kind)" dense outlined emit-value map-options class="col" :label="t('reports.designer.ratioField')" :options="conditionChoices"
        :model-value="measureField" data-testid="ratio-field" @update:model-value="measureField = $event"
      />
      <q-btn outline no-caps :label="t('reports.designer.addMeasure')" :disable="!canAddMeasure" data-testid="measure-add" @click="add" />
    </div>

    <template v-if="canLayout">
      <q-separator />
      <div class="text-subtitle2">{{ t('reports.designer.layout.title') }}</div>
      <q-toggle dense :model-value="!!s.layout" :label="t('reports.designer.layout.toggle')" data-testid="layout-toggle" @update:model-value="setLayoutOn(s, $event)" />
      <StepLayout v-if="s.layout" :state="s" :catalog="catalog" :max-lines="maxStatementLines" />
    </template>

    <template v-if="!s.layout && s.groups.length > 0 && s.measures.length > 0">
      <q-separator />
      <div class="text-subtitle2">{{ t('reports.designer.structureTitle') }}</div>
      <q-toggle
        dense :model-value="s.subtotals" :disable="!canSubtotals" :label="t('reports.designer.subtotals')" data-testid="subtotals-toggle"
        @update:model-value="s.subtotals = $event"
      />
      <div class="text-caption text-muted" data-testid="subtotals-hint">{{ canSubtotals ? t('reports.designer.subtotalsHint') : t('reports.designer.subtotalsNeedTwoGroups') }}</div>
      <q-toggle dense :model-value="topNOn" :label="t('reports.designer.topN')" data-testid="topn-toggle" @update:model-value="toggleTopN" />
      <div v-if="s.topN" class="column q-gutter-y-sm q-ml-md" data-testid="topn-block">
        <div class="row q-col-gutter-sm">
          <q-input
            v-model.number="s.topN.n" type="number" min="1" :max="maxTopN" dense outlined class="col-12 col-sm-3" :label="t('reports.designer.topNN')"
            :hint="maxTopN ? t('reports.designer.topNMax', { max: maxTopN }) : undefined" data-testid="topn-n"
          />
          <q-select
            v-model="s.topN.by" dense outlined emit-value map-options class="col-12 col-sm-5" :label="t('reports.designer.topNBy')" :options="topNMeasures"
            data-testid="topn-by"
          />
          <q-select
            v-model="s.topN.desc" dense outlined emit-value map-options class="col-12 col-sm-4" :label="t('reports.designer.topNOrder')"
            :options="[{ value: true, label: t('reports.designer.topNDesc') }, { value: false, label: t('reports.designer.topNAsc') }]" data-testid="topn-order"
          />
        </div>
        <q-select
          v-model="s.topN.scope" dense outlined emit-value map-options :label="t('reports.designer.topNScope')" :options="topNScopes" data-testid="topn-scope"
        />
        <q-toggle v-model="s.topN.others" dense :disable="!!othersReason" :label="t('reports.designer.topNOthers')" data-testid="topn-others" />
        <div v-if="othersReason" class="text-caption text-muted" data-testid="topn-others-reason">{{ othersReason }}</div>
        <div class="text-caption text-muted">{{ t('reports.designer.topNHint') }}</div>
      </div>
    </template>

    <div v-if="unavailable.sort.length" data-testid="sort-unavailable">
      <div class="text-subtitle2 text-negative">{{ t('reports.designer.unavailableSort') }}</div>
      <div v-for="i in unavailable.sort" :key="i" class="row items-center">
        <span class="text-negative">{{ s.sort[i]!.key }}{{ t('reports.unavailableMark') }}</span>
        <q-btn flat dense no-caps color="primary" :label="t('reports.designer.remove')" :data-testid="`sort-remove-${i}`" @click="s.sort.splice(i, 1)" />
      </div>
    </div>
  </div>
</template>
