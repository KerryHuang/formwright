<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import type { ModuleCatalog, ReportFieldRef, ReportLine } from 'src/domain/dynamic/report-types';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { findEntry, listFields, refKey } from '../report-catalog';
import { addLine, layoutColumnConflict, moveLine, operatorsOf, type DesignerState } from './designer-state';
import FilterRow from './FilterRow.vue';

/** 列結構（損益表式）的編輯：欄分組與列清單（s3b4 §8）。列卡片一張一列，窄螢幕上直向排。 */
const props = defineProps<{ state: DesignerState; catalog: ModuleCatalog; maxLines: number | null }>();
const { t, locale } = useI18n();
const s = props.state;
const entries = computed(() => listFields(props.catalog, s.child, t('reports.titleField')));
const choice = (e: { ref: ReportFieldRef; label: string }) => ({ value: refKey(e.ref), label: e.label });
const columnChoices = computed(() => [{ value: '', label: t('reports.designer.layout.noColumnGroup') }, ...entries.value.filter((e) => e.field.canGroup).map(choice)]);
const valueChoices = computed(() => [{ value: '', label: t('reports.designer.layout.sameField') }, ...entries.value.filter((e) => e.field.canSum).map(choice)]);
const expandChoices = computed(() => [{ value: '', label: t('reports.designer.layout.noExpand') }, ...entries.value.filter((e) => e.field.canGroup).map(choice)]);
const conditionChoices = computed(() => entries.value.filter((e) => operatorsOf(e.field).length > 0).map(choice));
/** 欄分組多一種帳齡分段（依日期距今天數分段，界線由設計者填，s3c5 K-06）。 */
const BUCKETS = ['day', 'week', 'month', 'quarter', 'year', 'age'];
const bucketOptions = computed(() => [{ value: '', label: t('reports.designer.bucket.none') }, ...BUCKETS.map((b) => ({ value: b, label: t(`reports.designer.bucket.${b}`) }))]);
const conflict = computed(() => layoutColumnConflict(s));
const lines = computed(() => s.layout?.lines ?? []);
const full = computed(() => props.maxLines !== null && lines.value.length >= props.maxLines);
const refOf = (key: string | null) => entries.value.find((e) => refKey(e.ref) === key);

const colEntry = computed(() => findEntry(entries.value, s.layout?.columnGroup?.field));
function setColumn(key: string) {
  const e = refOf(key);
  s.layout!.columnGroup = e ? { field: e.ref, bucket: e.field.isDate ? 'month' : null } : null;
}
function setBucket(bucket: string | null) {
  const col = s.layout!.columnGroup!;
  col.bucket = bucket || null;
  // 界線只跟著帳齡分段：換成其他分桶時拿掉（後端不收）；選帳齡分段時由設計者填界線（不預設，空白時後端擋下並說明）
  if (col.bucket === 'age') col.ageBreaks = col.ageBreaks ?? [];
  else delete col.ageBreaks;
}
const ageBreaksText = computed(() => (s.layout?.columnGroup?.ageBreaks ?? []).join(','));
function setAgeBreaks(v: string | number | null) {
  s.layout!.columnGroup!.ageBreaks = String(v ?? '').split(/[,，\s]+/).filter((x) => x !== '').map(Number);
}
const idHint = (l: ReportLine) => t('reports.designer.layout.idHint', { id: l.id, ref: '{' + l.id + '}' });
const labelText = (l: ReportLine) => resolveI18n(l.label, locale.value);
function setLabel(l: ReportLine, v: string | number | null) {
  l.label = { ...l.label, [locale.value]: String(v ?? '') };
  if (!l.label['zh-TW']) l.label['zh-TW'] = String(v ?? '');
}
function setValueField(l: ReportLine, key: string) { l.valueField = refOf(key)?.ref ?? null; }
function setExpand(l: ReportLine, key: string) {
  const e = refOf(key);
  l.expand = e ? { field: e.ref, hideZero: l.expand?.hideZero ?? true } : null;
}
function addFilter(l: ReportLine, key: string | null) {
  const e = refOf(key);
  if (e) (l.filters ??= []).push({ field: e.ref, op: operatorsOf(e.field)[0]!, value: undefined });
}
const setType = (l: ReportLine, type: ReportLine['type']) => {
  l.type = type;
  if (type !== 'data') { l.filters = null; l.valueField = null; l.expand = null; l.negate = false; }
  if (type !== 'formula') l.expression = null; else l.expression ??= '';
};
const typeOptions = computed(() => ['heading', 'data', 'formula'].map((k) => ({ value: k, label: t(`reports.designer.layout.type.${k}`) })));
const formatOptions = computed(() => ['number', 'percent'].map((k) => ({ value: k, label: t(`reports.designer.layout.format.${k}`) })));
const indentOptions = [0, 1, 2, 3].map((n) => ({ value: n, label: String(n) }));
const decimalOptions = computed(() => [
  { value: null, label: t('reports.designer.decimalsDefault') },
  ...Array.from({ length: (props.catalog.maxDecimals ?? 0) + 1 }, (_, n) => ({ value: n, label: String(n) })),
]);
</script>

