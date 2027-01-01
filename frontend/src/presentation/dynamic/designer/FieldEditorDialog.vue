<script setup lang="ts">
import { useQuasar, type QSelect } from 'quasar';
import { computed, nextTick, reactive, ref, toRef, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSentFrom } from 'src/components/framework/useDialogScope';
import { useAnnotationEligibility, useDesignerMutation, useModuleDetail, useModules, useRollupSources } from 'src/application/dynamic/queries/modules-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useEntities } from 'src/application/dynamic/queries/relation-queries';
import { completeMap } from 'src/domain/dynamic/fill';
import type { MapRow } from 'src/domain/dynamic/conversion';
import { pruneCondition } from 'src/domain/dynamic/condition';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { joinList } from 'src/i18n/translate';
import { supportsFilter, supportsSort } from 'src/domain/dynamic/field-capabilities';
import type { ConditionNode, DesignerField, FieldConfig, FieldType, I18nText, SchemaField, ModuleDetail } from 'src/domain/dynamic/types';
import { FORMULA_RESULT_TYPES } from 'src/domain/dynamic/types';
import ConditionEditor from 'src/presentation/dynamic/list/ConditionEditor.vue';
import { isFullWidth } from 'src/presentation/dynamic/form-layout';
import { fieldTypeRegistry } from 'src/presentation/dynamic/field-type-registry';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import SelectNoOption from 'src/components/framework/SelectNoOption.vue';
import TextareaInput from 'src/components/framework/TextareaInput.vue';
import { useSelectFilter } from 'src/components/framework/useSelectFilter';
import { errorFor, notifyApiError } from './api-error';
import FieldMapEditor from './FieldMapEditor.vue';
import { copySource, copyTarget, fieldOptions } from './field-options';
import I18nTextInput from './I18nTextInput.vue';
import OptionEditor from './OptionEditor.vue';
import { rollupTainted, toSchemaFields } from './schema-fields';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { useIdentityStore } from 'src/stores/use-identity-store';

// canAdd／canEdit：設計器的新增權與修改權（#169，由模組頁依 designer.add／designer.edit 傳入）。新增欄位與選項要新增權、存既有欄位與選項要修改權；
// 只有新增權時，新增的下拉欄位留在編輯模式只能加選項（後端仍會擋，這裡只是不放按了只會 403 的入口）
const props = withDefaults(defineProps<{ modelValue: boolean; moduleKey: string; blockId: number; field?: DesignerField; canAdd?: boolean; canEdit?: boolean }>(),
  { canAdd: true, canEdit: true });
const emit = defineEmits<{ 'update:modelValue': [open: boolean]; created: [field: DesignerField] }>();
const { t, locale } = useI18n();
const codes = useDesignerCodesStore();
const identity = useIdentityStore();
const $q = useQuasar();

const TYPES: FieldType[] = [
  'text', 'textarea', 'integer', 'decimal', 'currency', 'percent', 'date', 'datetime', 'time',
  'boolean', 'email', 'phone', 'url', 'enum', 'multienum', 'user', 'formula', 'autonumber', 'reference', 'rollup', 'attachment',
];
const typeOptions = computed(() => TYPES.map((v) => ({ value: v, label: t(`designer.types.${v}`) })));

const form = reactive({
  type: 'text' as FieldType,
  label: {} as I18nText,
  required: false,
  readOnly: false,
  showInList: false,
  fullWidth: false,
  isFilterable: false,
  isSortable: false,
  excludeFromAi: false,
  editableAfterBooking: false,
  maxLength: null as number | string | null,
  pattern: '',
  scale: null as number | string | null,
  formula: '',
  resultType: 'number' as NonNullable<FieldConfig['resultType']>,
  format: '',
  defaultValue: null as unknown,
  defaultToday: false,
  parentDefault: null as number | null,
  refKind: 'module' as 'module' | 'entity',
  refKey: null as string | null,
  onDelete: 'restrict' as NonNullable<FieldConfig['onDelete']>,
  relation: 'lookup' as NonNullable<FieldConfig['relation']>,
  scopeParent: false,
  rollupSource: null as number | null,
  rollupFunction: 'sum' as NonNullable<FieldConfig['rollup']>['function'],
  rollupAggregate: null as number | null,
  rollupCondition: undefined as ConditionNode | undefined,
  fillMode: 'default' as NonNullable<FieldConfig['fill']>['mode'],
  fillRows: [] as MapRow[],
  parentSource: null as string | null,
  parentTarget: null as number | null,
});
// 變更「不提供給 AI 工具」一定要權限設定的權限（後端必擋），沒有就先停用，不讓整筆存檔被 403
const me = useMe();
const canSetAiFlag = computed(() => me.data.value?.permissionAdmin === true);
const error = ref<ApiError | null>(null);
// 開啟時的標籤（獨立副本）：必填語系增加後，只改其他設定的既有欄位不要求補語系
const originalLabel = ref<I18nText | undefined>();
const labelInput = ref<{ validate(): Promise<boolean> } | null>(null);

const isEdit = computed(() => !!props.field);
const canFilter = computed(() => supportsFilter(form.type));
const isReference = computed(() => form.type === 'reference');
const canSort = computed(() => supportsSort(form.type) && !isReference.value);
const hasOptions = computed(() => form.type === 'enum' || form.type === 'multienum');
const hasMaxLength = computed(() => form.type === 'text' || form.type === 'textarea');
const isFormula = computed(() => form.type === 'formula');
const isRollup = computed(() => form.type === 'rollup');
const isComputed = computed(() => isFormula.value || isRollup.value || form.type === 'autonumber');
const isDetailRef = computed(() => isReference.value && form.refKind === 'module' && form.relation === 'detail');
// Declared by app packages and integrations only: shown here, never offered as a new choice.
const isLineTrace = computed(() => isReference.value && form.refKind === 'module' && form.relation === 'lineTrace');
const noDefault = computed(() => isComputed.value || isReference.value);
const hasScale = computed(() =>
  ['decimal', 'currency', 'percent'].includes(form.type) || (isFormula.value && form.resultType !== 'date'));
