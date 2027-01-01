<script setup lang="ts">
import { computed, toRef } from 'vue';
import { useI18n } from 'vue-i18n';
import { useConversionWhereOptions } from 'src/application/dynamic/queries/conversions-queries';
import { useModuleDetail } from 'src/application/dynamic/queries/modules-queries';
import SelectNoOption from 'src/components/framework/SelectNoOption.vue';
import { useSelectFilter } from 'src/components/framework/useSelectFilter';
import type { WhereDraft } from 'src/domain/dynamic/conversion';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { ModuleDetail } from 'src/domain/dynamic/types';

/** "Only convert matching lines": the line itself or one of its references, a dropdown there, and the accepted options. */
const props = defineProps<{ modelValue: WhereDraft | null | undefined; sourceLineModuleKey: string }>();
const emit = defineEmits<{ 'update:modelValue': [where: WhereDraft | null] }>();
const { t, locale } = useI18n();

// q-select needs a value for "the line itself"; field ids start at 1.
const SELF = 0;
const query = useConversionWhereOptions(toRef(props, 'sourceLineModuleKey'), locale);
const sources = computed(() => query.data.value ?? []);
const via = computed(() => (props.modelValue ? props.modelValue.viaFieldId ?? SELF : null));
const source = computed(() => sources.value.find((s) => (s.viaFieldId ?? SELF) === via.value));
const field = computed(() => source.value?.fields.find((f) => f.fieldId === props.modelValue?.fieldId));

// A stored choice the server no longer offers (deactivated) is looked up in the module designer data to name it.
const lineModule = useModuleDetail(toRef(props, 'sourceLineModuleKey'));
const fieldOf = (module: ModuleDetail | undefined, id: number) => module?.blocks.flatMap((b) => b.fields).find((f) => f.id === id);
const viaModule = useModuleDetail(computed(() => (via.value ? fieldOf(lineModule.data.value, via.value)?.config.refTarget?.key ?? '' : '')));
const conditionModule = computed(() => (via.value === SELF ? lineModule.data.value : viaModule.data.value));
const storedField = computed(() => (props.modelValue?.fieldId ? fieldOf(conditionModule.value, props.modelValue.fieldId) : undefined));
const inactive = (name: string) => t('designer.parentFilter.inactive', { name });
const nameOf = (module: ModuleDetail | undefined, id: number) => {
  const f = fieldOf(module, id);
  return f ? resolveI18n(f.label, locale.value) : `#${id}`;
};

/** The offered choices, plus the stored one (disabled: it can only be kept) once the list shows it is gone. */
function withStored(offered: { value: number; label: string }[], stored: number | null, label: () => string) {
  const missing = query.isSuccess.value && stored !== null && !offered.some((o) => o.value === stored);
  return missing ? [...offered, { value: stored, label: inactive(label()), disable: true }] : offered;
}
const viaOptions = computed(() => withStored(
  sources.value.map((s) => ({ value: s.viaFieldId ?? SELF, label: s.viaFieldId ? s.label : t('docflow.conversion.where.self') })),
  via.value, () => nameOf(lineModule.data.value, via.value!),
));
const fieldChoices = computed(() => withStored(
  (source.value?.fields ?? []).map((f) => ({ value: f.fieldId, label: f.label })),
  props.modelValue?.fieldId || null, () => nameOf(conditionModule.value, props.modelValue!.fieldId!),
));
const optionChoices = computed(() => {
  if (!props.modelValue?.fieldId || !query.isSuccess.value) return [];
  const offered = (field.value?.options ?? []).map((o) => ({ value: o.optionId, label: o.label }));
  const gone = props.modelValue.optionIds.filter((id) => !offered.some((o) => o.value === id)).map((id) => {
    const o = storedField.value?.options.find((x) => x.id === id);
    return { value: id, label: inactive(o ? resolveI18n(o.label, locale.value) : `#${id}`) };
  });
  return [...offered, ...gone];
});

const viaSel = useSelectFilter(viaOptions);
const fieldSel = useSelectFilter(fieldChoices);
const setVia = (v: number) => {
  if (v !== via.value) emit('update:modelValue', { ...(v !== SELF && { viaFieldId: v }), fieldId: null, optionIds: [] });
};
const setField = (fieldId: number) => {
  if (fieldId !== props.modelValue!.fieldId) emit('update:modelValue', { ...props.modelValue!, fieldId, optionIds: [] });
};
const setOptions = (optionIds: number[]) => emit('update:modelValue', { ...props.modelValue!, optionIds });
</script>

<template>
  <!-- key：依賴的查詢被拒就重掛，QSelect 才不會從自己的快取拿回先前的名稱（#634） -->
  <div :key="`${query.losses.value}:${lineModule.losses.value}:${viaModule.losses.value}`" class="q-gutter-y-sm" data-testid="conversion-where">
    <div class="row items-center">
      <div class="col text-subtitle2">{{ t('docflow.conversion.where.title') }}</div>
      <q-btn
        v-if="modelValue" flat dense no-caps color="primary" :label="t('docflow.conversion.where.clear')" data-testid="conversion-where-clear"
        @click="emit('update:modelValue', null)"
      />
    </div>
    <div class="text-caption text-muted">{{ t('docflow.conversion.where.hint') }}</div>
    <div v-if="query.isError.value" class="text-negative">{{ t('dynamic.loadFailed') }}</div>
    <div class="row q-col-gutter-md">
      <div class="col-12 col-sm-6">
        <q-select
          :model-value="via" :options="viaSel.filtered.value" :label="t('docflow.conversion.where.via')" emit-value map-options outlined dense
          use-input input-debounce="0" fill-input hide-selected data-testid="conversion-where-via"
          @filter="viaSel.onFilter" @popup-hide="viaSel.reset" @update:model-value="setVia"
        >
          <template #no-option><SelectNoOption /></template>
        </q-select>
      </div>
      <div v-if="modelValue" class="col-12 col-sm-6">
        <q-select
          :model-value="modelValue.fieldId || null" :options="fieldSel.filtered.value" :label="t('docflow.conversion.where.field')"
          emit-value map-options outlined dense use-input input-debounce="0" fill-input hide-selected data-testid="conversion-where-field"
          @filter="fieldSel.onFilter" @popup-hide="fieldSel.reset" @update:model-value="setField"
        >
          <template #no-option><SelectNoOption /></template>
        </q-select>
      </div>
    </div>
    <div v-if="optionChoices.length" data-testid="conversion-where-options">
      <div class="text-caption text-muted">{{ t('docflow.conversion.where.options') }}</div>
      <q-option-group
        :model-value="modelValue!.optionIds" :options="optionChoices" type="checkbox" inline dense class="q-gutter-y-xs"
        :aria-label="t('docflow.conversion.where.options')" @update:model-value="setOptions"
      />
    </div>
  </div>
</template>
