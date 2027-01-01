<script setup lang="ts">
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { useQueryClient } from '@tanstack/vue-query';
import { useQuasar } from 'quasar';
import { useForm } from 'vee-validate';
import { computed, nextTick, reactive, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useConversionInputs, useConvertRecord } from 'src/application/dynamic/queries/conversions-queries';
import { recheckRecord } from 'src/application/dynamic/queries/records-queries';
import { fetchModuleSchema, useModuleSchema } from 'src/application/dynamic/queries/schema-queries';
import { canConvert, convertLines, defaultQuantities, groupPreview, lineErrorKey, quantityErrors, serverLineErrors } from 'src/domain/dynamic/conversion';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { ConversionLineStatus, ConvertBody, ConvertedTargetResult, DynamicRecord, ModuleSchema, RecordConversion, SchemaField } from 'src/domain/dynamic/types';
import DynamicField from 'src/presentation/dynamic/components/DynamicField.vue';
import { isStale, messagesOutside } from 'src/presentation/dynamic/designer/api-error';
import { useDialogParents } from 'src/presentation/dynamic/use-dialog-parents';
import { useSends } from 'src/presentation/dynamic/pending-sends';
import { useLeaveNotify } from 'src/presentation/dynamic/use-leave-notify';
import { joinList } from 'src/i18n/translate';
import type { ApiError } from 'src/services/api/http';
import { useSessionNotify, useSessionToast } from 'src/stores/session-notices';

const props = defineProps<{ modelValue: boolean; recordId: number; rowVersion: string; conversion: RecordConversion }>();
const emit = defineEmits<{ 'update:modelValue': [open: boolean] }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const toast = useSessionToast();
const notifyKept = useSessionNotify();
const { watchLeave, openResult } = useLeaveNotify(() => [['record', props.recordId]]);
const notifyError = useNotifyError();
const qc = useQueryClient();
const convert = useConvertRecord();

const lines = computed(() => props.conversion.lines);
// 手機寬度（< 600px，ux1）：明細改一列一張卡片、視窗全螢幕，不橫捲
const phone = computed(() => $q.screen.lt.sm);

// Required target header fields the copy cannot supply: the user fills them here (sent as `values`, under their own write permission).
const inputsQuery = useConversionInputs(computed(() => props.recordId), computed(() => props.conversion.key), computed(() => props.modelValue));
// Fields the rules made required only after the user filled something (or that the first query could not know about) join the list
// when the server answers 400 for them; no extra API call per keystroke.
const extraKeys = ref<string[]>([]);
const inputKeys = computed(() => [...new Set([...(inputsQuery.data.value ?? []), ...extraKeys.value])]);
const schemaQuery = useModuleSchema(computed(() => props.conversion.targetModuleKey), computed(() => inputKeys.value.length > 0));
const inputFields = computed(() => {
  const keys = new Set(inputKeys.value);
  return (schemaQuery.data.value?.blocks ?? []).flatMap((b) => b.fields).filter((f) => keys.has(f.key));
});
// The user may add but not read the target (schema is 403): say so instead of loading forever.
// The schema only matters when there is something to render: a failed schema fetch (cache shared with showServerFieldErrors) must not lock the dialog otherwise.
const loadFailed = computed(() => inputsQuery.isError.value || (inputKeys.value.length > 0 && schemaQuery.isError.value));
const { values: formValues, setErrors, setFieldValue, resetForm } = useForm<Record<string, unknown>>();
// A parent copied from the source is not among the inputs, so the dialog does not know its value.
const inputs = useDialogParents(() => inputFields.value, formValues, (k, v) => setFieldValue(k, v));
const isBlank = (v: unknown) => v === undefined || v === null || v === '' || (Array.isArray(v) && v.length === 0);
const inputsReady = computed(() => !loadFailed.value && !inputsQuery.isPending.value && (!inputKeys.value.length || inputFields.value.length === inputKeys.value.length));
// Only what the inputs endpoint called required blocks convert; a field added by a 400 may be optional (the server says again if it is not).
const requiredKeys = computed(() => new Set(inputsQuery.data.value ?? []));
const inputsFilled = computed(() => inputFields.value.every((f) => !requiredKeys.value.has(f.key) || !isBlank(formValues[f.key])));
const quantities = reactive<Record<number, number | null>>({});
// 建出多張時留在視窗列出結果，逐張可點；只有一張照舊直接開啟
const created = ref<ConvertedTargetResult[]>([]);
const serverErrors = ref(new Map<number, string[]>());
const { sending, begin } = useSends();
const sendScope = computed(() => `convert:${props.recordId}:${props.conversion.key}`);
watch(() => [props.modelValue, props.conversion] as const, ([open]) => {
  if (!open) return;
  created.value = [];
  serverErrors.value = new Map();
  resetForm({ values: {} });
  extraKeys.value = [];
  for (const k of Object.keys(quantities)) delete quantities[Number(k)];
  Object.assign(quantities, defaultQuantities(lines.value ?? []));
}, { immediate: true });