const defaultDisabled = computed(() => hasOptions.value && !isEdit.value);

watch(() => [props.modelValue, props.field?.id] as const, ([open]) => {
  if (!open) return;
  const f = props.field;
  error.value = null;
  originalLabel.value = f ? { ...f.label } : undefined;
  Object.assign(form, {
    type: f?.type ?? 'text',
    label: { ...(f?.label ?? {}) },
    required: f?.config.required ?? false,
    readOnly: f?.config.readOnly ?? false,
    showInList: f?.config.showInList ?? false,
    fullWidth: f ? isFullWidth(f) : false,
    isFilterable: f?.config.isFilterable ?? false,
    isSortable: f?.config.isSortable ?? false,
    excludeFromAi: f?.excludeFromAi ?? false,
    editableAfterBooking: f?.config.editableAfterBooking ?? false,
    maxLength: f?.config.maxLength ?? null,
    pattern: f?.config.pattern ?? '',
    scale: f?.config.scale ?? null,
    formula: f?.config.formula ?? '',
    resultType: f?.config.resultType ?? 'number',
    format: f?.config.format ?? '',
    defaultValue: f?.config.defaultValue ?? null,
    defaultToday: f?.config.defaultToday ?? false,
    parentDefault: f?.config.parentDefaultFieldId ?? null,
    refKind: f?.config.refTarget?.kind ?? 'module',
    refKey: f?.config.refTarget?.key ?? null,
    onDelete: f?.config.onDelete ?? 'restrict',
    relation: f?.config.relation ?? 'lookup',
    scopeParent: f?.config.scope === 'parent',
    rollupSource: f?.config.rollup?.sourceFieldId ?? null,
    rollupFunction: f?.config.rollup?.function ?? 'sum',
    rollupAggregate: f?.config.rollup?.aggregateFieldId ?? null,
    rollupCondition: f?.config.rollup?.condition ? JSON.parse(JSON.stringify(f.config.rollup.condition)) : undefined,
    fillMode: f?.config.fill?.mode ?? 'default',
    fillRows: (f?.config.fill?.map ?? []).map((m) => ({ ...m })),
    parentSource: f?.config.parentFilter ? sourceValue(f.config.parentFilter.sourceFieldId, f.config.parentFilter.scope === 'header') : null,
    parentTarget: f?.config.parentFilter?.targetFieldId ?? null,
  });
}, { immediate: true });
// A different type invalidates the type-specific settings.
watch(() => form.type, () => {
  if (isEdit.value) return;
  // 新建多行文字預設佔滿整列
  Object.assign(form, { fullWidth: form.type === 'textarea', isFilterable: false, isSortable: false, maxLength: null, pattern: '', scale: null, formula: '', resultType: 'number', format: '', defaultValue: null, defaultToday: false, parentDefault: null, refKind: 'module', refKey: null, onDelete: 'restrict',
    relation: 'lookup', scopeParent: false, rollupSource: null, rollupFunction: 'sum', rollupAggregate: null, rollupCondition: undefined, fillMode: 'default', fillRows: [], parentSource: null, parentTarget: null, editableAfterBooking: false });
});
watch(() => form.refKind, () => { if (!isEdit.value) { form.refKey = null; form.relation = 'lookup'; } });
watch(() => form.refKey, () => { if (!isEdit.value) Object.assign(form, { fillRows: [], parentSource: null, parentTarget: null }); });
/** Parent-filter source choices carry where the field lives: this record, or the header record of a detail module. */
function sourceValue(fieldId: number, header: boolean) { return `${header ? 'header' : 'own'}:${fieldId}`; }
// The matching field belongs to the chosen parent; only a user change resets it.
function setParentSource(value: string | null) {
  form.parentSource = value;
  form.parentTarget = null;
}
watch(() => form.rollupFunction, (fn) => { if (fn === 'count') form.rollupAggregate = null; });
// The aggregate field and the condition are written against the source module's fields; only a user change clears them
// (a watcher would also fire when the dialog is reopened for another field).
function setRollupSource(id: number | null) {
  form.rollupSource = id;
  form.rollupAggregate = null;
  form.rollupCondition = undefined;
}

/** The registry renders the default-value input from a SchemaField, so describe the field being edited as one. */
const defaultField = computed<SchemaField>(() => ({
  id: props.field?.id ?? 0, key: 'defaultValue', type: form.type, label: { [locale.value]: t('designer.defaultValue') },
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false, scale: num(form.scale) },
  options: (props.field?.options ?? []).map((o) => ({ value: o.value, label: o.label, color: o.color, active: o.active })),
}));
const entry = computed(() => fieldTypeRegistry[form.type]);

/** QInput emits '' when cleared (and `.number` keeps it); treat that and NaN as "not set". */
const num = (v: unknown) => (typeof v === 'number' && Number.isFinite(v) ? v : undefined);

const resultTypeOptions = computed(() => FORMULA_RESULT_TYPES.map((v) => ({ value: v, label: t(`designer.formula.resultTypes.${v}`) })));

// Fields a formula may reference: numbers, dates, datetimes (only as calendar-function and MINUTESBETWEEN arguments, HRM §6.3)
// and formulas of those result types; text cannot.
const moduleDetail = useModuleDetail(toRef(props, 'moduleKey'));
const referable = computed(() => (moduleDetail.data.value?.blocks ?? [])
  .flatMap((b) => b.fields)
  .filter((f) => f.status === 'Active' && f.id !== props.field?.id
    && (['integer', 'decimal', 'currency', 'percent', 'date', 'datetime', 'formula', 'rollup'] as FieldType[]).includes(f.type))
  .map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));

