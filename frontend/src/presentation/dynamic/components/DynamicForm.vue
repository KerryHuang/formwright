<script setup lang="ts">
import { toTypedSchema } from '@vee-validate/zod';
import { useQuasar } from 'quasar';
import { useForm } from 'vee-validate';
import { computed, onMounted, provide, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { defaultChainPatch, isAutoValue } from 'src/domain/dynamic/default-chain';
import { derivedLocks, fillPatch, fillReferenceInfos, fromUserLocks, lockedFillKeys } from 'src/domain/dynamic/fill';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { isInLockedPeriod } from 'src/domain/dynamic/period-lock-types';
import { clearChildren } from 'src/domain/dynamic/parent-filter';
import { sameValue } from 'src/domain/dynamic/same-value';
import { approvalTargets, canAdvance, intersectAllowed, isReadOnlyState, selectableStates } from 'src/domain/dynamic/workflow';
import { isAnnotationField } from 'src/domain/dynamic/annotation';
import { accessLocked, annotationsOpen, cancelledRecord, postedNoticeKey, viewOnly, writableAnnotations } from '../annotation-access';
import type { DetailRowPayload, DynamicRecord, ModuleSchema, ReferenceInfo, SchemaBlock, SchemaField } from 'src/domain/dynamic/types';
import { joinList } from 'src/i18n/translate';
import { attachmentContextKey } from 'src/presentation/dynamic/attachment-context';
import { buildZodSchema } from 'src/presentation/dynamic/build-zod-schema';
import DetailGrid from 'src/presentation/dynamic/details/DetailGrid.vue';
import { fieldColClass, isFullWidth } from 'src/presentation/dynamic/form-layout';
import { buildDetailPayload, clearRowChildren, notifyParentCleared, rowErrors, rowRuleState, subRowErrors, toRowStates, validateRows, type DetailRowState } from 'src/presentation/dynamic/details/detail-rows';
import SubLineDrawer from 'src/presentation/dynamic/details/SubLineDrawer.vue';
import { defaultValueOf } from 'src/presentation/dynamic/field-type-registry';
import { isWritable, ruleStateOf } from 'src/presentation/dynamic/rule-state';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DynamicField from './DynamicField.vue';

const props = defineProps<{
  schema: ModuleSchema;
  mode: 'create' | 'edit';
  record?: DynamicRecord;
  /** Create mode: initial values that override the defaults (e.g. reference prefill). */
  initial?: Record<string, unknown>;
  /**
   * Edit mode: unsaved changes put into the form on open and on every reload (the board's target column). Read-only rules,
   * the workflow lock and change detection still follow `record`, so a target that would lock the record does not lock the form.
   */
  changes?: Record<string, unknown>;
  /** Create mode: reference info for `initial` values (e.g. the prefilled target's title). */
  references?: Record<string, ReferenceInfo>;
  serverErrors?: Record<string, string[]>;
  /** Server errors keyed `details.{childKey}[{i}]...`, `i` indexing the last submitted payload. */
  detailErrors?: Record<string, string[]>;
  saving?: boolean;
  /** The page puts its own Save in a fixed bar and submits this form by id (`canSave` is exposed to decide whether to show it). */
  hideSubmit?: boolean;
}>();
const emit = defineEmits<{
  submit: [values: Record<string, unknown>, details: Record<string, DetailRowPayload[]>];
  /** An attachment upload saved the record on its own; the page must send this rowVersion with the next save. */
  rowVersion: [rowVersion: string];
}>();
// Attachments can only be uploaded to a saved record, so the context exists only in edit mode.
provide(attachmentContextKey, {
  get recordId() { return props.mode === 'edit' ? (props.record?.id ?? null) : null; },
  get moduleKey() { return props.schema.key; },
  onUploaded: (rowVersion) => emit('rowVersion', rowVersion),
});
const { t, locale } = useI18n();
const $q = useQuasar();

const fields = computed(() => props.schema.blocks.flatMap((b) => b.fields));

// Workflow: the status field starts at the initial state on create; later the options and the form follow the stored state.
const workflow = computed(() => props.schema.workflow);
const statusKey = computed(() => workflow.value?.statusFieldKey);

// A contributed field whose app is closed is frozen for everyone; the server rejects any different value with 409.
const lockOf = (f: SchemaField) => f.lockedBy ?? props.record?.lockedBy?.[f.key] ?? null;

function initialValues(): Record<string, unknown> {
  return Object.fromEntries(fields.value.map((f) => [
    f.key,
    (props.mode === 'edit' ? props.record?.values[f.key]
      : lockOf(f) ? null // a frozen field gets no default on create
      : (f.key === props.schema.workflow?.statusFieldKey ? props.schema.workflow.initialState : (props.initial?.[f.key] ?? defaultValueOf(f)))) ?? null,
  ]));
}

let snapshot = initialValues();
/** The form model on open: the record plus the unsaved `changes` (edit mode). */
const openingValues = () => (props.mode === 'edit' && props.changes ? { ...snapshot, ...props.changes } : snapshot);

// Detail rows live outside vee-validate; edit mode starts from the record's rows.
const initialRows = () => Object.fromEntries((props.schema.details ?? []).map((d) => [
  d.moduleKey, toRowStates(props.mode === 'edit' ? props.record?.details?.[d.moduleKey] : undefined),
]));
const detailRows = ref<Record<string, DetailRowState[]>>(initialRows());
const detailScales = ref<Record<string, Map<string, Record<string, number>>>>({});
/** Per detail module, the row uid of each item in the last submitted payload; FormPage maps server errors with it. */
const uidAt = ref<Record<string, string[]>>({});
const rowsTried = ref(false); // client row errors show after the first submit, then follow the edits
const clientRowErrors = computed(() => Object.fromEntries((props.schema.details ?? []).map((d) => [
  d.moduleKey, rowsTried.value ? validateRows(d, detailRows.value[d.moduleKey] ?? [], locale.value, t, detailScales.value[d.moduleKey]) : new Map<string, Record<string, string>>(),
])));
// Server row errors, per detail module; a cell's error is dropped once the user edits it (`_record` stays until the next submit).
const serverRowErrors = ref<Record<string, Map<string, Record<string, string>>>>({});
watch(() => props.detailErrors, (errs) => {
  serverRowErrors.value = Object.fromEntries((props.schema.details ?? []).map((d) => [d.moduleKey, rowErrors(errs, d.moduleKey, uidAt.value[d.moduleKey] ?? [])]));
});
function clearServerCell(childKey: string, uid: string, fieldKey: string) {
  const current = serverRowErrors.value[childKey];
  const row = current?.get(uid);
  if (!row || !(fieldKey in row)) return;
  const { [fieldKey]: _dropped, ...rest } = row;
  const next = new Map(current);
  if (Object.keys(rest).length) next.set(uid, rest);
  else next.delete(uid);
  serverRowErrors.value = { ...serverRowErrors.value, [childKey]: next };
}
// Merged per field: a client error on a row must not hide that row's server errors.
function gridErrors(childKey: string) {
  const out = new Map(serverRowErrors.value[childKey]);
  for (const [uid, errs] of clientRowErrors.value[childKey] ?? []) out.set(uid, { ...out.get(uid), ...errs });
  return out;
}
// 子表（s2g5 C-05）：明細代號 → 明細列 uid → 子表代號 → 上次送出的子表項目各是哪一列（對回伺服器錯誤）
const subUidAt = ref<Record<string, Record<string, Record<string, string[]>>>>({});
/** 抽屜裡列預覽回的逐列小數位；鍵同 clientSubErrors。 */
const subScales = ref<Record<string, Map<string, Record<string, number>>>>({});
/** 抽屜裡試算被拒的列與說明；抽屜關掉就卸載，重開時交回去接著顯示。鍵同 clientSubErrors。 */
const subDenied = ref<Record<string, Map<string, string>>>({});
/** 用戶端驗證：每一列明細底下的子表列，送出過一次之後才顯示。鍵是「明細|列 uid|子表」。 */
const clientSubErrors = computed(() => {
  const out = new Map<string, Map<string, Record<string, string>>>();
  if (!rowsTried.value) return out;
  for (const d of props.schema.details ?? []) {
    for (const row of detailRows.value[d.moduleKey] ?? []) {
      if (row.deleted) continue;
      for (const s of d.details ?? []) {
        const key = `${d.moduleKey}|${row.uid}|${s.moduleKey}`;
        const errs = validateRows(s, row.sub?.[s.moduleKey] ?? [], locale.value, t, subScales.value[key]);
        if (errs.size) out.set(key, errs);
      }
    }
  }
  return out;
});
function subErrorsOf(detailKey: string, uid: string, subKey: string) {
  const server = subRowErrors(serverRowErrors.value[detailKey]?.get(uid), subKey, subUidAt.value[detailKey]?.[uid]?.[subKey] ?? []);
  const rows = new Map(server.rows);
  for (const [subUid, errs] of clientSubErrors.value.get(`${detailKey}|${uid}|${subKey}`) ?? []) rows.set(subUid, { ...rows.get(subUid), ...errs });
  return { rows, whole: server.whole };
}
const subHasError = (detailKey: string, uid: string) => (props.schema.details?.find((d) => d.moduleKey === detailKey)?.details ?? [])
  .some((s) => { const e = subErrorsOf(detailKey, uid, s.moduleKey); return e.rows.size > 0 || e.whole.length > 0; });
function clearServerSubCell(detailKey: string, uid: string, subKey: string, subUid: string, fieldKey: string) {
  const index = subUidAt.value[detailKey]?.[uid]?.[subKey]?.indexOf(subUid) ?? -1;
  if (index >= 0) clearServerCell(detailKey, uid, `details.${subKey}[${index}].${fieldKey}`);
}

/** 開著的子表分配抽屜。 */
const openSub = ref<{ detailKey: string; uid: string; subKey: string } | null>(null);
const drawer = computed(() => {
  const o = openSub.value;
  const detail = o && props.schema.details?.find((d) => d.moduleKey === o.detailKey);
  const sub = detail?.details?.find((s) => s.moduleKey === o!.subKey);
  const visible = o ? (detailRows.value[o.detailKey] ?? []).filter((r) => !r.deleted) : [];
  const rowIndex = visible.findIndex((r) => r.uid === o?.uid);
  return detail && sub && rowIndex >= 0 ? { detail, sub, row: visible[rowIndex]!, rowIndex } : null;
});
function setSubRows(detailKey: string, uid: string, subKey: string, rows: DetailRowState[]) {
  detailRows.value[detailKey] = (detailRows.value[detailKey] ?? []).map((r) => (r.uid === uid ? { ...r, sub: { ...r.sub, [subKey]: rows } } : r));
}

// Declared before useForm so the schema computed can read it; filled right after.
const formValues = ref<Record<string, unknown>>(openingValues());

// ReadOnly rules look at the loaded record only (decision 4); the rest follow the live form values.
const stored = computed(() => (props.mode === 'edit' ? props.record?.values : undefined));
const ruleState = computed(() => ruleStateOf(props.schema, formValues.value, stored.value, { skipComputed: true }));
const storedRuleState = computed(() => stored.value && ruleStateOf(props.schema, stored.value, stored.value, { skipComputed: true }));

// Line-trace derive (s2e §4.3): while the trace has a value its derived fields are locked and filled by the server on save
// (not required-checked here, 走查 W1); the server is the real guard. A follow fromUser field (hr1a) locks the same way.
const derivedFrom = computed(() => new Map([...derivedLocks(fields.value, formValues.value), ...fromUserLocks(fields.value, formValues.value)]));

const chainFilledKeys = computed(() => fields.value.filter((f) => f.config.defaultChain?.length).map((f) => f.key));
const { handleSubmit, values, errors, setErrors, setFieldValue, resetForm } = useForm({
  // Identity `cast`: vee-validate would otherwise rewrite the model with zod-normalized values (e.g. trimmed text).
  validationSchema: computed(() => ({
    ...toTypedSchema(buildZodSchema(props.schema, props.mode, props.record, ruleState.value, {
      storedRuleState: storedRuleState.value, locale: locale.value, t,
      // 帶值鏈欄位由伺服器求值（s3c5 走查）：留空可送出，帶不到時由後端擋
      serverFilled: new Set([...derivedFrom.value.keys(), ...chainFilledKeys.value]),
    })),
    cast: (v: unknown) => v,
  })),
  initialValues: openingValues(),
  // Rule-hidden fields unmount but keep their value; a changed one is still submitted (decision 8).
  keepValuesOnUnmount: true,
});
watch(values, (v) => { formValues.value = v as Record<string, unknown>; }, { deep: true, immediate: true });

const storedStatus = computed(() => (props.mode === 'edit' && statusKey.value ? props.record?.values[statusKey.value] : undefined));
const statusAllowed = computed(() => selectableStates(workflow.value, props.mode, storedStatus.value));
// A read-only state locks everything but the status field (and it only matters when the user can still advance it).
// A record an event has already posted is locked the same way: only the status may change (the cancel flow).
const frozen = computed(() => props.mode === 'edit' && !!props.record?.frozenByEffects);
// 狀態設了可修改的群組、你的群組不在裡面（gr1 K-01，伺服器在單筆讀取帶 stateEditLocked）：同唯讀狀態，只能改狀態
const stateEditLocked = computed(() => props.mode === 'edit' && !!props.record?.stateEditLocked);
// 後端的編輯等級鎖住一般內容（fl1 I-17）：狀態欄位看不到時推不出唯讀狀態，靠它整單鎖住、只開能寫的註記（期間鎖定另有自己的判斷，審查 R6）
const workflowLocked = computed(() => props.mode === 'edit' && (frozen.value || stateEditLocked.value || isReadOnlyState(workflow.value, storedStatus.value)
  || (accessLocked(props.record) && !props.record?.periodLock)));
// 所屬期間已鎖定（s3b §12.1）：只開入帳後仍可補的欄位（審查 P1-07）；其餘欄位、狀態、明細都鎖，伺服器同樣只放行註記
const periodLocked = computed(() => props.mode === 'edit' && !!props.record?.periodLock);
// States reachable only through "submit approval": tell the user where to go instead of leaving them out of the list unexplained.
const approvalHint = computed(() => {
  const status = fields.value.find((f) => f.key === statusKey.value);
  // A target whose label the viewer cannot see would read as a blank name: leave it out.
  const labels = approvalTargets(workflow.value, storedStatus.value)
    .map((v) => resolveI18n(status?.options.find((o) => o.value === v)?.label, locale.value)).filter(Boolean);
  return props.mode === 'edit' && labels.length
    ? t('approval.useSubmitHint', { states: joinList(labels, locale.value) })
    : '';
});
const allowedFor = (f: SchemaField) => {
  const byRules = ruleState.value.allowedOptions.get(f.id);
  return f.key === statusKey.value ? intersectAllowed(byRules, statusAllowed.value) : byRules;
};

// Fill: after a reference with a `fill` config changes, copy values of the picked record into the form (a preview; the server recomputes).
const lockedKeys = computed(() => lockedFillKeys(fields.value));
const fillFields = computed(() => fields.value.filter((f) => f.type === 'reference' && f.reference?.kind === 'module' && f.config.fill?.map.length));
const appliedRef: Record<string, unknown> = Object.fromEntries(fillFields.value.map((f) => [f.key, (props.mode === 'edit' ? snapshot[f.key] : null) ?? null]));
const fillReferences = ref<Record<string, ReferenceInfo>>({});
async function syncFill() {
  for (const f of fillFields.value) {
    const now = values[f.key] ?? null;
    if (JSON.stringify(now) === JSON.stringify(appliedRef[f.key])) continue;
    appliedRef[f.key] = now;
    let source: DynamicRecord | undefined;
    if (now !== null) {
      try { source = await dynamicApi.getRecord(Number(now)); } catch { continue; } // the server judges on save
      if (JSON.stringify(values[f.key] ?? null) !== JSON.stringify(now)) continue; // the user picked another one meanwhile
    }
    const patch = fillPatch(f.config.fill!, source?.values, values as Record<string, unknown>, props.mode === 'edit' ? snapshot : undefined);
    for (const [key, value] of Object.entries(patch)) setFieldValue(key, value);
    fillReferences.value = { ...fillReferences.value, ...fillReferenceInfos(f.config.fill!, patch, source?.references) };
  }
}
watch(() => fillFields.value.map((f) => values[f.key] ?? null), syncFill);
onMounted(syncFill); // a prefilled reference on create

// 表頭帶值鏈預覽（s3c5 走查）：鏈上只有本表頭參照的欄位（例：幣別跟著收款帳戶），選了參照就讀來源帶入；
// 查表、旗標、條件的鏈由伺服器求值。只是預覽，存檔以後端重算為準。編輯時 onCreateOnly 的層不求值（同後端）。
const chainLinks = (f: SchemaField) => (f.config.defaultChain ?? []).filter((l) => props.mode === 'create' || !l.onCreateOnly);
const headerChainFields = computed(() => fields.value.filter((f) => chainLinks(f).length
  && chainLinks(f).every((l) => !l.parent && !l.lookup && !l.flaggedFieldId && !l.when)));
const headerChainRefs = computed(() => [...new Set(headerChainFields.value.flatMap((f) => chainLinks(f).map((l) => `f_${l.refFieldId}`)))]);
/** 上次自動帶入的值：存檔時值還等於它就不送，交後端求值（s3c5 複審必修 4）。 */
let chainAuto: Record<string, unknown> = {};
/** 帶入的參照值的標題（照一般參照的顯示方式，s3c5 走查）。 */
const chainReferences = ref<Record<string, ReferenceInfo>>({});
async function syncHeaderChain() {
  if (!headerChainFields.value.length) return;
  const start = Object.fromEntries(headerChainRefs.value.map((k) => [k, values[k] ?? null]));
  const cache = new Map<number, Promise<DynamicRecord | undefined>>();
  const source = (id: unknown) => {
    const n = Number(id);
    if (id === null || id === undefined || id === '' || !Number.isFinite(n)) return Promise.resolve(undefined);
    if (!cache.has(n)) cache.set(n, dynamicApi.getRecord(n).catch(() => undefined));
    return cache.get(n)!;
  };
  const read = await Promise.all(headerChainFields.value.map((f) => Promise.all(chainLinks(f).map(async (l) => {
    const record = await source(start[`f_${l.refFieldId}`]);
    return { value: record?.values[`f_${l.fieldId}`] ?? null, info: record?.references?.[`f_${l.fieldId}`] };
  }))));
  // 讀來源時使用者又改了參照：放棄這次結果（watch 會再算）
  if (headerChainRefs.value.some((k) => !sameValue(values[k], start[k]))) return;
  headerChainFields.value.forEach((f, i) => {
    const layers = read[i]!;
    for (const [key, value] of Object.entries(defaultChainPatch(f.key, layers.map((l) => l.value), values as Record<string, unknown>,
      props.mode === 'edit' ? snapshot : undefined, chainAuto))) {
      chainAuto[key] = value;
      const { [key]: _old, ...rest } = chainReferences.value;
      const info = layers.find((l) => sameValue(l.value, value))?.info;
      chainReferences.value = value !== null && info ? { ...rest, [key]: info } : rest;
      if (!sameValue(values[key], value)) setFieldValue(key, value);
    }
  });
}
watch(() => headerChainRefs.value.map((k) => JSON.stringify(values[k] ?? null)), () => void syncHeaderChain());
onMounted(() => { if (props.mode === 'create') void syncHeaderChain(); });

const hiddenField = (f: SchemaField) => ruleState.value.hidden.has(f.id);
// Parent filter: a new parent value empties the children (header chain, then every detail row). Only changes made in the form count;
// `lastValues` is reset with the record, so opening or reloading never clears stored values.
const parentWatched = computed(() => [...new Set([
  ...fields.value.flatMap((f) => (f.reference?.parent ? [f.key, f.reference.parent.field] : [])),
  ...(props.schema.details ?? []).flatMap((d) => d.fields.flatMap((f) => (f.reference?.parent?.scope === 'header' ? [f.reference.parent.field] : []))),
])]);
let lastValues: Record<string, unknown> = { ...openingValues() };
watch(() => parentWatched.value.map((k) => JSON.stringify(values[k] ?? null)), () => {
  const changed = parentWatched.value.filter((k) => !sameValue(values[k], lastValues[k]));
  lastValues = { ...(values as Record<string, unknown>) };
  if (!changed.length) return;
  const header = clearChildren(fields.value, lastValues, changed, (f) => !fieldReadonly(f), { baseline: props.mode === 'edit' ? snapshot : undefined });
  for (const [key, value] of Object.entries(header.patch)) {
    lastValues[key] = value;
    setFieldValue(key, value);
  }
  const headerChanged = new Set([...changed, ...Object.keys(header.patch)]);
  const cleared = [...header.cleared];
  if (!readOnlyForm.value && !workflowLocked.value && !detailRowsLocked.value) {
    for (const d of props.schema.details ?? []) {
      detailRows.value[d.moduleKey] = (detailRows.value[d.moduleKey] ?? []).map((row) => {
        const result = clearRowChildren(d, row, [], headerChanged);
        cleared.push(...result.cleared);
        for (const key of Object.keys(result.patch)) clearServerCell(d.moduleKey, row.uid, key);
        return result.row;
      });
    }
  }
  notifyParentCleared($q.notify, cleared, locale.value, t);
});
// After an approval the server locks these fields (and the detail rows); the status field is never on the list, so unlocking transitions stay possible.
// 期間鎖定（s3b §12.1）：依據欄位選到鎖定日以前，欄位下方立即提示；存檔時後端 400 訂在同一欄位
function periodLockHint(f: SchemaField): string | undefined {
  const hit = (props.schema.periodLocks ?? []).find((p) => p.dateField === f.key && isInLockedPeriod(values[f.key], p.lockedThrough));
  return hit && t('periodLocks.dateHint', { name: resolveI18n(hit.name, locale.value), date: hit.lockedThrough });
}
const approvalLockedKeys = computed(() => new Set(props.mode === 'edit' ? props.record?.approvalLock?.fieldKeys ?? [] : []));
const detailRowsLocked = computed(() => props.mode === 'edit' && !!props.record?.approvalLock?.detailRowsLocked);
// 已記帳或唯讀狀態的記錄改狀態（s2e §4.13，代做 #8 主控裁決；唯讀狀態見 fl1 第三次複審 R3）：與後端 EventFactLock.RequiredByStatusChange 同一份判斷——
// 以「保存值＋新狀態」投影求值（不看表單即時值；保存值含伺服器算好的公式，所以不略過計算欄位條件），
// 只放行因這次改狀態才變必填、且保存值為空的欄位
const isEmptyValue = (v: unknown) => v === undefined || v === null || v === '' || (Array.isArray(v) && v.length === 0);
const requiredByStatusIds = computed(() => {
  const saved = stored.value;
  const key = statusKey.value;
  if (!workflowLocked.value || !saved || !key) return new Set<number>();
  const next = formValues.value[key];
  if (next === saved[key]) return new Set<number>();
  const now = ruleStateOf(props.schema, { ...saved, [key]: next }, saved).required;
  const before = ruleStateOf(props.schema, saved, saved).required;
  return new Set(fields.value.filter((f) => now.has(f.id) && !before.has(f.id) && isEmptyValue(saved[f.key])).map((f) => f.id));
});
const requiredByStatus = (f: SchemaField) => requiredByStatusIds.value.has(f.id);
// 入帳後仍可補的註記欄位（fl1 F-01）：已記帳、唯讀但不是取消類的狀態（I-07 B'）、期間鎖定時照開；取消類狀態與不在可修改群組時照鎖（D-05）。
// 和詳細頁同一份判斷（annotation-access，審查 P1-07、N7），和後端 EventFactLock.AnnotationKeysOf 同一份規則
const annotationOpen = computed(() => props.mode === 'edit' && annotationsOpen(props.schema, props.record));
const isAnnotation = (f: SchemaField) => isAnnotationField(f, workflow.value);
const annotationsWritable = computed(() => props.mode === 'edit' && writableAnnotations(props.schema, props.record, formValues.value, ruleState.value).length > 0);
const annotationEditable = (f: SchemaField) => annotationOpen.value && isAnnotation(f);
// 取消類狀態：註記也照鎖，提示改說取消（審查 N7 走查第 1 項）；狀態欄位看不到時不判斷，用一般唯讀提示（R5）
const cancelled = computed(() => props.mode === 'edit' && cancelledRecord(props.schema, props.record));
// 這筆鎖住（已記帳、唯讀狀態、期間鎖定）時才標「可補」，而且只標實際能寫的（走查第 2 項）
const annotationHinted = (f: SchemaField) => (frozen.value || workflowLocked.value || periodLocked.value) && isAnnotation(f) && !fieldReadonly(f);
const referenceLocked = (f: SchemaField) => props.mode === 'edit' && !!props.record?.lockedByReference?.includes(f.key);
/** 候選取自本筆明細列的挑選器（品項的庫存、採購、銷售單位）。 */
const selfRowsOf = (f: SchemaField) => (f.reference?.lookupSelf ? {
  details: Object.fromEntries(Object.entries(detailRows.value).map(([key, rows]) => [key, rows.filter((r) => !r.deleted).map((r) => r.values)])),
  own: values as Record<string, unknown>,
} : undefined);
const fieldReadonly = (f: SchemaField) => referenceLocked(f) || !!lockOf(f) || approvalLockedKeys.value.has(f.key) || !isWritable(f, ruleState.value) || lockedKeys.value.has(f.key) || derivedFrom.value.has(f.key) || (workflowLocked.value && f.key !== statusKey.value && !requiredByStatus(f) && !annotationEditable(f))
  // 鎖住又轉不出去的狀態（例：已取消）：狀態下拉也停用，不讓人選了才被後端擋（走查第 3 項）
  || (workflowLocked.value && f.key === statusKey.value && !canAdvance(workflow.value, storedStatus.value))
  || (periodLocked.value && !annotationEditable(f));
/** Names of the closed apps whose fields are shown in this block. */
const blockLocks = (b: SchemaBlock) => [...new Set(b.fields.filter((f) => !hiddenField(f)).map(lockOf)
  .filter((l) => l !== null).map((l) => resolveI18n(l.appName, locale.value)))];
const visibleBlocks = computed(() => props.schema.blocks.filter((b) => b.fields.some((f) => !hiddenField(f))));
const readOnlyForm = computed(() => ruleState.value.readOnlyAll);
/** 已記帳的單據仍可手記履約欄位的列（s2e §4.13）：明細只開這些格子，存檔鈕照常可按。 */
// 已記帳的表頭只開可手記的履約格子（s2e §4.13）；唯讀狀態時既有守衛先擋，例外不適用（第 4 點）
// 所屬期間已鎖定時不開手記：期間鎖的豁免只給純補註記的請求（審查 N2）
const manualTraceOpen = computed(() => frozen.value && !periodLocked.value && !detailRowsLocked.value && !isReadOnlyState(workflow.value, storedStatus.value)
  && Object.values(detailRows.value).some((rows) => rows.some((r) => !r.deleted && !!r.manualTraceFields?.length)));
const canSave = computed(() => !readOnlyForm.value && props.record?.editAccess !== 'none' && (periodLocked.value ? annotationsWritable.value
  : !workflowLocked.value || canAdvance(workflow.value, storedStatus.value) || manualTraceOpen.value || annotationsWritable.value));
defineExpose({ uidAt, canSave });
// Server errors as last received. vee-validate rewrites its own error bag on every validation, so the ones that are
// not shown inline (record-level, or keyed to a field that is not rendered) are kept here until the next submit.
const serverBanner = ref<Record<string, string>>({});
// Errors nobody can see inline (record-level, or keyed to a field that is not rendered) go to the top banner.
const bannerLines = computed(() => {
  const shown = new Set(visibleBlocks.value.flatMap((b) => b.fields.filter((f) => !hiddenField(f)).map((f) => f.key)));
  const byKey = new Map(fields.value.map((f) => [f.key, f]));
  const kept = Object.fromEntries(Object.entries(serverBanner.value).filter(([k]) => !shown.has(k)));
  return Object.entries({ ...errors.value, ...kept }).flatMap(([key, msg]) => {
    if (!msg) return [];
    if (key === '_record') return [msg];
    const f = byKey.get(key);
    return f && !shown.has(key) ? [`${resolveI18n(f.label, locale.value)}：${msg}`] : [];
  });
});

const submitValid = handleSubmit((parsed) => {
  if (readOnlyForm.value) return; // Enter in an input can still submit a form without a save button
  if (Object.values(clientRowErrors.value).some((m) => m.size) || clientSubErrors.value.size) return;
  const details: Record<string, DetailRowPayload[]> = {};
  const at: Record<string, string[]> = {};
  const subAt: Record<string, Record<string, Record<string, string[]>>> = {};
  for (const [key, rows] of Object.entries(detailRows.value)) {
    const { items, uidAt: uids, subUidAt: subs } = buildDetailPayload(rows);
    if (items.length) {
      details[key] = items;
      at[key] = uids;
      subAt[key] = subs;
    }
  }
  uidAt.value = at;
  subUidAt.value = subAt;
  // 還等於自動帶入值的欄位不送，交後端照鏈求值（s3c5 複審必修 4）
  const auto = (key: string) => isAutoValue(key, values as Record<string, unknown>, chainAuto);
  if (props.mode === 'create') return emit('submit', Object.fromEntries(Object.entries(parsed).filter(([key]) => !auto(key))), details);
  // Compare the form model, not zod's normalized output (R23h).
  const changed = fields.value.filter((f) => !sameValue(values[f.key], snapshot[f.key]) && !auto(f.key));
  emit('submit', Object.fromEntries(changed.map((f) => [f.key, parsed[f.key]])), details);
});
const onSubmit = (e?: Event) => {
  rowsTried.value = true;
  serverBanner.value = {};
  return submitValid(e);
};

watch(() => props.serverErrors, (errs) => {
  if (!errs) return;
  const joined = Object.fromEntries(Object.entries(errs).map(([k, v]) => [k, v.join('；')]));
  serverBanner.value = joined;
  setErrors(joined);
});

// A reloaded record (e.g. after a 409) replaces the form's values and the change-detection baseline.
watch(() => props.record, () => {
  snapshot = initialValues();
  const opening = openingValues();
  lastValues = { ...opening };
  for (const f of fillFields.value) appliedRef[f.key] = snapshot[f.key] ?? null; // a reload is not a user pick
  chainAuto = {};
  chainReferences.value = {};
  resetForm({ values: opening });
  detailRows.value = initialRows();
  uidAt.value = {};
  subUidAt.value = {};
  subScales.value = {};
  subDenied.value = {};
  openSub.value = null;
  serverRowErrors.value = {};
  rowsTried.value = false;
});
</script>

<template>
  <form class="dynamic-form q-gutter-md" @submit.prevent="onSubmit">
    <div v-if="readOnlyForm" class="text-warning" data-testid="record-readonly">{{ t('dynamic.recordReadOnly') }}</div>
    <div v-if="mode === 'edit' && record?.periodLock" class="text-warning" data-testid="period-lock-readonly">
      {{ t(`periodLocks.${record.periodLock.header ? 'headerBanner' : 'recordBanner'}${annotationsWritable ? 'Annotation' : ''}`, { name: resolveI18n(record.periodLock.name, locale), date: record.periodLock.lockedThrough }) }}
    </div>
    <div v-if="cancelled && (frozen || workflowLocked)" class="text-warning" data-testid="cancelled-readonly">{{ t('docflow.cancelledReadOnly') }}</div>
    <!-- 編輯等級 none 時說「只能檢視」，不說「只能變更狀態」（第四次複審 M3） -->
    <div v-else-if="frozen" class="text-warning" data-testid="frozen-readonly">{{ t(annotationsWritable ? 'ledger.frozen' : viewOnly(record) ? 'docflow.recordLockedForYou' : postedNoticeKey(schema, storedStatus, manualTraceOpen)) }}</div>
    <div v-else-if="workflowLocked" class="text-warning" data-testid="workflow-readonly">
      <!-- 狀態欄位看不到時 schema 不帶狀態機：提示不帶狀態或原因（gr1 P1-05、fl1 R5） -->
      {{ stateEditLocked && !isReadOnlyState(workflow, storedStatus) ? t(workflow ? 'docflow.stateLockedForYou' : 'docflow.recordLockedForYou')
        : !workflow ? t(annotationsWritable ? 'docflow.recordAnnotationOnly' : 'docflow.recordLockedForYou')
          : t(annotationsWritable ? 'docflow.readOnlyStateAnnotation' : 'docflow.readOnlyState') }}
    </div>
    <div v-if="bannerLines.length" class="text-negative" data-testid="record-error">
      <div v-for="line in bannerLines" :key="line">{{ line }}</div>
    </div>
    <q-expansion-item
      v-for="block in visibleBlocks" :key="block.id" :default-opened="!block.collapsed"
      :label="resolveI18n(block.label, locale)" header-class="text-subtitle1" bordered expand-separator
    >
      <div class="q-pa-md">
        <div v-for="app in blockLocks(block)" :key="app" class="text-warning text-caption q-mb-sm" data-testid="app-closed-lock">
          {{ t('dynamic.appClosedLock', { app }) }}
        </div>
        <div class="row q-col-gutter-md">
          <template v-for="f in block.fields" :key="f.key">
            <div v-if="!hiddenField(f)" :class="fieldColClass(block.columns, isFullWidth(f))">
              <div v-if="approvalLockedKeys.has(f.key)" class="row items-center no-wrap text-caption text-muted q-mb-xs" :data-testid="`approval-lock-${f.key}`">
                <q-icon name="lock" size="xs" class="q-mr-xs" aria-hidden="true" />
                <span>{{ t('approval.lockedHint') }}</span>
              </div>
              <DynamicField
                :field="f" :readonly="fieldReadonly(f)"
                :required="(ruleState.required.has(f.id) || f.key === statusKey) && !fieldReadonly(f)" :allowed-options="allowedFor(f)"
                :reference="fillReferences[f.key] ?? chainReferences[f.key] ?? (record?.references ?? references)?.[f.key]"
                :parent-value="f.reference?.parent ? values[f.reference.parent.field] : undefined" :self-rows="selfRowsOf(f)"
              />
              <div v-if="annotationHinted(f)" class="text-caption text-muted q-mt-xs" :data-testid="`annotation-hint-${f.key}`">{{ t('ledger.annotationHint') }}</div>
              <div v-if="periodLockHint(f)" class="text-caption text-warning q-mt-xs" :data-testid="`period-lock-hint-${f.key}`">{{ periodLockHint(f) }}</div>
              <div v-if="referenceLocked(f)" class="text-caption text-muted q-mt-xs" :data-testid="`reference-lock-${f.key}`">{{ t('dynamic.lockedByReference') }}</div>
              <div v-if="derivedFrom.get(f.key)" class="text-caption text-muted q-mt-xs" :data-testid="`derived-hint-${f.key}`">
                {{ t('dynamic.derivedFrom', { field: resolveI18n(derivedFrom.get(f.key), locale) }) }}
              </div>
              <div v-if="f.key === statusKey && approvalHint" class="text-caption text-muted q-mt-xs" data-testid="approval-use-submit-hint">{{ approvalHint }}</div>
            </div>
          </template>
        </div>
      </div>
    </q-expansion-item>
    <DetailGrid
      v-for="d in schema.details ?? []" :key="d.moduleKey" :detail="d" :model-value="detailRows[d.moduleKey] ?? []"
      :readonly="readOnlyForm || workflowLocked || periodLocked || detailRowsLocked" :manual-only="!readOnlyForm && manualTraceOpen" :errors="gridErrors(d.moduleKey)" :header-values="formValues" :header-fields="fields" @update:model-value="(rows) => (detailRows[d.moduleKey] = rows)"
      @edit-cell="(uid, key) => clearServerCell(d.moduleKey, uid, key)" @scales="(s) => (detailScales[d.moduleKey] = s)"
      :sub-has-error="(uid: string) => subHasError(d.moduleKey, uid)" @open-sub="(uid, subKey) => (openSub = { detailKey: d.moduleKey, uid, subKey })"
    />
    <SubLineDrawer
      v-if="drawer && openSub" :model-value="true" :detail="drawer.detail" :row="drawer.row" :row-index="drawer.rowIndex" :sub="drawer.sub"
      :readonly="readOnlyForm || workflowLocked || periodLocked || detailRowsLocked || rowRuleState(drawer.detail, drawer.row).readOnlyAll"
      :manual-only="!readOnlyForm && manualTraceOpen" :errors="subErrorsOf(openSub.detailKey, openSub.uid, openSub.subKey).rows"
      :whole-errors="subErrorsOf(openSub.detailKey, openSub.uid, openSub.subKey).whole" :header-values="formValues" :header-fields="fields"
      @update:model-value="(v) => { if (!v) openSub = null; }"
      @update:rows="(rows) => setSubRows(openSub!.detailKey, openSub!.uid, openSub!.subKey, rows)"
      @edit-cell="(subUid, key) => clearServerSubCell(openSub!.detailKey, openSub!.uid, openSub!.subKey, subUid, key)"
      @scales="(sc) => (subScales[`${openSub!.detailKey}|${openSub!.uid}|${openSub!.subKey}`] = sc)"
      :initial-denied="subDenied[`${openSub.detailKey}|${openSub.uid}|${openSub.subKey}`]"
      @denied="(d) => (subDenied[`${openSub!.detailKey}|${openSub!.uid}|${openSub!.subKey}`] = d)"
    />
    <q-btn v-if="canSave && !hideSubmit" type="submit" color="primary" :label="t('dynamic.save')" :loading="saving" />
  </form>
</template>
