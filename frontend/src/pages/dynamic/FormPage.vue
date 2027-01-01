<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, onBeforeUnmount, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { useRecord, useSaveRecord } from 'src/application/dynamic/queries/records-queries';
import { useModuleSchema } from 'src/application/dynamic/queries/schema-queries';
import PopupSelect from 'src/components/framework/PopupSelect.vue';
import RecordHeaderBar, { type HeaderAction } from 'src/presentation/dynamic/components/RecordHeaderBar.vue';
import DynamicForm from 'src/presentation/dynamic/components/DynamicForm.vue';
import { isStale, messagesOutside } from 'src/presentation/dynamic/designer/api-error';
import { parseDetailKey } from 'src/presentation/dynamic/details/detail-rows';
import type { DetailRowPayload, ModuleSchema, ReferenceInfo } from 'src/domain/dynamic/types';
import RecordUnavailable from 'src/presentation/dynamic/components/RecordUnavailable.vue';
import { unavailableView, type UnavailableKind } from 'src/presentation/dynamic/unavailable';
import { useSends } from 'src/presentation/dynamic/pending-sends';
import { useLeaveNotify } from 'src/presentation/dynamic/use-leave-notify';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { joinList } from 'src/i18n/translate';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';

const { t, locale } = useI18n();
const $q = useQuasar();
const route = useRoute();
const router = useRouter();
const moduleKey = computed(() => String(route.params.moduleKey));
const recordId = computed(() => Number(route.params.id));
const isEdit = computed(() => route.params.id !== undefined);

const schemaQuery = useModuleSchema(moduleKey);
const recordQuery = useRecord(recordId, true);
const save = useSaveRecord();
const serverErrors = ref<Record<string, string[]>>();
const detailErrors = ref<Record<string, string[]>>();
const form = ref<InstanceType<typeof DynamicForm>>();
const { sending, begin } = useSends();
const source = computed(() => (isEdit.value ? `edit:${recordId.value}` : `create:${moduleKey.value}`));
const saving = computed(() => sending(source.value));
// 換到另一筆、另一個模組時元件會沿用，算另一次打開：表單重新掛載，上一張的錯誤與通知上的「重新載入」不作用到這一張
const visit = ref(0);
watch([moduleKey, recordId], () => {
  visit.value++;
  serverErrors.value = undefined;
  detailErrors.value = undefined;
  hostError.value = undefined;
  hostKey.value = null;
}, { flush: 'sync' });
onBeforeUnmount(() => { visit.value++; });
const { watchLeave, notifyLeft, openResult } = useLeaveNotify();
// Set by an attachment upload (it bumps the stored rowVersion); a reloaded record supersedes it.
const uploadedRowVersion = ref<string>();
watch(() => recordQuery.data.value?.rowVersion, () => { uploadedRowVersion.value = undefined; });

const isExtensionNew = computed(() => !isEdit.value && schemaQuery.data.value?.kind === 'extension');
const hostKey = ref<string | null>(null);
const hostError = ref<string>();
const hostLightUrl = computed(() => `/entities/${schemaQuery.data.value?.hostEntityKey}/light`);

// ?prefill={fieldKey}:{value}: only reference fields of this module; module targets take a number.
const prefill = computed<Record<string, unknown>>(() => {
  const raw = route.query.prefill;
  const text = Array.isArray(raw) ? raw[0] : raw;
  const i = text?.indexOf(':') ?? -1;
  if (!text || i < 0) return {};
  const field = schemaQuery.data.value?.blocks.flatMap((b) => b.fields).find((f) => f.key === text.slice(0, i) && f.type === 'reference');
  const value = text.slice(i + 1);
  if (!field || !value) return {};
  if (field.reference?.kind !== 'module') return { [field.key]: value };
  const n = Number(value);
  return Number.isNaN(n) ? {} : { [field.key]: n };
});

