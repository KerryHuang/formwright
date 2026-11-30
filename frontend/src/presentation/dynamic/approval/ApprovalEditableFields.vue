<script setup lang="ts">
import { toTypedSchema } from '@vee-validate/zod';
import { useForm } from 'vee-validate';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { buildZodSchema } from 'src/presentation/dynamic/build-zod-schema';
import DynamicField from 'src/presentation/dynamic/components/DynamicField.vue';
import { ruleStateOf, serverWordedRequiredIds } from 'src/presentation/dynamic/rule-state';
import { useDialogParents } from 'src/presentation/dynamic/use-dialog-parents';
import { changedValues } from './approval-actions';

/** `keys` follow the server's order; one the reader's schema does not carry (hidden for this reader) is skipped. */
const props = defineProps<{ keys: string[]; schema: ModuleSchema; record: DynamicRecord; errors?: Record<string, string> }>();
const { t, locale } = useI18n();

const fields = computed<SchemaField[]>(() => {
  const all = new Map(props.schema.blocks.flatMap((b) => b.fields).map((f) => [f.key, f]));
  return props.keys.flatMap((k) => all.get(k) ?? []);
});
const initial = Object.fromEntries(fields.value.map((f) => [f.key, props.record.values[f.key] ?? null]));
// Declared before useForm so the schema computed can read it; filled right after.
const formValues = ref<Record<string, unknown>>(initial);
// Rules are judged on the whole schema and record (a condition may look at a field this stage cannot edit). Only their
// required message is used: the server validates on save and decides what else blocks the approval.
const requiredMessages = computed(() => ruleStateOf(
  props.schema, { ...props.record.values, ...formValues.value }, props.record.values, { skipComputed: true },
).requiredMessages);
// A Required rule judged on a computed value is not evaluated here: leave that field's required check to the server, which
// knows which message applies. Only the validator is relaxed; the field is still drawn as required.
const checked = computed(() => {
  const serverWorded = serverWordedRequiredIds(props.schema);
  return fields.value.map((f) => (serverWorded.has(f.id) ? { ...f, config: { ...f.config, required: false } } : f));
});
const { values, validate, setErrors, setFieldValue } = useForm({
  validationSchema: computed(() => ({
    ...toTypedSchema(buildZodSchema(
      { ...props.schema, blocks: [{ id: 0, label: {}, collapsed: false, columns: 1, fields: checked.value }] }, 'edit', props.record, undefined,
      { locale: locale.value, t, requiredMessages: requiredMessages.value },
    )),
    cast: (v: unknown) => v,
  })),
  initialValues: initial,
});
watch(values, (v) => { formValues.value = { ...(v as Record<string, unknown>) }; }, { deep: true, immediate: true });
const bound = useDialogParents(
  () => fields.value, values as Record<string, unknown>, (k, v) => setFieldValue(k, v), (k) => props.record.values[k],
);
watch(() => props.errors, (errs) => {
  if (errs) setErrors(Object.fromEntries(Object.entries(errs).filter(([k]) => fields.value.some((f) => f.key === k))));
}, { deep: true });

/** Validates the editable fields; null when something is invalid. What changed is judged on the raw input, what is sent is the
 *  parsed value (trimmed text, datetime with the business offset, ordered multi-select): the same as DynamicForm sends. */
async function collect(): Promise<Record<string, unknown> | null> {
  const { valid, values: parsed } = await validate();
  if (!valid) return null;
  const changed = changedValues(fields.value.map((f) => f.key), initial, values as Record<string, unknown>);
  return Object.fromEntries(Object.keys(changed).map((k) => [k, (parsed as Record<string, unknown> | undefined)?.[k] ?? null]));
}
/** The keys actually drawn: server errors on any other key have no field to show under. */
const drawn = computed(() => fields.value.map((f) => f.key));
defineExpose({ collect, drawn });
</script>

<template>
  <div v-if="fields.length" class="q-mb-md" data-testid="approve-editable">
    <div class="text-subtitle2">{{ t('approval.editable.title') }}</div>
    <div class="text-caption text-muted q-mb-sm">{{ t('approval.editable.hint') }}</div>
    <div class="column no-wrap q-gutter-y-sm">
      <DynamicField
        v-for="{ field, parentValue } in bound" :key="field.key" :field="field" :parent-value="parentValue" :reference="record.references?.[field.key]"
      />
    </div>
  </div>
</template>