const isDetailModule = computed(() => !!moduleDetail.data.value?.detailOf);
// 入帳後仍可補（fl1 D-11）：資格全由後端判斷；不符資格時停用並顯示原因，已勾的仍可取消
const eligibility = useAnnotationEligibility(toRef(props, 'moduleKey'), toRef(form, 'type'), computed(() => props.field?.id));
const annotationReason = computed(() => (eligibility.data.value && !eligibility.data.value.eligible ? eligibility.data.value.reason : null));
const annotationDisabled = computed(() => !form.editableAfterBooking && (!eligibility.data.value || !eligibility.data.value.eligible));

// Parent default: active fields of the header module with the same type (the server limits which types qualify).
const PARENT_DEFAULT_TYPES: FieldType[] = [
  'text', 'textarea', 'integer', 'decimal', 'currency', 'percent', 'date', 'datetime', 'time', 'boolean', 'email', 'phone', 'url', 'user',
];
const headerDetail = useModuleDetail(computed(() => moduleDetail.data.value?.detailOf ?? ''));
const canParentDefault = computed(() => isDetailModule.value && PARENT_DEFAULT_TYPES.includes(form.type));
// Detail formulas may reference header numbers and dates as {$parent.<id>} (s3c K-03); header rollups are rejected by the server.
const PARENT_REFERABLE: FieldType[] = ['integer', 'decimal', 'currency', 'percent', 'date', 'formula'];
const insertOptions = computed(() => [
  ...referable.value,
  ...(headerDetail.data.value?.blocks ?? []).flatMap((b) => b.fields)
    .filter((f) => f.status === 'Active' && PARENT_REFERABLE.includes(f.type))
    .map((f) => ({ value: `$parent.${f.id}`, label: t('designer.parentFilter.header', { name: resolveI18n(f.label, locale.value) }) })),
]);
const parentOptions = computed(() => (headerDetail.data.value?.blocks ?? []).flatMap((b) => b.fields)
  .filter((f) => f.status === 'Active' && f.type === form.type)
  .map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));
const hasParentDefault = computed(() => canParentDefault.value && form.parentDefault != null);
const hasDefaultValue = computed(() => {
  const dv = form.defaultValue;
  return dv != null && dv !== '' && !(Array.isArray(dv) && dv.length === 0);
});
const todayOn = computed(() => form.type === 'date' && form.defaultToday && !hasParentDefault.value);
// One default at a time (the server rejects combinations); the other controls are disabled while one is set.
const defaultValueLocked = computed(() => todayOn.value || hasParentDefault.value);

// Rollup: the source is a reference field pointing here; aggregate field and condition use the source module's fields.
const sourcesQuery = useRollupSources(computed(() => (isRollup.value ? props.moduleKey : '')));
const rollupSourceOptions = computed(() => (sourcesQuery.data.value ?? []).map((s) => ({
  value: s.fieldId, label: `${resolveI18n(s.moduleName, locale.value)}．${resolveI18n(s.fieldLabel, locale.value)}`,
})));
const sourceModuleKey = computed(() => sourcesQuery.data.value?.find((s) => s.fieldId === form.rollupSource)?.moduleKey ?? '');
const sourceDetail = useModuleDetail(sourceModuleKey);
const tainted = computed(() => (sourceDetail.data.value ? rollupTainted(sourceDetail.data.value) : new Set<number>()));
const sourceFields = computed(() => (sourceDetail.data.value ? toSchemaFields(sourceDetail.data.value) : [])
  .filter((f) => !tainted.value.has(f.id)));
const AGGREGATABLE: FieldType[] = ['integer', 'decimal', 'currency', 'percent', 'date', 'formula'];
const aggregateOptions = computed(() => sourceFields.value.filter((f) => AGGREGATABLE.includes(f.type))
  .map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));
const RESULT_FUNCTIONS = ['sum', 'count', 'min', 'max'] as const;
const functionOptions = computed(() => RESULT_FUNCTIONS.map((v) => ({ value: v, label: t(`designer.rollup.functions.${v}`) })));

// Reference targets: standalone non-detail modules, or the registered existing entities.
const modulesQuery = useModules();

/** 積木包宣告的欄位設定：設計器只唯讀顯示，存檔不送（後端保留原值）。 */
const packageSettings = computed(() => {
  const config = props.field?.config;
  if (!config) return [];
  const ownFields = moduleDetail.data.value?.blocks.flatMap((b) => b.fields) ?? [];
  const labelOf = (id: number) => resolveI18n(ownFields.find((x) => x.id === id)?.label, locale.value) || `#${id}`;
  const moduleName = (id: number) => resolveI18n(modulesQuery.data.value?.find((m) => m.id === id)?.name, locale.value) || `#${id}`;
  const line = (key: string, params: Record<string, string> = {}) => t(`designer.packageSettings.${key}`, params);
  // s4p2 K-03：物件形只鎖指定的狀態轉移，列出「從 → 到」
  const optionLabel = (id: number) => resolveI18n(props.field?.options?.find((o) => o.id === id)?.label, locale.value) || `#${id}`;
  const lockLine = (lock: NonNullable<typeof config.lockWhenReferenced>) => (typeof lock === 'object' && !Array.isArray(lock)
    ? line('lockTransitions', { transitions: joinList(lock.transitions.map((x) => `${optionLabel(x.from)} → ${optionLabel(x.to)}`), locale.value) })
    : line('lockWhenReferenced'));
  return [
    ...(config.lookup ? [config.lookup.moduleId ? line('lookup', { module: moduleName(config.lookup.moduleId) }) : line('lookupActive')] : []),
    ...(config.scaleFrom ? [line('scaleFrom', { field: labelOf(config.scaleFrom.via?.[0] ?? config.scaleFrom.fieldId) })] : []),
    ...(config.perUnitOfFieldId ? [line('perUnitOf', { field: labelOf(config.perUnitOfFieldId) })] : []),
    ...(config.lockWhenReferenced ? [lockLine(config.lockWhenReferenced)] : []),
    ...(config.fromUser ? [line(config.fromUser.mode === 'follow' ? 'fromUserFollow' : 'fromUserSnapshot', { field: labelOf(config.fromUser.fieldId) })] : []),
    ...(config.derive?.length ? [line('derive', { fields: joinList(config.derive.map((d) => labelOf(d.to)), locale.value) })] : []),
  ];
});
const entitiesQuery = useEntities();
const refKindOptions = computed(() => (['module', 'entity'] as const)
  .map((v) => ({ value: v, label: t(v === 'module' ? 'designer.reference.targetKindModule' : 'designer.reference.targetKindEntity') })));
