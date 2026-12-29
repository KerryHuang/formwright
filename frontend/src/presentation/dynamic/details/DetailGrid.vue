<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, nextTick, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import InlineEditableDataTable from 'src/components/framework/InlineEditableDataTable.vue';
import { useAvailabilityHints, useAvailableLookup } from 'src/application/dynamic/queries/availability-queries';
import { allocatedSum, hintDims } from 'src/domain/dynamic/availability';
import { defaultChainPatch } from 'src/domain/dynamic/default-chain';
import { derivedLocks, fillPatch, fillReferenceInfos, lockedFillKeys } from 'src/domain/dynamic/fill';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { sameValue } from 'src/domain/dynamic/same-value';
import type { DynamicRecord, LightItem, SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import { fieldTypeRegistry, linePickMatchProps, parentPickerProps } from 'src/presentation/dynamic/field-type-registry';
import { referenceView } from 'src/presentation/dynamic/reference-display';
import StatusChip from 'src/presentation/dynamic/components/StatusChip.vue';
import { expiryChipOf } from 'src/presentation/dynamic/status-chip';
import { isNumericField } from 'src/presentation/dynamic/numeric-field';
import type { RuleState } from 'src/domain/dynamic/rule-engine';
import { isWritable } from 'src/presentation/dynamic/rule-state';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { minWidthOf, secondaryKeys } from './detail-columns';
import { clearRowChildren, newRowState, notifyParentCleared, rowRuleState, type DetailRowState } from './detail-rows';
import { applyPreview, useRowPreview } from './use-row-preview';
import LineMultiPickDialog from './LineMultiPickDialog.vue';
import type { LineOptionItem } from 'src/domain/dynamic/types';

const props = defineProps<{
  detail: SchemaDetail;
  modelValue: DetailRowState[];
  readonly: boolean;
  /** 單據已記帳（事實鎖，s2e §4.13）：整個明細唯讀，只有伺服器開放手記的履約格子（manualTraceFields）可以改。 */
  manualOnly?: boolean;
  /** Row uid -> field key (`_record` for the row) -> message. */
  errors: Map<string, Record<string, string>>;
  /** The header form's current values and fields, for parent-default columns of a new row. */
  headerValues?: Record<string, unknown>;
  headerFields?: SchemaField[];
  /** 子表（s2g5 C-05）有錯誤的列（伺服器或用戶端驗證），列上標示、手機卡片展開。 */
  subHasError?: (uid: string) => boolean;
  /** 放在對話框裡時的容器寬度（px），表格據此決定是否改卡片。 */
  containerWidth?: number;
  /** 上次掛著時試算被拒的列（uid → 說明），子表抽屜關掉再開時接著顯示。 */
  initialDenied?: Map<string, string>;
}>();
const emit = defineEmits<{
  'update:modelValue': [rows: DetailRowState[]]; 'edit-cell': [uid: string, fieldKey: string];
  /** 開這一列的子表分配抽屜。 */
  'open-sub': [uid: string, subKey: string];
  /** 列預覽回的逐列小數位：表單送出前的檢查要用同一份。 */
  scales: [scales: Map<string, Record<string, number>>];
  /** 試算被拒的列變了。 */
  denied: [denied: Map<string, string>];
}>();
const { t, locale } = useI18n();
const $q = useQuasar();

const fields = computed(() => props.detail.fields.filter((f) => f.key !== props.detail.parentFieldKey));
/** 任何一列有伺服器開放手動登記的履約欄位：要輸入，放不下時也留在表格。 */
const manualKeys = computed(() => new Set(props.modelValue.flatMap((r) => r.manualTraceFields ?? [])));
const secondary = computed(() => secondaryKeys(fields.value, manualKeys.value));
const columns = computed(() => fields.value.map((f) => ({
  name: f.key, label: `${resolveI18n(f.label, locale.value)}${f.config.required ? ' *' : ''}`, ...(isNumericField(f) && { align: 'right' as const }),
  minWidth: minWidthOf(f), secondary: secondary.value.has(f.key),
})));
const visibleRows = computed(() => props.modelValue.filter((r) => !r.deleted));
const states = computed(() => new Map(visibleRows.value.map((r) => [r.uid, rowRuleState(props.detail, r)])));
const stateOf = (r: DetailRowState) => states.value.get(r.uid)!;
const rowLocked = (r: DetailRowState) => props.readonly || stateOf(r).readOnlyAll;
const lockedKeys = computed(() => lockedFillKeys(fields.value));
/** 追溯欄位有值時，它帶入的欄位鎖住（同表頭）：欄位 key → 追溯欄位名稱。 */
const derivedOf = (r: DetailRowState) => derivedLocks(fields.value, r.values);
const hiddenCell = (f: SchemaField, r: DetailRowState) => stateOf(r).hidden.has(f.id);
/** A fulfillment cell the server opened for manual entry (manualTraceFields); rules can still lock the row or the cell. */
const manualCell = (f: SchemaField, r: DetailRowState, state: RuleState) =>
  !!r.manualTraceFields?.includes(f.key) && !state.readOnlyAll && !state.readOnly.has(f.id);

/** 帶值鏈裡有查表項的欄位只能由伺服器求值（走列試算）；其餘的鏈在前端預覽。 */
const hasLookupLink = (f: SchemaField) => !!f.config.defaultChain?.some((l) => l.lookup || l.flaggedFieldId || l.when);
/** 走伺服器試算的整條鏈引用的本列欄位：查表項的條件，加上一般項的參照。 */
const lookupChainKeys = computed(() => fields.value.filter(hasLookupLink).flatMap((f) => f.config.defaultChain!.flatMap(({ lookup, refFieldId, parent, flaggedFieldId, when }) => [
  when && !when.parent ? when.fieldId : null,   // 條件（s3c K-08）的本列欄位改了也試算
  ...(!lookup
    ? [parent || flaggedFieldId ? null : refFieldId]
    : [
      ...lookup.match.filter((m) => !m.eqParent).map((m) => m.eqFieldId),
      lookup.date && !lookup.date.parent ? lookup.date.onOrBeforeFieldId : null,
      lookup.baseline ? lookup.baseline.refFieldId ?? lookup.baseline.fieldId : null,
      lookup.baseline?.onFieldId,
    ]),
])).filter((id): id is number => !!id).map((id) => `f_${id}`));
/** 查表帶值、候選條件、小數位或追溯推得會用到的欄位改了就試算：參照（品項、單位）與數量、單價這些依列而定的欄位。 */
const previewTriggers = computed(() => {
  const keys = new Set(lookupChainKeys.value);
  // 可手選的追溯欄位：試算回推得的欄位（s3c5 走查必修 B），畫面的驗證規則才拿得到它們的值
  for (const f of fields.value) if (f.reference?.linePick) keys.add(f.key);
  if (!fields.value.some((f) => f.config.scaleFrom || f.config.lookup || f.config.perUnitOfFieldId)) return keys;
  for (const f of fields.value) if (f.type === 'reference' || f.config.scaleFrom || f.config.perUnitOfFieldId) keys.add(f.key);
  return keys;
});
const { preview, scales, denied } = useRowPreview(
  computed(() => props.detail.moduleKey), computed(() => props.headerValues ?? {}),
  (uid, result) => {
    emit('scales', scales.value);
    const row = props.modelValue.find((x) => x.uid === uid);
    if (!row) return;
    const next = applyPreview(row, result);
    if (next !== row) emit('update:modelValue', props.modelValue.map((x) => (x.uid === uid ? next : x)));
  },
  props.initialDenied,
);
watch(denied, (d) => emit('denied', d));
async function previewLater(uid: string) {
  await nextTick();   // 等 v-model 回到 props
  const row = props.modelValue.find((x) => x.uid === uid);
  if (row) preview(row);
}

/** Field key -> value -> title of references picked in this grid (the row's stored info only covers saved and filled values). */
const pickedTitles = ref<Record<string, Record<string, string>>>({});
function onPicked(key: string, item: LightItem) {
  pickedTitles.value = { ...pickedTitles.value, [key]: { ...pickedTitles.value[key], [item.key]: item.title } };
}

/** A parent-filtered cell reads its parent from the same row, or from the header form. */
function parentValueOf(f: SchemaField, r: DetailRowState) {
  const p = f.reference?.parent;
  if (!p) return undefined;
  return p.scope === 'header' ? props.headerValues?.[p.field] : r.values[p.field];
}

/** The row after `changed` cells took new values: dependent cells are emptied and reported. */
function afterChange(row: DetailRowState, changed: string[]) {
  const result = clearRowChildren(props.detail, row, changed);
  for (const key of Object.keys(result.patch)) emit('edit-cell', row.uid, key);
  notifyParentCleared($q.notify, result.cleared, locale.value, t);
  return result.row;
}

// Same binding as DynamicField, per row: the header row carries the labels.
function cellProps(f: SchemaField, r: DetailRowState) {
  const state = stateOf(r);
  const scale = scales.value.get(r.uid)?.[f.key];
  const base = fieldTypeRegistry[f.type].props(scale === undefined ? f : { ...f, config: { ...f.config, scale } }, locale.value);
  const options = base.options as { value: string }[] | undefined;
  const allowed = state.allowedOptions.get(f.id);
  return {
    ...base,
    label: '',
    // Per row (rules can require it); the column header marks only config.required.
    required: !props.readonly && state.required.has(f.id) && isWritable(f, state),
    readonly: props.manualOnly ? !manualCell(f, r, state)
      : props.readonly || (!manualCell(f, r, state) && (!isWritable(f, state) || lockedKeys.value.has(f.key) || derivedOf(r).has(f.key))),
    ...(f.type === 'reference' && {
      reference: r.references?.[f.key], knownTitles: pickedTitles.value[f.key],
      ...parentPickerProps(f, parentValueOf(f, r), locale.value, t),
      ...linePickMatchProps(f, r.values, props.headerValues, locale.value, t),
    }),
    ...(options && allowed && { options: options.filter((o) => allowed.has(o.value)) }),
    error: props.errors.get(r.uid)?.[f.key],
    // 容許比例空白時退回轉換設定的比例（s2f §8.3，伺服器算好放在 schema）：窄欄只顯示精簡一行，滑過看完整說明
    // 有錯誤時錯誤取代提示，完整換行顯示，不套單行省略也不帶退回說明的 title
    ...(f.toleranceFallbackPercent !== undefined && (r.values[f.key] ?? '') === '' && !props.errors.get(r.uid)?.[f.key] && {
      hint: t('docflow.tolerance.fallbackShort', { p: f.toleranceFallbackPercent }),
      title: t('docflow.tolerance.fallbackHint', { p: f.toleranceFallbackPercent }),
      class: 'tolerance-fallback',
    }),
  };
}

const labelOf = (key: string) => {
  const f = fields.value.find((x) => x.key === key);
  return f ? resolveI18n(f.label, locale.value) : key;
};
// Errors no cell shows: the row's own, those on a rule-hidden cell, and a refused preview.
function rowLines(r: DetailRowState): string[] {
  const refused = denied.value.get(r.uid);
  const lines = Object.entries(props.errors.get(r.uid) ?? {}).flatMap(([key, msg]) => {
    if (key === '_record') return [msg];
    const f = fields.value.find((x) => x.key === key);
    return f && hiddenCell(f, r) ? [`${labelOf(key)}：${msg}`] : [];
  });
  return refused && !lines.includes(refused) ? [...lines, refused] : lines;
}
/** Collapsed card on a phone: the first two non-empty values this row shows. */
function summaryOf(r: DetailRowState) {
  return fields.value.filter((f) => !hiddenCell(f, r)).map((f) => summaryText(f, r)).filter(Boolean).slice(0, 2).join(' · ');
}
function summaryText(f: SchemaField, r: DetailRowState) {
  const value = r.values[f.key];
  if (f.type !== 'reference' || value === null || value === undefined) return fieldTypeRegistry[f.type].format(value, f, locale.value);
  // The stored info may describe the value the user has since replaced.
  if (r.references?.[f.key]?.key === String(value)) return referenceView(r as unknown as DynamicRecord, f, t)!.text;
  return pickedTitles.value[f.key]?.[String(value)] ?? String(value);
}
const hasError = (r: DetailRowState) => Object.keys(props.errors.get(r.uid) ?? {}).length > 0 || denied.value.has(r.uid) || !!props.subHasError?.(r.uid);

/** 子表（s2g5 C-05）：每列一顆按鈕開抽屜；有分配描述時顯示「已分配 n／應分配」，不相等時標示。數字是畫面上的子表列合計，存檔時以伺服器彙總為準。 */
const subs = computed(() => props.detail.details ?? []);
/** 操作欄大約的寬度（px）：有子表按鈕或效期標籤時較寬，選版面用。 */
const actionsWidth = computed(() => (subs.value.length || visibleRows.value.some((r) => r.dueState) ? 120 : 62));
const hasCellError = (r: DetailRowState, key: string) => !!props.errors.get(r.uid)?.[key];
function allocation(r: DetailRowState, sub: SchemaDetail) {
  const a = sub.allocation;
  if (!a) return null;
  const n = allocatedSum(r.sub?.[sub.moduleKey], a.qtyFieldKey);
  const raw = a.needFieldKey ? r.values[a.needFieldKey] : undefined;
  const need = raw === null || raw === undefined || raw === '' || !Number.isFinite(Number(raw)) ? null : Number(raw);
  return {
    text: need === null ? t('dynamic.subLines.allocatedOnly', { n }) : t('dynamic.subLines.allocated', { n, total: need }),
    short: need !== null && n !== need,
  };
}
const expiryChip = (r: DetailRowState) => expiryChipOf(r.dueState, t);
const cellHidden = (r: DetailRowState, key: string) => fields.value.some((f) => f.key === key && hiddenCell(f, r));

// Errors on rows the user deleted (e.g. a locked row) have no row to sit on.
const deletedLines = computed(() => props.modelValue.filter((r) => r.deleted).flatMap((r) =>
  Object.entries(props.errors.get(r.uid) ?? {}).map(([key, msg]) => (key === '_record' ? msg : `${labelOf(key)}：${msg}`))));

function setCell(r: DetailRowState, key: string, value: unknown) {
  const same = sameValue(r.values[key], value);
  const next: DetailRowState = { ...r, values: { ...r.values, [key]: value }, ...(!same && { touched: [...new Set([...(r.touched ?? []), key])] }) };
  // 使用者動手改的格子不再算自動帶入（改回和自動值相同也一樣）：存檔照送、之後換參照也不重算
  if (r.chained && key in r.chained) {
    const { [key]: _manual, ...rest } = r.chained;
    next.chained = rest;
  }
  emit('update:modelValue', props.modelValue.map((x) => (x.uid === r.uid ? (same ? next : afterChange(next, [key])) : x)));
  emit('edit-cell', r.uid, key);
  if (!same && previewTriggers.value.has(key)) void previewLater(r.uid);
  const f = fields.value.find((x) => x.key === key);
  if (f?.type === 'reference' && f.reference?.kind === 'module' && f.config.fill?.map.length) void fillRow(r.uid, f, value ?? null);
  if (f && chainFields.value.some((c) => c.config.defaultChain!.some((l) => !l.parent && l.refFieldId === f.id))) void chainRow(r.uid);
}

const chainFields = computed(() => fields.value.filter((f) => f.config.defaultChain?.length && !hasLookupLink(f)));
/**
 * 帶值鏈預覽（s2f §8.1）：新增列、本列鏈上的參照改了時，依序讀來源記錄取第一個有值的帶入；$parent 從表頭目前值取。
 * 讀不到的來源（沒權限、已刪）當空值；存檔時由伺服器重算。
 */
async function chainRow(uid: string) {
  await nextTick();   // 新增列剛 emit，等 v-model 回到 props
  const start = props.modelValue.find((x) => x.uid === uid);
  if (!start || !chainFields.value.length) return;
  const cache = new Map<number, Promise<DynamicRecord | undefined>>();
  const source = (id: unknown) => {
    const n = Number(id);
    if (id === null || id === undefined || id === '' || !Number.isFinite(n)) return Promise.resolve(undefined);
    if (!cache.has(n)) cache.set(n, dynamicApi.getRecord(n).catch(() => undefined));
    return cache.get(n)!;
  };
  const refOf = (refFieldId: number, parent: boolean) => (parent ? props.headerValues : start.values)?.[`f_${refFieldId}`];
  const candidates = await Promise.all(chainFields.value.map((f) => Promise.all(f.config.defaultChain!.map(
    async (l) => (await source(refOf(l.refFieldId, l.parent)))?.values[`f_${l.fieldId}`] ?? null))));
  await nextTick();
  const row = props.modelValue.find((x) => x.uid === uid);
  // 讀來源時使用者又改了鏈上的參照：放棄這次結果（下一次 setCell 會再算）
  if (!row || chainFields.value.some((f) => f.config.defaultChain!.some((l) => !l.parent && !sameValue(row.values[`f_${l.refFieldId}`], start.values[`f_${l.refFieldId}`])))) return;
  const patch = Object.assign({}, ...chainFields.value.map((f, i) => defaultChainPatch(f.key, candidates[i]!, row.values, row.original, row.chained))) as Record<string, unknown>;
  const changed = Object.keys(patch).filter((k) => !sameValue(row.values[k], patch[k]));
  const chained = { ...row.chained, ...patch };   // 記下自動帶入的值：之後沒手改就照鏈重算、存檔不送
  if (!changed.length) {
    if (Object.keys(patch).length) emit('update:modelValue', props.modelValue.map((x) => (x.uid === uid ? { ...row, chained } : x)));
    return;
  }
  const next = { ...afterChange({ ...row, values: { ...row.values, ...patch } }, changed), chained };
  emit('update:modelValue', props.modelValue.map((x) => (x.uid === uid ? next : x)));
}

/** Picking (or clearing) the reference copies the picked record's values into the row (a preview; the server recomputes on save). */
async function fillRow(uid: string, f: SchemaField, value: unknown) {
  let source: DynamicRecord | undefined;
  if (value !== null) {
    try { source = await dynamicApi.getRecord(Number(value)); } catch { return; }
  }
  await nextTick();
  const row = props.modelValue.find((x) => x.uid === uid);
  if (!row || (row.values[f.key] ?? null) !== value) return; // the user changed it again while loading
  const fill = f.config.fill!;
  const patch = fillPatch(fill, source?.values, row.values, row.original);
  const changed = Object.keys(patch).filter((k) => JSON.stringify(row.values[k] ?? null) !== JSON.stringify(patch[k] ?? null));
  // 依單位換算的單價：帶入的只是預覽，記成自動值（試算與存檔都不送），由伺服器依這一列的單位換算
  const auto = Object.fromEntries(Object.entries(patch).filter(([key]) => fields.value.some((x) => x.key === key && x.config.perUnitOfFieldId)));
  const filled = {
    ...row, values: { ...row.values, ...patch }, references: { ...row.references, ...fillReferenceInfos(fill, patch, source?.references) },
    ...(Object.keys(auto).length && { chained: { ...row.chained, ...auto } }),
  };
  const after = changed.length ? afterChange(filled, changed) : filled;
  emit('update:modelValue', props.modelValue.map((x) => (x.uid === uid ? after : x)));
  if (previewTriggers.value.size) void previewLater(uid);
}
function addRow() {
  const row = newRowState(props.detail, props.headerValues, props.headerFields);
  emit('update:modelValue', [...props.modelValue, row]);
  if (chainFields.value.length) void chainRow(row.uid);
  if (fields.value.some(hasLookupLink)) void previewLater(row.uid);
}
/**
 * 可用量提示（s2g4 §8.3）：明細是佔用效果的對象時，品項格下顯示「可用 n 單位」，指定到更細的維度（倉）再加上那一層的量。
 * 數字一律取自可用量 API，不在前端算；只在可編輯時顯示。
 */
const hints = useAvailabilityHints(() => props.detail.moduleKey, () => !props.readonly);
const { lookup } = useAvailableLookup();
function availabilityHint(f: SchemaField, r: DetailRowState): string | null {
  for (const h of hints.data.value ?? []) {
    if (h.dims[0]?.side !== 'line' || h.dims[0].fieldKey !== f.key) continue;
    const dims = hintDims(h, r.values, props.headerValues);
    if (!dims) continue;
    const top = lookup(h.allocationModuleKey, [dims[0]!]);
    if (top?.available === null || top?.available === undefined) return null;
    const unit = top.unit ?? '';
    const deep = dims.slice(1).some((d) => d !== null) ? lookup(h.allocationModuleKey, dims) : null;
    // 括號裡是最細那層指定到的記錄名稱（例：某個倉），看不到標題比照可用量報表（D-58）
    const dim = deep?.dims?.[dims.findLastIndex((d) => d !== null)];
    // 空白標題（記錄沒填標題欄）用 #Id 代替，不留空括號
    const title = dim?.title === '' ? `#${dim.id}` : dim?.title;
    return deep?.available !== null && deep?.available !== undefined
      ? t('ledger.availableWithin', { n: top.available, unit, dim: title ?? t('dynamic.reference.restricted'), m: deep.available })
      : t('ledger.available', { n: top.available, unit });
  }
  return null;
}

/** 帶入的參照（例如分配抽屜的建議）也照挑選時的 fill 帶值預覽：存檔前就看得到被鎖定帶入的欄位。 */
function refill(uid: string, key: string) {
  const f = fields.value.find((x) => x.key === key);
  const row = props.modelValue.find((x) => x.uid === uid);
  if (row && f?.type === 'reference' && f.reference?.kind === 'module' && f.config.fill?.map.length) void fillRow(uid, f, row.values[key] ?? null);
}
defineExpose({ refill });

/**
 * 可手選追溯一次多選（s3c K-07）：明細上方一顆「從…帶入」，挑選器帶本單的 match 值；每挑一列建一筆明細，
 * 追溯欄位填來源列、defaults 帶入可改的預設值，其餘照新增列（帶值鏈、試算）。
 */
const multiFields = computed(() => props.readonly || props.manualOnly ? [] : fields.value.filter((f) => f.reference?.pick?.multiple && f.reference.pickUrl));
const multiOpen = ref(false);
const multiField = ref<SchemaField | null>(null);
const multiUrl = computed(() => {
  const f = multiField.value;
  return f ? linePickMatchProps(f, {}, props.headerValues, locale.value, t) : {};
});
const multiExcluded = computed(() => (multiField.value
  ? visibleRows.value.map((r) => r.values[multiField.value!.key]).filter((v) => v !== null && v !== undefined && v !== '').map(String)
  : []));
function openMulti(f: SchemaField) {
  multiField.value = f;
  const blocked = linePickMatchProps(f, {}, props.headerValues, locale.value, t).blocked;
  if (blocked) { $q.notify({ type: 'warning', message: blocked }); return; }
  multiOpen.value = true;
}
function onMultiPick(items: LineOptionItem[]) {
  const f = multiField.value;
  if (!f || !items.length) return;
  const added = items.map((item) => {
    const row = newRowState(props.detail, props.headerValues, props.headerFields);
    onPicked(f.key, { key: item.id, title: item.label });
    const defaults = Object.fromEntries(Object.entries(item.defaults ?? {}).filter(([key]) => fields.value.some((x) => x.key === key)));
    return { ...row, values: { ...row.values, ...defaults, [f.key]: Number(item.id) }, touched: [f.key, ...Object.keys(defaults)] };
  });
  emit('update:modelValue', [...props.modelValue, ...added]);
  $q.notify({ type: 'positive', message: t('dynamic.linePick.added', { n: added.length }) });
  for (const row of added) {
    if (chainFields.value.length) void chainRow(row.uid);
    if (previewTriggers.value.size) void previewLater(row.uid);
  }
}

const removeRow = (r: DetailRowState) => emit('update:modelValue', r.id === undefined
  ? props.modelValue.filter((x) => x.uid !== r.uid)
  : props.modelValue.map((x) => (x.uid === r.uid ? { ...x, deleted: true } : x)));
</script>

<template>
  <div>
    <div class="text-subtitle1 q-mb-sm">{{ resolveI18n(detail.name, locale) }}</div>
    <div v-if="multiFields.length" class="row q-gutter-sm q-mb-sm">
      <q-btn
        v-for="f in multiFields" :key="f.key" outline no-caps color="primary" icon="playlist_add"
        :label="t('dynamic.linePick.open', { source: resolveI18n(f.label, locale) })" :data-testid="`line-pick-open-${f.key}`" @click="openMulti(f)"
      />
    </div>
    <LineMultiPickDialog
      v-if="multiField && multiUrl.lightUrl" v-model="multiOpen" :url="multiUrl.lightUrl" :source="resolveI18n(multiField.label, locale)"
      :excluded="multiExcluded" @pick="onMultiPick"
    />
    <div v-if="deletedLines.length" class="text-negative q-mb-sm" data-testid="detail-error">
      <div v-for="line in deletedLines" :key="line">{{ line }}</div>
    </div>
    <InlineEditableDataTable
      :columns="columns" :rows="visibleRows" :row-key="(r) => r.uid" :readonly="readonly"
      :has-error="hasError" :is-cell-hidden="cellHidden" :container-width="containerWidth"
      :has-cell-error="hasCellError" :actions-width="actionsWidth" @add="addRow"
    >
      <template #summary="{ row }">{{ summaryOf(row) }}</template>
      <template v-for="f in fields" :key="f.key" #[`cell-${f.key}`]="{ row, labelId }">
        <div v-if="hiddenCell(f, row)" data-testid="cell-hidden" />
        <component
          :is="fieldTypeRegistry[f.type].component" v-else v-bind="cellProps(f, row)" :model-value="row.values[f.key]" :aria-labelledby="labelId" :class="{ code: f.type === 'autonumber' }"
          @update:model-value="(v: unknown) => setCell(row, f.key, v)"
          v-on="f.type === 'reference' ? { picked: (item: LightItem) => onPicked(f.key, item) } : {}"
        />
        <div v-if="!hiddenCell(f, row) && derivedOf(row).has(f.key)" class="text-caption text-muted" :data-testid="`derived-hint-${f.key}`">
          {{ t('dynamic.derivedFrom', { field: resolveI18n(derivedOf(row).get(f.key), locale) }) }}
        </div>
        <div v-if="!readonly && !hiddenCell(f, row) && availabilityHint(f, row)" class="text-caption text-muted" :data-testid="`available-hint-${f.key}`">
          {{ availabilityHint(f, row) }}
        </div>
      </template>
      <template #row-actions="{ row }">
        <StatusChip v-if="expiryChip(row)" v-bind="expiryChip(row)!" :data-testid="`expiry-${row.dueState}`" />
        <div v-for="sub in subs" :key="sub.moduleKey" class="sub-line-entry" :data-testid="`sub-entry-${sub.moduleKey}`">
          <q-btn
            flat dense no-caps color="primary" icon="call_split" :label="resolveI18n(sub.name, locale)"
            :data-testid="`open-sub-${sub.moduleKey}`" @click="emit('open-sub', row.uid, sub.moduleKey)"
          />
          <span
            v-if="allocation(row, sub)" class="text-caption" :class="allocation(row, sub)!.short ? 'text-negative text-weight-medium' : 'text-muted'"
            :data-testid="`sub-allocated-${sub.moduleKey}`" :data-short="allocation(row, sub)!.short || undefined"
          >
            <q-icon v-if="allocation(row, sub)!.short" name="warning" aria-hidden="true" />
            {{ allocation(row, sub)!.text }}
          </span>
          <div v-if="subHasError?.(row.uid)" class="text-negative text-caption" data-testid="sub-error">{{ t('dynamic.subLines.hasError') }}</div>
        </div>
        <q-btn
          v-if="!rowLocked(row)" flat dense round icon="delete" :aria-label="t('dynamic.details.deleteRow')"
          data-testid="delete-row" @click="removeRow(row)"
        />
        <div v-if="rowLines(row).length" class="text-negative text-caption" data-testid="row-error">
          <div v-for="line in rowLines(row)" :key="line">{{ line }}</div>
        </div>
      </template>
    </InlineEditableDataTable>
  </div>
</template>

<style scoped>
.sub-line-entry { overflow-wrap: anywhere; }
/* 退回比例的提示維持一行，欄寬不夠時省略，完整說明在 title */
:deep(.tolerance-fallback .q-field__messages > div) {
  white-space: nowrap;
  overflow: hidden;
  text-overflow: ellipsis;
}
</style>