// A reverse-tab prefill carries only the target id; fetch the target so the field shows its title, not the id.
const prefillTarget = computed(() => {
  const [key, value] = Object.entries(prefill.value)[0] ?? [];
  const field = schemaQuery.data.value?.blocks.flatMap((b) => b.fields).find((f) => f.key === key);
  return field?.reference?.kind === 'module' ? { key: key!, id: Number(value) } : undefined;
});
const targetQuery = useRecord(computed(() => prefillTarget.value?.id ?? Number.NaN));
// 已經不存在的那一筆：再次讀到才恢復，之後遇到別的失敗也不能把快取的舊標題放回來（#634）
const targetGone = ref<number>();
watch([() => (targetQuery.error.value as ApiError | null)?.status, () => targetQuery.isSuccess.value, () => prefillTarget.value?.id], ([failed, found, id]) => {
  if (failed === 404) targetGone.value = id;
  else if (found) targetGone.value = undefined;
}, { immediate: true, flush: 'sync' });
const prefillReferences = computed<Record<string, ReferenceInfo> | undefined>(() => {
  const target = prefillTarget.value;
  if (!target) return undefined;
  const key = String(target.id);
  // 重抓失敗時快取仍留著舊資料：刪掉或沒權限了就不能再顯示舊標題
  if (targetGone.value === target.id) return { [target.key]: { key, state: 'missing' } };
  if (targetQuery.data.value && !targetQuery.forbidden.value) return { [target.key]: { key, title: targetQuery.data.value.title, state: 'ok' } };
  return targetQuery.error.value ? { [target.key]: { key, state: 'restricted' } } : undefined;
});

const status = (e: unknown) => (e as ApiError | null)?.status;
const schemaMissing = computed(() => status(schemaQuery.error.value) === 404);
const recordMissing = computed(() => isEdit.value && (status(recordQuery.error.value) === 404
  || (!!recordQuery.data.value && recordQuery.data.value.moduleKey !== moduleKey.value)));
const lacksPermission = computed(() => {
  const p = schemaQuery.data.value?.permissions;
  return !!p && !(isEdit.value ? p.edit : p.add);
});
const forbidden = computed(() => isForbidden(schemaQuery.error.value) || (isEdit.value && isForbidden(recordQuery.error.value)) || lacksPermission.value);
const failed = computed(() => !forbidden.value && !schemaMissing.value && !recordMissing.value
  && (!!schemaQuery.error.value || (isEdit.value && !!recordQuery.error.value)));
const ready = computed(() => schemaQuery.data.value && (!isEdit.value || recordQuery.data.value));
// An approval in progress makes the record read-only (PUT answers 409): say so instead of showing a form that cannot be saved.
const approvalPending = computed(() => isEdit.value && recordQuery.data.value?.approval?.status === 'pending');
const backPath = computed(() => (isEdit.value ? `/dynamic/${moduleKey.value}/${recordId.value}` : `/dynamic/${moduleKey.value}`));
const back = () => router.push(backPath.value);

const moduleName = computed(() => resolveI18n(schemaQuery.data.value?.name, locale.value));
// Why the page cannot show the form (the order below is the display priority); undefined = nothing is wrong.
const problem = computed<UnavailableKind | undefined>(() => {
  if (lacksPermission.value) return isEdit.value ? 'editForbidden' : 'addForbidden';
  if (forbidden.value) return 'forbidden';
  if (schemaMissing.value) return 'moduleMissing';
  if (recordMissing.value) return 'recordMissing';
  return failed.value ? 'failed' : undefined;
});
// Without the module name (schema pending or failed) the view uses generic wording and goes home; it follows the schema when it answers.
const unavailable = computed(() => problem.value
  && unavailableView(problem.value, { t, moduleKey: moduleKey.value, moduleName: moduleName.value, schemaRead: !!schemaQuery.data.value?.permissions }));