<template>
  <div class="column q-gutter-y-sm" data-testid="layout-editor">
    <div class="text-caption text-muted">{{ t('reports.designer.layout.hint') }}</div>
    <div class="row q-col-gutter-sm">
      <q-select
        dense outlined emit-value map-options class="col-12 col-sm-6" :label="t('reports.designer.layout.columnGroup')" :options="columnChoices"
        :model-value="s.layout!.columnGroup ? refKey(s.layout!.columnGroup.field) : ''" data-testid="layout-column" @update:model-value="setColumn"
      />
      <q-select
        v-if="s.layout!.columnGroup && colEntry?.field.isDate" dense outlined emit-value map-options class="col-12 col-sm-3" :label="t('reports.designer.layout.bucket')"
        :options="bucketOptions" :model-value="s.layout!.columnGroup.bucket ?? ''" data-testid="layout-bucket" @update:model-value="setBucket"
      />
      <q-input
        v-if="s.layout!.columnGroup?.bucket === 'age'" dense outlined class="col-12 col-sm-3" :label="t('reports.designer.layout.ageBreaks')"
        :model-value="ageBreaksText" data-testid="layout-age-breaks" @update:model-value="setAgeBreaks"
      />
    </div>
    <div v-if="conflict" class="text-caption text-negative" data-testid="layout-conflict">{{ t(`reports.designer.layout.conflict.${conflict}`) }}</div>

    <q-card v-for="(l, i) in lines" :key="l.id" flat bordered class="q-pa-sm" :data-testid="`layout-line-${i}`">
      <div class="row items-center q-col-gutter-sm">
        <q-input dense outlined class="col-12 col-sm" :label="t('reports.designer.layout.label')" :model-value="labelText(l)" :data-testid="`layout-line-label-${i}`" @update:model-value="setLabel(l, $event)" />
        <q-select
          dense outlined emit-value map-options class="col-6 col-sm-3" :label="t('reports.designer.layout.typeLabel')" :options="typeOptions" :model-value="l.type"
          :data-testid="`layout-line-type-${i}`" @update:model-value="setType(l, $event)"
        />
        <div class="col-6 col-sm-auto row no-wrap items-center">
          <q-btn flat dense round icon="arrow_upward" :disable="i === 0" :aria-label="t('reports.designer.layout.up')" :data-testid="`layout-line-up-${i}`" @click="moveLine(s, i, -1)" />
          <q-btn flat dense round icon="arrow_downward" :disable="i === lines.length - 1" :aria-label="t('reports.designer.layout.down')" :data-testid="`layout-line-down-${i}`" @click="moveLine(s, i, 1)" />
          <q-btn flat dense round icon="close" :aria-label="t('reports.designer.remove')" :data-testid="`layout-line-remove-${i}`" @click="s.layout!.lines.splice(i, 1)" />
        </div>
      </div>
      <div class="text-caption text-muted q-mt-xs">{{ idHint(l) }}</div>
      <div v-if="l.type !== 'heading'" class="row q-col-gutter-sm q-mt-none">
        <q-select
          dense outlined emit-value map-options class="col-6 col-sm-3" :label="t('reports.designer.layout.formatLabel')" :options="formatOptions" :model-value="l.format"
          :data-testid="`layout-line-format-${i}`" @update:model-value="l.format = $event"
        />
        <q-select
          dense outlined emit-value map-options class="col-6 col-sm-3" :label="t('reports.designer.decimals')" :options="decimalOptions" :model-value="l.decimals ?? null"
          :data-testid="`layout-line-decimals-${i}`" @update:model-value="l.decimals = $event"
        />
      </div>
      <div class="row q-col-gutter-sm items-center">
        <q-select
          dense outlined emit-value map-options class="col-6 col-sm-3" :label="t('reports.designer.layout.indent')" :options="indentOptions" :model-value="l.indent"
          :data-testid="`layout-line-indent-${i}`" @update:model-value="l.indent = $event"
        />
        <q-toggle v-model="l.bold" dense class="col-6 col-sm-auto" :label="t('reports.designer.layout.bold')" :data-testid="`layout-line-bold-${i}`" />
        <q-toggle v-if="l.type === 'data'" v-model="l.negate" dense class="col-12 col-sm-auto" :label="t('reports.designer.layout.negate')" :data-testid="`layout-line-negate-${i}`" />
      </div>
      <q-input
        v-if="l.type === 'formula'" v-model="l.expression" dense outlined class="q-mt-sm" :label="t('reports.designer.layout.expression')"
        :hint="t('reports.designer.layout.expressionHint', { example: '{l1} - {l2}、{l3} / {l1}' })" :data-testid="`layout-line-expression-${i}`"
      />
      <template v-if="l.type === 'data'">
        <FilterRow
          v-for="(f, j) in l.filters ?? []" :key="j" class="q-mt-sm" :filter="f" :entries="entries" :tid="`layout-line-${i}-filter-${j}`" @remove="l.filters!.splice(j, 1)"
        />
        <q-select
          dense outlined emit-value map-options class="q-mt-sm" :label="t('reports.designer.layout.addFilter')" :options="conditionChoices" :model-value="null"
          :data-testid="`layout-line-filter-add-${i}`" @update:model-value="addFilter(l, $event)"
        />
        <div class="row q-col-gutter-sm q-mt-none">
          <q-select
            dense outlined emit-value map-options class="col-12 col-sm-6" :label="t('reports.designer.layout.valueField')" :options="valueChoices"
            :model-value="l.valueField ? refKey(l.valueField) : ''" :data-testid="`layout-line-value-${i}`" @update:model-value="setValueField(l, $event)"
          />
          <q-select
            dense outlined emit-value map-options class="col-12 col-sm-6" :label="t('reports.designer.layout.expand')" :options="expandChoices"
            :model-value="l.expand ? refKey(l.expand.field) : ''" :data-testid="`layout-line-expand-${i}`" @update:model-value="setExpand(l, $event)"
          />
        </div>
        <q-toggle v-if="l.expand" v-model="l.expand.hideZero" dense :label="t('reports.designer.layout.hideZero')" :data-testid="`layout-line-hidezero-${i}`" />
      </template>
    </q-card>

    <div class="row q-gutter-sm">
      <q-btn outline no-caps :disable="full" :label="t('reports.designer.layout.addHeading')" data-testid="layout-add-heading" @click="addLine(s, 'heading', { 'zh-TW': '' })" />
      <q-btn outline no-caps :disable="full" :label="t('reports.designer.layout.addData')" data-testid="layout-add-data" @click="addLine(s, 'data', { 'zh-TW': '' })" />
      <q-btn outline no-caps :disable="full" :label="t('reports.designer.layout.addFormula')" data-testid="layout-add-formula" @click="addLine(s, 'formula', { 'zh-TW': '' })" />
    </div>
    <div v-if="maxLines !== null" class="text-caption text-muted" data-testid="layout-count">{{ t('reports.designer.layout.count', { n: lines.length, max: maxLines }) }}</div>
  </div>
</template>
