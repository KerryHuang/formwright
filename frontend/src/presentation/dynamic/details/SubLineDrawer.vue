<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, nextTick, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { allocatedSum, suggestDims } from 'src/domain/dynamic/availability';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import { dynamicApi } from 'src/services/api/dynamic-api';
import DetailGrid from './DetailGrid.vue';
import { newRowState, rowRuleState, type DetailRowState } from './detail-rows';

/**
 * 子表分配抽屜（s2g5 C-05）：編輯一列明細底下的子表列，隨表頭一起存。
 * 唯讀跟著明細表格（表頭唯讀、簽核鎖、事實鎖、列被規則鎖住）；欄位權限與遮罩照伺服器回的 schema。
 * 依序建議（C-06）只填入建議，使用者可以再改；數量與能不能存仍由伺服器驗。
 */
const props = defineProps<{
  modelValue: boolean;
  /** 明細（子表的上層）與這一列。 */
  detail: SchemaDetail;
  row: DetailRowState;
  rowIndex: number;
  sub: SchemaDetail;
  readonly: boolean;
  manualOnly?: boolean;
  /** 子表列 uid → 欄位 → 訊息。 */
  errors: Map<string, Record<string, string>>;
  /** 子表整體的錯誤（例如列數上限）。 */
  wholeErrors: string[];
  /** 最上層表頭目前的值（建議的表頭維度用）。 */
  headerValues?: Record<string, unknown>;
  headerFields?: SchemaField[];
  /** 這張子表上次開著時試算被拒的列，見 DetailGrid。 */
  initialDenied?: Map<string, string>;
}>();
const emit = defineEmits<{
  'update:modelValue': [open: boolean]; 'update:rows': [rows: DetailRowState[]]; 'edit-cell': [uid: string, fieldKey: string];
  /** 子表列預覽回的逐列小數位，轉給表單做用戶端驗證。 */
  scales: [scales: Map<string, Record<string, number>>];
  denied: [denied: Map<string, string>];
}>();
const { t, locale } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();

const rows = computed(() => props.row.sub?.[props.sub.moduleKey] ?? []);
const allocation = computed(() => props.sub.allocation);
const need = computed(() => {
  const key = allocation.value?.needFieldKey;
  const raw = key ? props.row.values[key] : undefined;
  return raw === null || raw === undefined || raw === '' || !Number.isFinite(Number(raw)) ? null : Number(raw);
});
const allocated = computed(() => (allocation.value ? allocatedSum(rows.value, allocation.value.qtyFieldKey) : null));
const short = computed(() => need.value !== null && allocated.value !== need.value);

const grid = ref<InstanceType<typeof DetailGrid> | null>(null);
const suggesting = ref(false);
/** 抽屜內容的實際寬度：比螢幕窄（平板寬約 779px），子表表格依它決定是否改卡片。 */
const width = ref(0);
const canSuggest = computed(() => !props.readonly && !props.manualOnly && !!allocation.value?.suggest);
// 重新建議會刪掉既有列；有列被列規則鎖住（伺服器也不准刪）就停用並說明，不只換掉一部分（U3）
const lockedRows = computed(() => rows.value.some((r) => !r.deleted && rowRuleState(props.sub, r).readOnlyAll));

function labelOf(side: 'line' | 'header', key: string) {
  const f = (side === 'line' ? props.detail.fields : props.headerFields ?? []).find((x) => x.key === key);
  return f ? resolveI18n(f.label, locale.value) : key;
}

