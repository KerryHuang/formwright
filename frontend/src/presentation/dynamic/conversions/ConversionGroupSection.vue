<script setup lang="ts">
import { computed, toRef } from 'vue';
import { useI18n } from 'vue-i18n';
import { useConversionGroupOptions } from 'src/application/dynamic/queries/conversions-queries';
import SelectNoOption from 'src/components/framework/SelectNoOption.vue';
import type { ConversionGroupKey } from 'src/domain/dynamic/types';

/**
 * 「依欄位分組（選填）」（s4p K-01、K-08）：每列一張，或 1～3 個分組欄位（明細本身或經參照讀一層），各配一個寫進目標表頭的欄位。
 * 候選與型別簽章由伺服器給（設計器權限）；只列出型別相同的目標欄位，其餘規則（不重複、追溯欄位不能當目標）由存檔時伺服器擋下。
 */
const props = defineProps<{
  modelValue: ConversionGroupKey[] | null | undefined; sourceLineModuleKey: string; targetModuleKey: string; headerFromLinesCount: number;
}>();
const emit = defineEmits<{ 'update:modelValue': [groupBy: ConversionGroupKey[] | null] }>();
const { t, locale } = useI18n();

const query = useConversionGroupOptions(toRef(props, 'sourceLineModuleKey'), toRef(props, 'targetModuleKey'), locale);
const keys = computed(() => props.modelValue ?? []);
const isRow = computed(() => keys.value.length === 1 && keys.value[0]!.row === true);
const fieldKeys = computed(() => (isRow.value ? [] : keys.value));

// 來源選項把「經哪個參照」與欄位合成一個值；明細本身的 via 是 0（欄位 id 從 1 起）
const sourceValue = (g: ConversionGroupKey) => (g.fieldId ? `${g.viaFieldId ?? 0}:${g.fieldId}` : null);
const sourceOptions = computed(() => (query.data.value?.sources ?? []).flatMap((s) => s.fields.map((f) => ({
  value: `${s.viaFieldId ?? 0}:${f.fieldId}`, label: s.viaFieldId ? `${s.label}／${f.label}` : f.label, kind: f.kind,
}))));
const kindOf = (g: ConversionGroupKey) => sourceOptions.value.find((o) => o.value === sourceValue(g))?.kind;
const targetOptions = (g: ConversionGroupKey) => (query.data.value?.targets ?? [])
  .filter((f) => !kindOf(g) || f.kind === kindOf(g)).map((f) => ({ value: f.fieldId, label: f.label }));

const replace = (i: number, g: ConversionGroupKey) => emit('update:modelValue', fieldKeys.value.map((x, k) => (k === i ? g : x)));
function setSource(i: number, value: string) {
  const [via, field] = value.split(':').map(Number);
  const next: ConversionGroupKey = { ...(via ? { viaFieldId: via } : {}), fieldId: field!, to: null };
  // 型別相同時保留已選的目標欄位
  const old = fieldKeys.value[i]!;
  const kind = sourceOptions.value.find((o) => o.value === value)?.kind;
  if (old.to && (query.data.value?.targets ?? []).some((f) => f.fieldId === old.to && f.kind === kind)) next.to = old.to;
  replace(i, next);
}
const setTarget = (i: number, to: number) => replace(i, { ...fieldKeys.value[i]!, to });
const add = () => emit('update:modelValue', [...fieldKeys.value, { fieldId: null, to: null }]);
const remove = (i: number) => {
  const rest = fieldKeys.value.filter((_, k) => k !== i);
  emit('update:modelValue', rest.length ? rest : null);
};
const setRow = (on: boolean) => emit('update:modelValue', on ? [{ row: true }] : null);
</script>

<template>
  <!-- key：依賴的查詢被拒就重掛，QSelect 才不會從自己的快取拿回先前的名稱（#634） -->
  <div :key="query.losses.value" class="q-gutter-y-sm" data-testid="conversion-group">
    <div class="row items-center">
      <div class="col text-subtitle2">{{ t('docflow.conversion.groupBy.title') }}</div>
      <q-btn
        v-if="keys.length" flat dense no-caps color="primary" :label="t('docflow.conversion.groupBy.clear')" data-testid="conversion-group-clear"
        @click="emit('update:modelValue', null)"
      />
    </div>
    <div class="text-caption text-muted">{{ t('docflow.conversion.groupBy.hint') }}</div>
    <div v-if="query.isError.value" class="text-negative">{{ t('dynamic.loadFailed') }}</div>
    <q-toggle
      :model-value="isRow" :label="t('docflow.conversion.groupBy.row')" dense data-testid="conversion-group-row"
      @update:model-value="setRow"
    />
    <div v-if="isRow" class="text-caption text-muted">{{ t('docflow.conversion.groupBy.rowHint') }}</div>
    <template v-else>
      <div v-for="(g, i) in fieldKeys" :key="i" class="row q-col-gutter-sm items-center" :data-testid="`conversion-group-key-${i}`">
        <div class="col-12 col-sm">
          <q-select
            :model-value="sourceValue(g)" :options="sourceOptions" :label="t('docflow.conversion.groupBy.field')" emit-value map-options outlined dense
            :data-testid="`conversion-group-field-${i}`" @update:model-value="(v) => setSource(i, v)"
          >
            <template #no-option><SelectNoOption /></template>
          </q-select>
        </div>
        <div class="col-12 col-sm">
          <q-select
            :model-value="g.to ?? null" :options="targetOptions(g)" :label="t('docflow.conversion.groupBy.to')" emit-value map-options outlined dense
            :disable="!g.fieldId" :data-testid="`conversion-group-to-${i}`" @update:model-value="(v) => setTarget(i, v)"
          >
            <template #no-option><SelectNoOption /></template>
          </q-select>
        </div>
        <div class="col-auto">
          <q-btn flat dense round icon="close" :aria-label="t('docflow.conversion.groupBy.remove')" :data-testid="`conversion-group-remove-${i}`" @click="remove(i)" />
        </div>
      </div>
      <q-btn
        v-if="fieldKeys.length < (query.data.value?.maxKeys ?? 0)" flat dense no-caps color="primary" icon="add" :label="t('docflow.conversion.groupBy.add')"
        data-testid="conversion-group-add" @click="add"
      />
    </template>
    <div v-if="headerFromLinesCount && keys.length" class="text-caption text-muted" data-testid="conversion-group-header-from-lines">
      {{ t('docflow.conversion.groupBy.headerFromLines', { n: headerFromLinesCount }) }}
    </div>
  </div>
</template>