// 關掉就不再屬於進行中的那次送出。不看元件卸載：成功後重抓也會把這個框收掉，人還在等結果
let closed = 0;
function close() {
  closed++;
  emit('update:modelValue', false);
}
// 換到另一張單據而元件沿用時收掉，開著的框不能拿來轉別張單據
watch(() => props.recordId, close);

// 逐列的有效容許比例（s2f §8.3，伺服器算好）；舊伺服器沒給就用轉換設定的
const lineTolerance = (l: { tolerancePercent?: number }) => l.tolerancePercent ?? props.conversion.tolerancePercent ?? 0;
const perLine = computed(() => (lines.value ?? []).some((l) => l.tolerancePercent !== undefined));
const errors = computed(() => quantityErrors(lines.value ?? [], quantities));
const errorText = (lineId: number) => {
  const e = errors.value.get(lineId);
  const line = lines.value?.find((l) => l.lineId === lineId);
  const p = line ? lineTolerance(line) : 0;
  if (e === 'exceeds' && p > 0) return t('docflow.convert.error.exceedsTolerance', { max: line!.maxQuantity, p });
  if (e) return t(`docflow.convert.error.${e}`);
  const server = serverErrors.value.get(lineId);
  return server ? joinList(server) : undefined;
};
// 分組拆單的預覽（K-08）：分組值由伺服器依讀者權限算好；空白的列標紅，有空白列時不能送出（伺服器也會整筆擋下）。
const preview = computed(() => (lines.value ? groupPreview(lines.value, quantities) : undefined));
const blankLines = computed(() => new Set(preview.value?.blanks ?? []));
const groupText = (l: ConversionLineStatus) => {
  const field = props.conversion.groupFields ?? '';
  if (!l.group) return '';
  if (l.group.hidden) return t('docflow.convert.group.hidden', { field });
  return l.group.key === undefined ? t('docflow.convert.group.blank', { field }) : `${field}：${l.group.label}`;
};
const targetName = computed(() => resolveI18n(props.conversion.targetName, locale.value));
const groupSummary = computed(() => joinList((preview.value?.groups ?? []).map((g) => t('docflow.convert.group.item', { label: g.label, n: g.lines }))));
// A header conversion has no lines to check; a line conversion needs at least one line above 0.
const valid = computed(() => (lines.value ? canConvert(lines.value, quantities) : true) && inputsReady.value && inputsFilled.value && !blankLines.value.size);

const setQuantity = (lineId: number, v: string | number | null) => {
  serverErrors.value.delete(lineId);
  quantities[lineId] = v === '' || v === null ? null : Number(v);
};

function reload() {
  close();
  return Promise.all([
    recheckRecord(qc, props.recordId),
    qc.invalidateQueries({ queryKey: ['record-conversions', props.recordId] }),
  ]);
}

/** Row errors by source line. One about a target detail column is prefixed with the column's name, so the user knows what to fix. */
function lineMessages(errors: Record<string, string[]>, sent: NonNullable<ConvertBody['lines']>, schema: ModuleSchema | undefined) {
  return serverLineErrors(errors, sent, (module, key, messages) => {
    const field = schema?.details?.find((d) => d.moduleKey === module)?.fields.find((f) => f.key === key);
    return field ? [t('docflow.convert.lineError', { field: resolveI18n(field.label, locale.value), message: joinList(messages) })] : messages;
  });
}

/** Puts server errors on the fields they belong to; a target field not asked for yet is added to the list first. */
async function showServerFieldErrors(errors: Record<string, string[]>, schema: ModuleSchema | undefined) {
  const candidates = Object.keys(errors).filter((k) => !lineErrorKey(k));
  if (!candidates.length) return; // row errors belong to the lines table
  const known = new Set((schema?.blocks ?? []).flatMap((b) => b.fields).map((f) => f.key));
  const added = candidates.filter((k) => known.has(k) && !inputKeys.value.includes(k));
  if (added.length) extraKeys.value = [...extraKeys.value, ...added];
  await nextTick();
  await nextTick();
  const shown = new Set(inputFields.value.map((f) => f.key));
  setErrors(Object.fromEntries(Object.entries(errors).filter(([k]) => shown.has(k)).map(([k, v]) => [k, joinList(v)])));
}