function retry() {
  if (schemaQuery.error.value) void schemaQuery.refetch();
  if (isEdit.value && recordQuery.error.value) void recordQuery.refetch();
}
const FORM_ID = 'record-form';
// The Save button sits in the fixed bar, outside the form: it submits the form by id, so validation and the saving state stay in DynamicForm.
// `form` is undefined until the form is mounted, and absent while an approval in progress replaces it, so Save shows only when the form could save.
/** 計畫的執行紀錄（s4p4）：新增就是執行計畫，只能填備註；結果欄位與明細由計畫寫入，表單不列。 */
const plan = computed(() => schemaQuery.data.value?.plan);
const formSchema = computed<ModuleSchema | undefined>(() => {
  const s = schemaQuery.data.value;
  if (!s?.plan) return s;
  const blocks = s.blocks.map((b) => ({ ...b, fields: b.fields.filter((f) => f.key === s.plan!.noteFieldKey) })).filter((b) => b.fields.length);
  return { ...s, blocks, rules: [], details: undefined };
});
const planAction = computed(() => resolveI18n(plan.value?.action ?? undefined, locale.value) || t('plans.run'));
const running = computed(() => !!plan.value && !isEdit.value && saving.value);
const headerActions = computed<HeaderAction[]>(() => {
  const list: HeaderAction[] = [{ key: 'cancel', label: t('dynamic.cancel'), flat: true, bottom: true, testid: 'form-cancel', run: back }];
  if (plan.value && !isEdit.value) {
    list.push({
      key: 'save', label: running.value ? t('plans.running') : planAction.value, color: 'primary', bottom: true, testid: 'form-save',
      submitForm: FORM_ID, disable: running.value,
    });
  } else if (!approvalPending.value && form.value?.canSave) {
    list.push({ key: 'save', label: t('dynamic.save'), color: 'primary', bottom: true, testid: 'form-save', submitForm: FORM_ID, loading: saving.value });
  }
  return list;
});

// A `details.` key counts as shown when it points at a submitted row and a field of that detail (or the row itself).
function shownOnRow(key: string): boolean {
  const p = parseDetailKey(key);
  const detail = p && schemaQuery.data.value?.details?.find((d) => d.moduleKey === p.childKey);
  return !!detail && p!.index < (form.value?.uidAt[p!.childKey]?.length ?? 0)
    && (p!.fieldKey === '_record' || detail.fields.some((f) => f.key === p!.fieldKey));
}

/** 離開後才回來的失敗原因：表單已經不在，欄位錯誤要寫出是哪一欄。 */
function leftReasons(err: ApiError, schema: ModuleSchema | undefined): string[] {
  if (isStale(err)) return [t('dynamic.stale')];
  const reasons = Object.entries(err.errors ?? {}).map(([key, messages]) => {
    const p = parseDetailKey(key);
    const detail = p && schema?.details?.find((d) => d.moduleKey === p.childKey);
    const field = (detail ? detail.fields : schema?.blocks.flatMap((b) => b.fields))?.find((f) => f.key === (p?.fieldKey ?? key));
    const label = [detail?.name, field?.label].filter((x) => x).map((x) => resolveI18n(x, locale.value)).join(' ');
    return label ? `${label}${t('tasks.colon')}${joinList(messages)}` : joinList(messages);
  });
  return reasons.length ? reasons : [err.message || t('designer.saveFailed')];
}