const refTargetOptions = computed(() => form.refKind === 'module'
  ? (modulesQuery.data.value ?? []).filter((m) => (m.kind !== 'extension' && !m.detailOf) || (isLineTrace.value && m.key === form.refKey))
    .map((m) => ({ value: m.key, label: codes.show ? `${resolveI18n(m.name, locale.value)} (${m.key})` : resolveI18n(m.name, locale.value) }))
  : (entitiesQuery.data.value ?? []).map((e) => ({ value: e.key, label: resolveI18n(e.name, locale.value) })));
const RELATION_LABELS = { lookup: 'relationLookup', detail: 'relationDetail', lineTrace: 'relationLineTrace' } as const;
const relationOptions = computed(() => (['lookup', 'detail', ...(isLineTrace.value ? ['lineTrace' as const] : [])] as const)
  .map((v) => ({ value: v, label: t(`designer.reference.${RELATION_LABELS[v]}`) })));
const ON_DELETE = [['restrict', 'Restrict'], ['setNull', 'SetNull'], ['cascade', 'Cascade']] as const;
const onDeleteOptions = computed(() => ON_DELETE.map(([value, name]) => ({
  value, label: t(`designer.reference.onDelete${name}`), hint: t(`designer.reference.onDelete${name}Hint`),
})));
// Fill: copy values of the picked record (a module target) into this record; `from` lists the target's fields, `to` this module's.
const hasFill = computed(() => isReference.value && form.refKind === 'module' && !!form.refKey && !isDetailRef.value);
const fillTargetDetail = useModuleDetail(computed(() => (hasFill.value ? form.refKey! : '')));
const fillFromOptions = computed(() => fieldOptions(fillTargetDetail.data.value, locale.value, copySource));
const fillToOptions = computed(() => fieldOptions(moduleDetail.data.value, locale.value, (f) => copyTarget(f) && f.id !== props.field?.id));
const fillModeOptions = computed(() => (['lock', 'default'] as const)
  .map((v) => ({ value: v, label: t(v === 'lock' ? 'docflow.fill.modeLock' : 'docflow.fill.modeDefault') })));
// Parent filter: candidates must point at the same record as another reference field of this record (or its header).
// A saved choice that is no longer usable stays listed (marked inactive) so saving reports it instead of dropping it.
const isParentCandidate = (f: DesignerField) => f.type === 'reference' && f.config.refTarget?.kind === 'module' && f.config.relation !== 'detail';
function choicesOf<V>(
  detail: ModuleDetail | undefined, usable: (f: DesignerField) => boolean, current: V | null,
  valueOf: (f: DesignerField) => V, labelOf: (name: string) => string = (name) => name,
) {
  return (detail?.blocks ?? []).flatMap((b) => b.fields)
    .filter((f) => (f.status === 'Active' && usable(f)) || valueOf(f) === current)
    .map((f) => {
      const name = labelOf(resolveI18n(f.label, locale.value));
      return { value: valueOf(f), label: f.status === 'Active' ? name : t('designer.parentFilter.inactive', { name }) };
    });
}
const parentSourceOptions = computed(() => [
  ...choicesOf(moduleDetail.data.value, (f) => isParentCandidate(f) && f.id !== props.field?.id, form.parentSource, (f) => sourceValue(f.id, false)),
  ...choicesOf(headerDetail.data.value, isParentCandidate, form.parentSource, (f) => sourceValue(f.id, true),
    (name) => t('designer.parentFilter.header', { name })),
]);
const parentSourceField = computed(() => {
  const [scope, id] = form.parentSource?.split(':') ?? [];
  const detail = scope === 'header' ? headerDetail.data.value : moduleDetail.data.value;
  return detail?.blocks.flatMap((b) => b.fields).find((f) => f.id === Number(id));
});
const parentTargetOptions = computed(() => choicesOf(
  fillTargetDetail.data.value,
  (f) => isParentCandidate(f) && f.config.refTarget!.key === parentSourceField.value?.config.refTarget?.key,
  form.parentTarget, (f) => f.id,
));
const parentSourceSel = useSelectFilter(parentSourceOptions);
const parentTargetSel = useSelectFilter(parentTargetOptions);
const typeSel = useSelectFilter(typeOptions);
const parentSel = useSelectFilter(parentOptions);
const insertSel = useSelectFilter(insertOptions);
const insertSelEl = ref<QSelect | null>(null);
const resultSel = useSelectFilter(resultTypeOptions);
const sourceSel = useSelectFilter(rollupSourceOptions);
const functionSel = useSelectFilter(functionOptions);
const aggregateSel = useSelectFilter(aggregateOptions);
const kindSel = useSelectFilter(refKindOptions);
const targetSel = useSelectFilter(refTargetOptions);
const relationSel = useSelectFilter(relationOptions);
const onDeleteSel = useSelectFilter(onDeleteOptions);