/** 離開畫面後才回來的失敗原因；欄列錯誤帶上那一列的名稱。 */
function leftReasons(err: ApiError, sent: NonNullable<ConvertBody['lines']>, titles: Map<number, string>, schema: ModuleSchema | undefined) {
  if (isStale(err)) return [t('docflow.convert.stale')];
  if (err.status !== 400 || !err.errors) return [joinList(Object.values(err.errors ?? {}).flat()) || err.message || t('designer.saveFailed')];
  const rows = lineMessages(err.errors, sent, schema);
  const rest = messagesOutside(err.errors, Object.keys(err.errors).filter((k) => lineErrorKey(k)));
  return [...[...rows].map(([id, messages]) => `${titles.get(id) ?? ''}${t('tasks.colon')}${joinList(messages)}`), ...rest];
}

async function submit() {
  serverErrors.value = new Map();
  const sent = lines.value ? convertLines(lines.value, quantities as Record<number, number>) : undefined;
  // A parent-filtered child that was emptied (null, not just untouched) is sent as null; leaving it out would copy the source value back.
  const emptied = (f: SchemaField) => !!f.reference?.parent && formValues[f.key] === null;
  const filled = Object.fromEntries(
    inputFields.value.filter((f) => emptied(f) || !isBlank(formValues[f.key])).map((f) => [f.key, formValues[f.key]]),
  );
  const body: ConvertBody = { rowVersion: props.rowVersion, ...(Object.keys(filled).length && { values: filled }), ...(sent && { lines: sent }) };
  // 換到另一張單據時元件可能沿用、props 換人：通知要用的字送出前就記下
  const label = {
    source: qc.getQueryData<DynamicRecord>(['record', props.recordId])?.title || `#${props.recordId}`,
    name: targetName.value,
  };
  const titles = new Map((lines.value ?? []).map((l) => [l.lineId, l.title]));
  const { targetModuleKey } = props.conversion;
  const send = begin(sendScope.value, body);
  if (!send) return;
  const mine = closed;
  const trip = watchLeave(() => closed === mine);
  try {
    const rec = await convert.mutateAsync({ id: props.recordId, key: props.conversion.key, body, idempotencyKey: send.key });
    send.succeeded();
    const place = await trip.where();
    if (place === 'ended') return;
    const made = (rec.created?.map((c) => c.title) ?? [rec.title]).filter(Boolean);
    const left = (notices: string[] = []) => trip.notifyLeft(notices.length ? 'warning' : 'positive', t('docflow.convert.leftDone', label), [...made, ...notices]);
    if (place === 'left') {
      left(rec.notices);
      return;
    }
    toast({ type: 'positive', message: t('docflow.convert.done') });
    // Copied values the server left blank (not under this record's parent): one line each, kept until closed.
    rec.notices?.forEach((message) => notifyKept({ type: 'warning', message }));
    if ((rec.created?.length ?? 0) > 1) {
      created.value = rec.created!;
      return;
    }
    close();
    await openResult(trip, `/dynamic/${rec.moduleKey}/${rec.id}`, rec.title || `#${rec.id}`, left);
  } catch (e) {
    const err = e as ApiError;
    send.rejected(err.status);
    if (await trip.where() === 'ended') return;
    // 主檔欄位與目標明細欄的錯誤要有目標模組的 schema 才知道是哪一欄；等它的時候人可能離開，之後每次動畫面前都重問
    const needSchema = err.status === 400 && Object.keys(err.errors ?? {}).some((k) => {
      const line = lineErrorKey(k);
      return !line || !!line.module;
    });
    const schema = needSchema ? await fetchModuleSchema(qc, targetModuleKey).catch(() => undefined) : undefined;
    const away = async () => {
      const place = await trip.where();
      if (place === 'left') trip.notifyLeft('negative', t('docflow.convert.leftFailed', label), leftReasons(err, sent ?? [], titles, schema));
      return place !== 'here';
    };
    if (await away()) return;
    if (err.status === 400 && err.errors) {
      const messages = lineMessages(err.errors, sent ?? [], schema);
      // The quantities stay editable while the request runs: an answer about a quantity changed since is no longer
      // about that line, so it is told in a notice instead. Without it a refused submit would look like nothing happened.
      const changed = new Set((sent ?? []).flatMap((s, i) => (quantities[s.sourceLineId] !== s.quantity ? [i] : [])));
      for (const i of changed) messages.delete(sent![i]!.sourceLineId);
      serverErrors.value = messages;
      await showServerFieldErrors(err.errors, schema);
      if (await away()) return;
      const fieldKeys = inputFields.value.map((f) => f.key);
      const onLines = Object.keys(err.errors).filter((k) => {
        const index = lineErrorKey(k)?.index ?? Infinity;
        return index < (sent?.length ?? 0) && !changed.has(index);
      });
      const rest = messagesOutside(err.errors, [...fieldKeys, ...onLines]);
      if (rest.length) toast({ type: 'negative', message: joinList(rest) });
    } else if (isStale(err)) {
      toast({
        type: 'warning', message: t('docflow.convert.stale'),
        actions: [{ label: t('dynamic.reload'), color: 'white', handler: () => void reload() }],
      });
    } else notifyError(err, t('designer.saveFailed'));
  } finally {
    trip.stop();
    send.end();
  }
}
</script>