async function suggest() {
  if (lockedRows.value) return;
  const s = allocation.value!.suggest!;
  const picked = suggestDims(s, props.row.values, props.headerValues);
  if ('missing' in picked) {
    $q.notify({ type: 'warning', message: t('dynamic.subLines.suggestNeeds', { field: labelOf(picked.missing.side, picked.missing.fieldKey) }) });
    return;
  }
  if (need.value === null || need.value <= 0) {
    $q.notify({ type: 'warning', message: t('dynamic.subLines.suggestNoNeed') });
    return;
  }
  suggesting.value = true;
  try {
    const result = await dynamicApi.getSuggestion(s.balanceModuleKey, picked.dims, need.value);
    // 換掉現有的分配：已存的列標成刪除、還沒存的直接拿掉，再放上建議
    const kept = rows.value.filter((r) => r.id !== undefined).map((r) => ({ ...r, deleted: true }));
    const qtyKey = allocation.value!.qtyFieldKey;
    const added = result.rows.map((x) => {
      const r = newRowState(props.sub, props.row.values, props.detail.fields);
      r.values = { ...r.values, [s.targetFieldKey]: x.dim?.id ?? null, [qtyKey]: x.qty };
      r.touched = [s.targetFieldKey, qtyKey];
      if (x.dim) {
        r.references = { [s.targetFieldKey]: { key: String(x.dim.id), title: x.dim.title ?? null, state: x.dim.title == null ? 'restricted' : 'ok' } };
        if (x.dim.dueState) r.dueState = x.dim.dueState;
      }
      return r;
    });
    emit('update:rows', [...kept, ...added]);
    await nextTick();
    for (const r of added) if (r.values[s.targetFieldKey] !== null) grid.value?.refill(r.uid, s.targetFieldKey);
    if (!result.rows.length) $q.notify({ type: 'warning', message: t('dynamic.subLines.suggestNone') });
    else if (result.suggested < need.value) $q.notify({ type: 'warning', message: t('dynamic.subLines.suggestShort', { n: result.suggested, total: need.value }) });
    else $q.notify({ type: 'positive', message: t('dynamic.subLines.suggestDone') });
  } catch (e) {
    notifyError(e, t('dynamic.subLines.suggestFailed'));
  } finally {
    suggesting.value = false;
  }
}
</script>

<template>
  <q-dialog :model-value="modelValue" :maximized="$q.screen.lt.sm" @update:model-value="(v) => emit('update:modelValue', v)">
    <q-card class="sub-line-drawer column no-wrap" data-testid="sub-line-drawer">
      <q-resize-observer @resize="(s) => (width = s.width)" />
      <q-card-section class="row items-center no-wrap q-pb-sm">
        <div class="col text-h6" style="overflow-wrap: anywhere">
          {{ t('dynamic.subLines.title', { name: resolveI18n(sub.name, locale), line: rowIndex + 1 }) }}
        </div>
        <q-btn flat round dense icon="close" :aria-label="t('designer.close')" data-testid="sub-line-close" @click="emit('update:modelValue', false)" />
      </q-card-section>
      <q-card-section class="q-pt-none col scroll">
        <div class="row items-center q-gutter-sm q-mb-sm">
          <div
            v-if="allocated !== null" class="text-body2" :class="short ? 'text-negative text-weight-medium' : 'text-muted'"
            data-testid="sub-line-allocated" :data-short="short || undefined"
          >
            <q-icon v-if="short" name="warning" aria-hidden="true" />
            {{ need === null ? t('dynamic.subLines.allocatedOnly', { n: allocated }) : t('dynamic.subLines.allocated', { n: allocated, total: need }) }}
          </div>
          <q-space />
          <q-btn
            v-if="canSuggest" outline no-caps color="primary" icon="auto_fix_high" :label="t('dynamic.subLines.suggest')"
            :loading="suggesting" :disable="lockedRows" data-testid="sub-line-suggest" @click="suggest"
          />
        </div>
        <div v-if="canSuggest && lockedRows" class="text-caption text-warning q-mb-sm" data-testid="sub-line-suggest-locked">
          {{ t('dynamic.subLines.suggestLocked') }}
        </div>
        <div v-else-if="canSuggest" class="text-caption text-muted q-mb-sm">{{ t('dynamic.subLines.suggestHint') }}</div>
        <div v-if="wholeErrors.length" class="text-negative q-mb-sm" data-testid="sub-line-error">
          <div v-for="line in wholeErrors" :key="line">{{ line }}</div>
        </div>
        <DetailGrid
          ref="grid" :detail="sub" :model-value="rows" :readonly="readonly" :manual-only="manualOnly" :errors="errors"
          :header-values="row.values" :header-fields="detail.fields" :container-width="width || undefined"
          @update:model-value="(r) => emit('update:rows', r)" @edit-cell="(uid, key) => emit('edit-cell', uid, key)"
          :initial-denied="initialDenied" @scales="(sc) => emit('scales', sc)" @denied="(d) => emit('denied', d)"
        />
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('designer.close')" data-testid="sub-line-done" @click="emit('update:modelValue', false)" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.sub-line-drawer { width: 1100px; max-width: 95vw; max-height: 90vh; }
:global(.q-dialog__inner--maximized) .sub-line-drawer { width: 100%; max-width: 100vw; max-height: none; }
</style>