const formulaWrap = ref<HTMLElement | null>(null);
async function insertField(id: number | string | null) {
  if (id == null) return;
  insertSelEl.value?.updateInputValue('');
  const ta = formulaWrap.value?.querySelector('textarea');
  const text = `{${id}}`;
  const at = ta?.selectionStart ?? form.formula.length;
  const end = ta?.selectionEnd ?? at;
  form.formula = form.formula.slice(0, at) + text + form.formula.slice(end);
  await nextTick();
  const caret = at + text.length;
  ta?.focus();
  ta?.setSelectionRange(caret, caret);
}

/** Preview only (today, serial 1); the backend owns validation. */
const formatExample = computed(() => {
  const d = new Date();
  const yyyy = String(d.getFullYear());
  const MM = String(d.getMonth() + 1).padStart(2, '0');
  return form.format
    .replace(/\{yyyyMM\}/g, yyyy + MM).replace(/\{yyyy\}/g, yyyy).replace(/\{yy\}/g, yyyy.slice(2)).replace(/\{MM\}/g, MM)
    .replace(/\{(0+)\}/, (_m, zeros: string) => '1'.padStart(zeros.length, '0'));
});

function buildRollup(sourceFieldId: number): NonNullable<FieldConfig['rollup']> {
  const condition = pruneCondition(form.rollupCondition);
  return {
    sourceFieldId,
    function: form.rollupFunction,
    ...(form.rollupFunction !== 'count' && form.rollupAggregate != null ? { aggregateFieldId: form.rollupAggregate } : {}),
    ...(condition ? { condition } : {}),
  };
}

/** A half-filled setting is sent as is (target 0) so the server says what is missing. */
function buildParentFilter(source: string): NonNullable<FieldConfig['parentFilter']> {
  const [scope, id] = source.split(':');
  return { sourceFieldId: Number(id), targetFieldId: form.parentTarget ?? 0, ...(scope === 'header' ? { scope: 'header' as const } : {}) };
}

function buildConfig(): FieldConfig {
  const dv = form.defaultValue;
  return {
    required: isDetailRef.value || (!isComputed.value && form.required),
    readOnly: isLineTrace.value || (!isComputed.value && form.readOnly),
    showInList: form.showInList,
    fullWidth: form.fullWidth,
    isFilterable: canFilter.value && form.isFilterable,
    isSortable: canSort.value && form.isSortable,
    ...(form.editableAfterBooking ? { editableAfterBooking: true } : {}),
    ...(hasMaxLength.value && num(form.maxLength) !== undefined ? { maxLength: num(form.maxLength) } : {}),
    ...(form.type === 'text' && form.pattern.trim() ? { pattern: form.pattern.trim() } : {}),
    ...(hasScale.value && num(form.scale) !== undefined ? { scale: num(form.scale) } : {}),
    ...(isFormula.value ? { formula: form.formula, resultType: form.resultType } : {}),
    ...(form.type === 'autonumber' ? { format: form.format } : {}),
    ...(form.type === 'autonumber' && isDetailModule.value && form.scopeParent ? { scope: 'parent' as const } : {}),
    ...(isRollup.value && form.rollupSource != null ? { rollup: buildRollup(form.rollupSource) } : {}),
    ...(isReference.value && form.refKey ? { refTarget: { kind: form.refKind, key: form.refKey } } : {}),
    ...(isReference.value && form.refKind === 'module' ? { onDelete: isDetailRef.value ? 'cascade' as const : form.onDelete } : {}),
    ...(isDetailRef.value ? { relation: 'detail' as const } : {}),
    ...(isLineTrace.value ? { relation: 'lineTrace' as const } : {}),
    ...(hasFill.value && completeMap(form.fillRows).length ? { fill: { mode: form.fillMode, map: completeMap(form.fillRows) } } : {}),
    ...(hasFill.value && form.parentSource ? { parentFilter: buildParentFilter(form.parentSource) } : {}),
    ...(!noDefault.value && !defaultDisabled.value && !defaultValueLocked.value && hasDefaultValue.value ? { defaultValue: dv } : {}),
    ...(!noDefault.value && todayOn.value ? { defaultToday: true } : {}),
    ...(!noDefault.value && hasParentDefault.value ? { parentDefaultFieldId: form.parentDefault! } : {}),
  };
}

const SHOWN = ['Label', 'Config.EditableAfterBooking', 'Config.MaxLength', 'Config.Scale', 'Config.DefaultValue', 'Config.DefaultToday', 'Config.ParentDefaultFieldId', 'Config.Formula', 'Config.ResultType', 'Config.Format', 'Config.RefTarget', 'Config.OnDelete', 'Config.Rollup', 'Config.Relation', 'Config.Scope', 'Config.Fill', 'Config.ParentFilter'];
const onError = (e: unknown, here: () => boolean) => {
  const err = e as ApiError;
  if (here()) error.value = err;
  notifyApiError((o) => $q.notify(o), err, here() ? SHOWN : [], t('designer.saveFailed'));
};

// menu: a new detail field turns this module into a detail, which the sidebar no longer lists
const create = useDesignerMutation(
  () => dynamicApi.addField(props.moduleKey, {
    blockId: props.blockId, type: form.type, label: form.label, config: buildConfig(), ...(form.excludeFromAi ? { excludeFromAi: true } : {}),
  }),
  () => props.moduleKey,
  ['menu'],
);
const update = useDesignerMutation(
  () => dynamicApi.updateField(props.field!.id, {
    type: props.field!.type, label: form.label, config: buildConfig(), blockId: props.field!.blockId,
    // 只在使用者真的改了才送：變更需要權限設定的權限，不在每次存檔時一起送（前端畫面通則）
    ...(form.excludeFromAi !== (props.field!.excludeFromAi ?? false) ? { excludeFromAi: form.excludeFromAi } : {}),
  }),
  () => props.moduleKey,
);