<template>
  <q-dialog :model-value="modelValue" persistent :maximized="phone" @update:model-value="close">
    <q-card :style="phone ? undefined : 'min-width: 640px; max-width: 95vw'" data-testid="convert-dialog">
      <q-card-section class="text-h6">{{ t('docflow.convert.title', { name: resolveI18n(conversion.targetName, locale) }) }}</q-card-section>
      <q-card-section v-if="created.length" data-testid="convert-created">
        <div class="q-mb-sm">{{ t('docflow.convert.group.created', { n: created.length, name: targetName }) }}</div>
        <q-list bordered separator>
          <q-item v-for="c in created" :key="c.id" clickable :to="`/dynamic/${c.moduleKey}/${c.id}`" :data-testid="`convert-created-${c.id}`">
            <q-item-section>
              <q-item-label>{{ c.title }}</q-item-label>
              <q-item-label caption>{{ t('docflow.convert.group.item', { label: c.groups.join('／'), n: c.lineCount }) }}</q-item-label>
            </q-item-section>
            <q-item-section side><q-icon name="chevron_right" /></q-item-section>
          </q-item>
        </q-list>
      </q-card-section>
      <q-card-section v-else-if="loadFailed" class="text-negative" data-testid="convert-inputs-failed">{{ t('docflow.convert.inputsFailed') }}</q-card-section>
      <q-card-section v-else-if="!inputsReady" class="text-muted" data-testid="convert-inputs-loading">{{ t('docflow.convert.loadingInputs') }}</q-card-section>
      <q-card-section v-else-if="inputFields.length" data-testid="convert-inputs">
        <div class="q-mb-sm">{{ t('docflow.convert.fillRequired') }}</div>
        <div class="column q-gutter-y-sm">
          <div v-for="{ field, parentValue } in inputs" :key="field.key" :data-testid="`convert-input-${field.key}`">
            <DynamicField :field="field" :required="requiredKeys.has(field.key)" :parent-value="parentValue" />
          </div>
        </div>
      </q-card-section>
      <q-card-section v-if="lines && !created.length">
        <div v-if="!lines.length" class="text-muted">{{ t('docflow.convert.noLines') }}</div>
        <div v-else-if="phone" class="column q-gutter-y-sm" data-testid="convert-line-cards">
          <q-card
            v-for="l in lines" :key="l.lineId" flat bordered :class="{ 'text-negative': blankLines.has(l.lineId) }" :data-testid="`convert-line-${l.lineId}`"
          >
            <q-card-section class="q-pa-sm">
              <div class="text-weight-medium">{{ l.title }}</div>
              <div v-if="l.group" class="text-caption" :class="blankLines.has(l.lineId) ? 'text-negative' : 'text-muted'" :data-testid="`convert-line-group-${l.lineId}`">
                {{ groupText(l) }}
              </div>
              <div v-if="perLine && lineTolerance(l) > 0" class="text-caption text-muted" :data-testid="`convert-line-tolerance-${l.lineId}`">
                {{ t('docflow.convert.lineTolerance', { p: lineTolerance(l) }) }}
              </div>
              <div class="row q-col-gutter-sm text-caption q-mt-xs">
                <div class="col-4">{{ t('docflow.convert.quantity') }}<div class="text-body2">{{ l.quantity }}</div></div>
                <div class="col-4">{{ t('docflow.convert.converted') }}<div class="text-body2">{{ l.converted }}</div></div>
                <div class="col-4">{{ t('docflow.convert.remaining') }}<div class="text-body2" :class="{ 'text-negative': l.remaining < 0 }">{{ l.remaining }}</div></div>
              </div>
              <q-input
                class="q-mt-sm" :label="t('docflow.convert.thisTime')"
                :model-value="quantities[l.lineId]" type="number" min="0" :max="l.maxQuantity" step="any" dense outlined
                :disable="l.maxQuantity !== undefined && l.maxQuantity <= 0" :error="!!errorText(l.lineId)" :error-message="errorText(l.lineId)" hide-bottom-space
                :data-testid="`convert-quantity-${l.lineId}`" @update:model-value="(v) => setQuantity(l.lineId, v)"
              />
            </q-card-section>
          </q-card>
        </div>
        <q-markup-table v-else flat bordered dense wrap-cells>
          <thead>
            <tr>
              <th class="text-left">{{ t('docflow.convert.line') }}</th>
              <th class="text-right">{{ t('docflow.convert.quantity') }}</th>
              <th class="text-right">{{ t('docflow.convert.converted') }}</th>
              <th class="text-right">{{ t('docflow.convert.remaining') }}</th>
              <th class="text-right" style="width: 160px">{{ t('docflow.convert.thisTime') }}</th>
            </tr>
          </thead>
          <tbody>
            <tr v-for="l in lines" :key="l.lineId" :class="{ 'text-negative': blankLines.has(l.lineId) }" :data-testid="`convert-line-${l.lineId}`">
              <td class="text-left">
                {{ l.title }}
                <div v-if="l.group" class="text-caption" :class="blankLines.has(l.lineId) ? 'text-negative' : 'text-muted'" :data-testid="`convert-line-group-${l.lineId}`">
                  {{ groupText(l) }}
                </div>
                <div v-if="perLine && lineTolerance(l) > 0" class="text-caption text-muted" :data-testid="`convert-line-tolerance-${l.lineId}`">
                  {{ t('docflow.convert.lineTolerance', { p: lineTolerance(l) }) }}
                </div>
              </td>
              <td class="text-right">{{ l.quantity }}</td>
              <td class="text-right">{{ l.converted }}</td>
              <td class="text-right" :class="{ 'text-negative': l.remaining < 0 }">{{ l.remaining }}</td>
              <td class="text-right">
                <q-input
                  :model-value="quantities[l.lineId]" type="number" min="0" :max="l.maxQuantity" step="any" dense outlined
                  :disable="l.maxQuantity !== undefined && l.maxQuantity <= 0" :error="!!errorText(l.lineId)" :error-message="errorText(l.lineId)" hide-bottom-space
                  :data-testid="`convert-quantity-${l.lineId}`" @update:model-value="(v) => setQuantity(l.lineId, v)"
                />
              </td>
            </tr>
          </tbody>
        </q-markup-table>
        <div v-if="lines.length && !perLine && (conversion.tolerancePercent ?? 0) > 0" class="text-caption q-mt-sm" data-testid="convert-tolerance-hint">
          {{ t('docflow.convert.toleranceHint', { p: conversion.tolerancePercent }) }}
        </div>
        <div v-if="preview && preview.groups.length" class="q-mt-sm" data-testid="convert-group-preview">
          {{ t('docflow.convert.group.preview', { n: preview.groups.length, name: targetName, list: groupSummary }) }}
        </div>
        <div v-if="blankLines.size" class="text-negative q-mt-xs" data-testid="convert-group-blank">
          {{ t('docflow.convert.group.blocked', { field: conversion.groupFields ?? '' }) }}
        </div>
        <div class="text-caption text-muted q-mt-sm">{{ t('docflow.convert.hint') }}</div>
      </q-card-section>
      <q-card-section v-else-if="!created.length">{{ t('docflow.convert.headerOnly', { name: resolveI18n(conversion.targetName, locale) }) }}</q-card-section>
      <q-card-actions v-if="created.length" align="right">
        <q-btn flat :label="t('docflow.convert.group.close')" data-testid="convert-created-close" @click="close" />
      </q-card-actions>
      <q-card-actions v-else align="right">
        <q-btn flat :label="t('dynamic.cancel')" data-testid="convert-cancel" @click="close" />
        <q-btn color="primary" :label="t('docflow.convert.submit')" :disable="!valid" :loading="sending(sendScope)" data-testid="convert-submit" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