async function onSubmit(values: Record<string, unknown>, details: Record<string, DetailRowPayload[]>) {
  if (saving.value) return; // 送出中不清錯誤、不導頁；真正的攔截在 begin
  serverErrors.value = undefined;
  detailErrors.value = undefined;
  const sentDetails = Object.keys(details).length ? details : undefined;
  if (isEdit.value && Object.keys(values).length === 0 && !sentDetails) return back();
  if (isExtensionNew.value && !hostKey.value) {
    hostError.value = t('designer.extension.hostEntityRequired');
    return;
  }
  // 換到另一筆時元件會沿用：通知要用的字、結果頁送出前就記下
  const edited = isEdit.value ? { name: recordQuery.data.value!.title || `#${recordId.value}` } : undefined;
  const module = { key: moduleKey.value, name: moduleName.value, schema: schemaQuery.data.value };
  const mine = visit.value;
  const body = isEdit.value
    ? { moduleKey: module.key, id: recordId.value, values, rowVersion: uploadedRowVersion.value ?? recordQuery.data.value!.rowVersion, details: sentDetails }
    : { moduleKey: module.key, values, ...(isExtensionNew.value && { hostKey: hostKey.value! }), details: sentDetails };
  const send = begin(source.value, body);
  if (!send) return;
  const trip = watchLeave();
  try {
    const rec = await save.mutateAsync({ ...body, idempotencyKey: send.key });
    send.succeeded();
    const title = rec.title || `#${rec.id}`;
    const left = () => notifyLeft('positive', edited ? t('designer.leftSaved', edited) : t('dynamic.left.created', { module: module.name, title }));
    const place = await trip.where();
    if (place === 'left') left();
    if (place === 'here') await openResult(trip, `/dynamic/${module.key}/${rec.id}`, title, left);
  } catch (e) {
    const err = e as ApiError;
    send.rejected(err.status);
    const place = await trip.where();
    if (place === 'left') {
      notifyLeft('negative', edited ? t('designer.leftFailed', edited) : t('dynamic.left.createFailed', { module: module.name }), leftReasons(err, module.schema));
    }
    if (place !== 'here') return;
    if (err.status === 400 && err.errors) {
      const { hostKey: hostMessages, ...fieldErrors } = err.errors;
      if (hostMessages) hostError.value = joinList(hostMessages);
      const entries = Object.entries(fieldErrors);
      serverErrors.value = Object.fromEntries(entries.filter(([k]) => !k.startsWith('details.')));
      detailErrors.value = Object.fromEntries(entries.filter(([k]) => k.startsWith('details.')));
      // Keys that no rendered field shows (stale schema, model-binding errors): surface them and reload the schema.
      const keys = ['_record', ...(schemaQuery.data.value?.blocks.flatMap((b) => b.fields.map((f) => f.key)) ?? []), // _record is shown at the top of the form
        ...entries.map(([k]) => k).filter(shownOnRow)];
      const rest = messagesOutside(fieldErrors, keys);
      if (rest.length) {
        $q.notify({ type: 'negative', message: joinList(rest) });
        void schemaQuery.refetch();
      }
    }
    else if (err.status === 409 && err.message && !isStale(err)) {
      if (isExtensionNew.value) hostError.value = err.message;
      else $q.notify({ type: 'warning', message: err.message });
    } else if (err.status === 409 && isEdit.value) {
      $q.notify({
        type: 'warning', message: t('dynamic.stale'),
        actions: [{ label: t('dynamic.reload'), color: 'white', handler: () => { if (visit.value !== mine) return; serverErrors.value = undefined; detailErrors.value = undefined; void recordQuery.refetch(); } }],
      });
    } else $q.notify({ type: 'negative', message: err.message ?? t('designer.saveFailed') });
  } finally {
    trip.stop();
    send.end();
  }
}
</script>

<template>
  <q-page padding :style="$q.screen.lt.sm ? 'padding-bottom: calc(88px + env(safe-area-inset-bottom))' : undefined">
    <RecordUnavailable v-if="unavailable" v-bind="unavailable" :retry="problem === 'failed' ? retry : undefined" />
    <template v-else-if="ready">
      <RecordHeaderBar
        :back-label="moduleName" :back-to="backPath" :back-aria-label="t('dynamic.backTo', { module: moduleName })"
        :title="plan && !isEdit ? planAction : t(isEdit ? 'dynamic.editOf' : 'dynamic.newOf', { module: moduleName })" title-testid="module-title" :actions="headerActions"
      />
      <div v-if="approvalPending" class="row items-center no-wrap text-muted" data-testid="approval-pending-readonly">
        <q-icon name="lock" class="q-mr-sm" />
        <span>{{ t('approval.pendingReadOnly') }}</span>
      </div>
      <template v-else>
        <PopupSelect
          v-if="isExtensionNew" v-model="hostKey" :light-url="hostLightUrl" value-kind="string" :label="t('designer.extension.hostEntity')"
          :error="hostError" required class="q-mb-md" @update:model-value="hostError = undefined"
        />
        <div v-if="plan?.hint && !isEdit" class="text-muted q-mb-md" style="overflow-wrap: anywhere" data-testid="plan-hint">{{ resolveI18n(plan.hint, locale) }}</div>
        <DynamicForm
          id="record-form" :key="visit" ref="form" hide-submit :schema="formSchema!" :mode="isEdit ? 'edit' : 'create'" :record="isEdit ? recordQuery.data.value : undefined" :initial="prefill" :references="prefillReferences"
          :server-errors="serverErrors" :detail-errors="detailErrors" :saving="saving" @submit="onSubmit" @row-version="(v) => (uploadedRowVersion = v)"
        />
      </template>
    </template>
  </q-page>
</template>