/** The server reports how many frozen (approved, in approval, posted) records kept their value; 0 or absent shows nothing. */
function notifyPreserved(f?: DesignerField) {
  const n = f?.preservedRecordCount;
  if (n) $q.notify({ type: 'warning', message: t('designer.field.preservedRecords', { n }), timeout: 8000, multiLine: true });
}

const sentFrom = useSentFrom(() => props.modelValue);
async function submit() {
  if (!(await labelInput.value?.validate())) return;
  error.value = null;
  const here = sentFrom();
  if (isEdit.value) {
    update.mutate(undefined, {
      onSuccess: (f) => {
        notifyPreserved(f);
        if (here()) emit('update:modelValue', false);
      },
      onError: (e) => onError(e, here),
    });
  }
  else create.mutate(undefined, { onSuccess: (f) => { notifyPreserved(f); if (here()) emit('created', f); }, onError: (e) => onError(e, here) });
}
const saving = computed(() => create.isPending.value || update.isPending.value);
</script>

<template>
  <q-dialog :model-value="modelValue" persistent @update:model-value="(v) => emit('update:modelValue', v)">
    <q-card style="min-width: 560px; max-width: 90vw">
      <q-card-section class="text-h6">{{ isEdit ? t('designer.editField') : t('designer.addField') }}</q-card-section>
      <!-- key：依賴的模組被拒就重掛，QSelect 才不會從自己的快取拿回先前的名稱（#634） -->
      <q-card-section
        :key="[headerDetail, sourcesQuery, sourceDetail, modulesQuery, entitiesQuery, fillTargetDetail].map((q) => q.losses.value).join()" class="q-gutter-md scroll"
        style="max-height: 70vh"
      >
        <I18nTextInput ref="labelInput" v-model="form.label" :original="originalLabel" :label="t('designer.fieldLabel')" :error="errorFor(error, 'Label')" />

        <div data-testid="type-select">
          <q-select v-model="form.type" :options="typeSel.filtered.value" :label="t('designer.fieldType')" emit-value map-options
            :readonly="isEdit" outlined dense use-input input-debounce="0" fill-input hide-selected @filter="typeSel.onFilter" @popup-hide="typeSel.reset">
            <template #no-option><SelectNoOption /></template>
          </q-select>
          <div v-if="isEdit" class="text-caption text-muted q-mt-xs">{{ t('designer.typeLocked') }}</div>
        </div>

        <div class="row q-gutter-md">
          <q-toggle
            v-if="!isComputed" :model-value="isDetailRef || form.required" data-testid="required-toggle" :disable="isDetailRef"
            :label="t('designer.required')" @update:model-value="(v) => form.required = v"
          />
          <q-toggle v-if="!isComputed" v-model="form.readOnly" data-testid="readonly-toggle" :label="t('designer.readOnly')" :disable="isLineTrace" />
          <div>
            <q-toggle v-model="form.showInList" :label="t('designer.showInList')" />
            <div class="text-caption text-muted" data-testid="showinlist-hint">{{ t('designer.showInListHint') }}</div>
          </div>
          <q-toggle v-model="form.fullWidth" data-testid="fullwidth-toggle" :label="t('designer.fullWidth')" />
        </div>
        <div class="row q-gutter-md">
          <div>
            <q-toggle v-model="form.isFilterable" data-testid="filterable-toggle" :disable="!canFilter" :label="t('designer.filterable')" />
            <div v-if="!canFilter" class="text-caption text-muted">{{ t('designer.filterUnsupported') }}</div>
          </div>
          <div>
            <q-toggle v-if="!isReference" v-model="form.isSortable" data-testid="sortable-toggle" :disable="!canSort" :label="t('designer.sortable')" />
            <div v-if="!canSort && !isReference" class="text-caption text-muted">{{ t('designer.sortUnsupported') }}</div>
          </div>
        </div>

        <!-- 明細模組的欄位不能設入帳後仍可補（只收表頭模組，審查建議 4）：不顯示勾選 -->
        <div v-if="!isDetailModule" data-testid="editable-after-booking" style="overflow-wrap: anywhere">
          <q-toggle v-model="form.editableAfterBooking" data-testid="editable-after-booking-toggle" :disable="annotationDisabled" :label="t('designer.editableAfterBooking')" />
          <div class="text-caption text-muted">{{ t('designer.editableAfterBookingHint') }}</div>
          <div v-if="annotationReason" class="text-caption text-warning" data-testid="editable-after-booking-reason">{{ annotationReason }}</div>
          <div v-if="errorFor(error, 'Config.EditableAfterBooking')" class="text-caption text-negative" data-testid="editable-after-booking-error">{{ errorFor(error, 'Config.EditableAfterBooking') }}</div>
        </div>

        <div data-testid="exclude-ai">
          <q-checkbox v-model="form.excludeFromAi" data-testid="exclude-ai-checkbox" :disable="!canSetAiFlag" :label="t('designer.excludeFromAi')" />
          <div class="text-caption text-muted">{{ t('designer.excludeFromAiHint') }}</div>
          <div v-if="!canSetAiFlag" class="text-caption text-muted">{{ t('designer.excludeFromAiNeedPermission') }}</div>
        </div>

        <div v-if="isFormula" class="q-gutter-sm">
          <div ref="formulaWrap" data-testid="formula-input">
            <TextareaInput
              v-model="form.formula" :label="t('designer.formula.expression')" :error="errorFor(error, 'Config.Formula')"
            />
            <div class="text-caption text-muted q-mt-xs">{{ t('designer.formula.hint') }}</div>
            <div class="text-caption text-muted q-mt-xs" data-testid="formula-calendar-hint">{{ t('designer.formula.calendarHint') }}</div>
            <div v-if="isDetailModule" class="text-caption text-muted q-mt-xs" data-testid="formula-parent-hint">{{ t('designer.formula.parentHint') }}</div>
          </div>
          <q-select data-testid="insert-field" :model-value="null" :options="insertSel.filtered.value" :label="t('designer.formula.insertField')"
            emit-value map-options outlined dense @update:model-value="insertField" use-input input-debounce="0" @filter="insertSel.onFilter" @popup-hide="insertSel.reset" ref="insertSelEl">
            <template #no-option><SelectNoOption /></template>
          </q-select>
          <div data-testid="result-type">
            <q-select v-model="form.resultType" :options="resultSel.filtered.value" :label="t('designer.formula.resultType')"
              emit-value map-options outlined dense
              :error="!!errorFor(error, 'Config.ResultType')" :error-message="errorFor(error, 'Config.ResultType')" use-input input-debounce="0" fill-input hide-selected @filter="resultSel.onFilter" @popup-hide="resultSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
        </div>
        <div v-if="form.type === 'autonumber'" data-testid="autonumber-format">
          <q-input
            v-model="form.format" :label="t('designer.autonumber.format')" outlined dense
            :error="!!errorFor(error, 'Config.Format')" :error-message="errorFor(error, 'Config.Format')"
          />
          <div class="text-caption q-mt-xs" data-testid="autonumber-example">
            {{ t('designer.autonumber.example') }}：{{ formatExample }}
          </div>
          <div class="text-caption text-muted">{{ t('designer.autonumber.hint') }}</div>
          <div v-if="isDetailModule" data-testid="autonumber-scope">
            <q-toggle v-model="form.scopeParent" :label="t('designer.autonumber.scopeParent')" :disable="isEdit" />
            <div class="text-caption text-muted">{{ t('designer.autonumber.scopeParentHint') }}</div>
            <div v-if="errorFor(error, 'Config.Scope')" class="text-caption text-negative">{{ errorFor(error, 'Config.Scope') }}</div>
          </div>
        </div>

        <div v-if="isRollup" class="q-gutter-sm" data-testid="rollup-settings">
          <div data-testid="rollup-source">
            <q-select :model-value="form.rollupSource" :options="sourceSel.filtered.value" :label="t('designer.rollup.source')"
              :hint="rollupSourceOptions.length ? t('designer.rollup.sourceHint') : t('designer.rollup.noSources')"
              emit-value map-options outlined dense @update:model-value="setRollupSource" use-input input-debounce="0" fill-input hide-selected @filter="sourceSel.onFilter" @popup-hide="sourceSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div data-testid="rollup-function">
            <q-select v-model="form.rollupFunction" :options="functionSel.filtered.value" :label="t('designer.rollup.function')" emit-value map-options outlined dense use-input input-debounce="0" fill-input hide-selected @filter="functionSel.onFilter" @popup-hide="functionSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div v-if="form.rollupFunction !== 'count'" data-testid="rollup-aggregate">
            <q-select v-model="form.rollupAggregate" :options="aggregateSel.filtered.value" :label="t('designer.rollup.aggregate')"
              emit-value map-options outlined dense use-input input-debounce="0" fill-input hide-selected @filter="aggregateSel.onFilter" @popup-hide="aggregateSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div v-if="form.rollupSource != null" data-testid="rollup-condition">
            <div class="text-caption text-muted">{{ t('designer.rollup.condition') }}</div>
            <ConditionEditor v-model="form.rollupCondition" :fields="sourceFields" />
          </div>
          <div class="text-caption text-muted">{{ t('designer.rollup.hint') }}</div>
          <div v-if="errorFor(error, 'Config.Rollup')" class="text-caption text-negative">{{ errorFor(error, 'Config.Rollup') }}</div>
        </div>

        <div v-if="isReference" class="q-gutter-sm">
          <div data-testid="ref-kind">
            <q-select v-model="form.refKind" :options="kindSel.filtered.value" :label="t('designer.reference.targetKind')"
              emit-value map-options outlined dense :readonly="isEdit" use-input input-debounce="0" fill-input hide-selected @filter="kindSel.onFilter" @popup-hide="kindSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div data-testid="ref-target">
            <q-select v-model="form.refKey" :options="targetSel.filtered.value" :label="t('designer.reference.target')"
              emit-value map-options outlined dense :readonly="isEdit"
              :error="!!errorFor(error, 'Config.RefTarget')" :error-message="errorFor(error, 'Config.RefTarget')" use-input input-debounce="0" fill-input hide-selected @filter="targetSel.onFilter" @popup-hide="targetSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div v-if="form.refKind === 'module'" data-testid="ref-relation">
            <q-select v-model="form.relation" :options="relationSel.filtered.value" :label="t('designer.reference.relation')"
              emit-value map-options outlined dense :readonly="isEdit"
              :error="!!errorFor(error, 'Config.Relation')" :error-message="errorFor(error, 'Config.Relation')"
              :hint="form.relation === 'detail' ? t('designer.reference.relationDetailHint') : undefined" use-input input-debounce="0" fill-input hide-selected @filter="relationSel.onFilter" @popup-hide="relationSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div v-if="form.refKind === 'module' && !isDetailRef" data-testid="ref-ondelete">
            <q-select v-model="form.onDelete" :options="onDeleteSel.filtered.value" :label="t('designer.reference.onDelete')"
              emit-value map-options outlined dense
              :error="!!errorFor(error, 'Config.OnDelete')" :error-message="errorFor(error, 'Config.OnDelete')" use-input input-debounce="0" fill-input hide-selected @filter="onDeleteSel.onFilter" @popup-hide="onDeleteSel.reset">
              <template #no-option><SelectNoOption /></template>
              <template #option="{ opt, itemProps }">
                <q-item v-bind="itemProps">
                  <q-item-section>
                    <q-item-label>{{ opt.label }}</q-item-label>
                    <q-item-label caption>{{ opt.hint }}</q-item-label>
                  </q-item-section>
                </q-item>
              </template>
            </q-select>
          </div>
        </div>

        <div v-if="hasFill" class="q-gutter-sm" data-testid="parent-filter-settings">
          <div class="text-subtitle2">{{ t('designer.parentFilter.title') }}</div>
          <div class="text-caption text-muted">{{ t('designer.parentFilter.hint') }}</div>
          <div data-testid="parent-source">
            <q-select :model-value="form.parentSource" :options="parentSourceSel.filtered.value" :label="t('designer.parentFilter.source')"
              emit-value map-options outlined dense clearable use-input input-debounce="0" fill-input hide-selected
              :error="!!errorFor(error, 'Config.ParentFilter')" :error-message="errorFor(error, 'Config.ParentFilter')"
              @update:model-value="setParentSource" @filter="parentSourceSel.onFilter" @popup-hide="parentSourceSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
          <div v-if="form.parentSource" data-testid="parent-target">
            <q-select v-model="form.parentTarget" :options="parentTargetSel.filtered.value" :label="t('designer.parentFilter.target')"
              emit-value map-options outlined dense use-input input-debounce="0" fill-input hide-selected
              @filter="parentTargetSel.onFilter" @popup-hide="parentTargetSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
        </div>

        <div v-if="hasFill" class="q-gutter-sm" data-testid="fill-settings">
          <div class="text-subtitle2">{{ t('docflow.fill.title') }}</div>
          <div class="text-caption text-muted">{{ t('docflow.fill.hint') }}</div>
          <q-btn-toggle
            v-model="form.fillMode" data-testid="fill-mode" no-caps unelevated toggle-color="primary" :options="fillModeOptions"
          />
          <div class="text-caption text-muted">{{ t(form.fillMode === 'lock' ? 'docflow.fill.modeLockHint' : 'docflow.fill.modeDefaultHint') }}</div>
          <FieldMapEditor
            v-model="form.fillRows" :from-options="fillFromOptions" :to-options="fillToOptions"
            :from-label="t('docflow.fill.from')" :to-label="t('docflow.fill.to')" :error="errorFor(error, 'Config.Fill')"
          />
        </div>

        <div v-if="hasMaxLength" data-testid="maxlength-input">
          <q-input
            v-model.number="form.maxLength" type="number" :label="t('designer.maxLength')" outlined dense
            :error="!!errorFor(error, 'Config.MaxLength')" :error-message="errorFor(error, 'Config.MaxLength')"
          />
        </div>
        <div v-if="form.type === 'text'" data-testid="pattern-input">
          <q-input
            v-model="form.pattern" :label="t('designer.pattern')" :hint="t('designer.patternHint')" outlined dense
            :error="!!errorFor(error, 'Config.Pattern')" :error-message="errorFor(error, 'Config.Pattern')"
          />
        </div>
        <div v-if="hasScale" data-testid="scale-input">
          <q-input
            v-model.number="form.scale" type="number" min="0" :max="identity.nameLimits?.decimalScale" :label="t('designer.scale')" outlined dense
            :error="!!errorFor(error, 'Config.Scale')" :error-message="errorFor(error, 'Config.Scale')"
          />
        </div>

        <div v-if="!noDefault" data-testid="default-value">
          <div v-if="defaultDisabled" class="text-caption text-muted">
            {{ t('designer.defaultValue') }}：{{ t('designer.defaultAfterOptions') }}
          </div>
          <div v-else class="row items-start no-wrap q-gutter-sm">
            <component
              :is="entry.component" v-bind="entry.props(defaultField, locale)" v-model="form.defaultValue"
              class="col" :error="errorFor(error, 'Config.DefaultValue')" :readonly="defaultValueLocked"
            />
            <q-btn flat dense icon="backspace" :title="t('designer.clearDefault')" :disable="defaultValueLocked" @click="form.defaultValue = null" />
          </div>
          <div v-if="form.type === 'date' && !defaultDisabled" data-testid="default-today">
            <q-toggle v-model="form.defaultToday" :disable="hasParentDefault || hasDefaultValue" :label="t('designer.defaultToday')" />
            <div v-if="errorFor(error, 'Config.DefaultToday')" class="text-caption text-negative">{{ errorFor(error, 'Config.DefaultToday') }}</div>
          </div>
          <div v-if="canParentDefault" data-testid="parent-default">
            <q-select v-model="form.parentDefault" :options="parentSel.filtered.value" :label="t('designer.parentDefault')"
              :hint="t('designer.parentDefaultHint')" emit-value map-options outlined dense clearable
              :disable="todayOn || hasDefaultValue"
              :error="!!errorFor(error, 'Config.ParentDefaultFieldId')" :error-message="errorFor(error, 'Config.ParentDefaultFieldId')"
              use-input input-debounce="0" fill-input hide-selected @filter="parentSel.onFilter" @popup-hide="parentSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
        </div>

        <div v-if="packageSettings.length" data-testid="package-settings">
          <div class="text-subtitle2">{{ t('designer.packageSettings.title') }}</div>
          <ul class="q-my-xs q-pl-md">
            <li v-for="item in packageSettings" :key="item">{{ item }}</li>
          </ul>
          <div class="text-caption text-muted">{{ t('designer.packageSettings.hint') }}</div>
        </div>

        <OptionEditor v-if="hasOptions && field" :module-key="moduleKey" :field-id="field.id" :options="field.options" :can-add="canAdd" :can-edit="canEdit" />

        <q-expansion-item v-if="field" :label="t('designer.advanced')" dense-toggle data-testid="field-advanced">
          <q-input :model-value="field.key" :label="t('designer.key')" readonly outlined dense class="q-mt-sm" />
        </q-expansion-item>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('designer.close')" @click="emit('update:modelValue', false)" />
        <q-btn v-if="isEdit ? canEdit : canAdd" color="primary" :label="t('designer.save')" :loading="saving" data-testid="field-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
