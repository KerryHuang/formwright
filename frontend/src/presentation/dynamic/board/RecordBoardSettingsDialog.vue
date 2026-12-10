<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { groupableFields, type BoardColumnOrder, type RecordBoardConfig } from 'src/domain/dynamic/record-board';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { ModuleSchema } from 'src/domain/dynamic/types';

/**
 * 看板設定（階段 5 設計 §6.2）：分欄欄位、卡片欄位、顏色、隱藏空欄、欄的排序（只對使用者、參照分欄）。
 * 卡片欄位上限來自 GET /me 的 limits；讀回之前不能加卡片欄位。存不存成檢視由檢視選單決定，這裡只套用到畫面。
 */
const props = defineProps<{ schema: ModuleSchema; config?: RecordBoardConfig; maxCardFields?: number }>();
const open = defineModel<boolean>({ required: true });
const emit = defineEmits<{ apply: [config: RecordBoardConfig] }>();
const { t, locale } = useI18n();

const fields = computed(() => props.schema.blocks.flatMap((b) => b.fields));
const label = (id: number) => resolveI18n(fields.value.find((f) => f.id === id)?.label, locale.value);
const groupOptions = computed(() => groupableFields(props.schema).map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));
const cardOptions = computed(() => fields.value
  .filter((f) => f.key !== props.schema.titleFieldKey && f.id !== form.value.groupBy)
  .map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));
const colorOptions = computed(() => [
  { value: 0, label: t('recordBoard.settings.noColor') },
  ...fields.value.filter((f) => f.type === 'enum').map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })),
]);

const form = ref({ groupBy: 0, cardFields: [] as number[], colorBy: 0, hideEmptyColumns: false, columnOrder: 'count' as BoardColumnOrder });
watch(open, (v) => {
  if (!v) return;
  const c = props.config;
  form.value = {
    groupBy: c?.groupBy ?? groupOptions.value[0]?.value ?? 0,
    cardFields: [...(c?.cardFields ?? [])],
    colorBy: c?.colorBy ?? 0,
    hideEmptyColumns: !!c?.hideEmptyColumns,
    columnOrder: c?.columnOrder ?? 'count',
  };
}, { immediate: true });
// 換分欄欄位時，卡片欄位裡的同一個欄位拿掉（分欄的值已經在欄頭）
watch(() => form.value.groupBy, (g) => { form.value.cardFields = form.value.cardFields.filter((id) => id !== g); });

const orderable = computed(() => ['user', 'reference'].includes(fields.value.find((f) => f.id === form.value.groupBy)?.type ?? ''));
const limitKnown = computed(() => props.maxCardFields !== undefined);
const full = computed(() => !limitKnown.value || form.value.cardFields.length >= props.maxCardFields!);
const cardChoices = computed(() => cardOptions.value.map((o) => ({ ...o, disable: full.value && !form.value.cardFields.includes(o.value) })));

function apply() {
  if (!form.value.groupBy) return;
  open.value = false;
  emit('apply', {
    version: 1,
    groupBy: form.value.groupBy,
    cardFields: form.value.cardFields,
    colorBy: form.value.colorBy || null,
    hideEmptyColumns: form.value.hideEmptyColumns || null,
    columnOrder: orderable.value && form.value.columnOrder === 'title' ? 'title' : null,
  });
}
</script>

<template>
  <q-dialog v-model="open">
    <q-card class="board-settings" data-testid="record-board-settings">
      <q-card-section class="text-h6">{{ t('recordBoard.settings.title') }}</q-card-section>
      <q-card-section class="column no-wrap q-gutter-md">
        <q-select
          v-model="form.groupBy" :options="groupOptions" emit-value map-options outlined dense :label="t('recordBoard.settings.groupBy')"
          :hint="t('recordBoard.settings.groupByHint')" data-testid="board-settings-group-by"
        />
        <q-select
          v-model="form.cardFields" :options="cardChoices" multiple emit-value map-options use-chips outlined dense
          :label="t('recordBoard.settings.cardFields')" :hint="limitKnown ? t('recordBoard.settings.cardFieldsHint', { n: maxCardFields }) : undefined"
          :display-value="form.cardFields.map(label).join('、')" data-testid="board-settings-card-fields"
        />
        <q-select
          v-model="form.colorBy" :options="colorOptions" emit-value map-options outlined dense :label="t('recordBoard.settings.colorBy')"
          data-testid="board-settings-color-by"
        />
        <q-toggle v-model="form.hideEmptyColumns" :label="t('recordBoard.settings.hideEmpty')" data-testid="board-settings-hide-empty" />
        <div v-if="orderable" class="column no-wrap" role="group" :aria-label="t('recordBoard.settings.columnOrder')">
          <div class="text-caption text-muted">{{ t('recordBoard.settings.columnOrder') }}</div>
          <q-option-group
            v-model="form.columnOrder" inline dense data-testid="board-settings-order"
            :options="[{ value: 'count', label: t('recordBoard.settings.orderCount') }, { value: 'title', label: t('recordBoard.settings.orderTitle') }]"
          />
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn v-close-popup flat no-caps :label="t('dynamic.cancel')" />
        <q-btn color="primary" unelevated no-caps :label="t('recordBoard.settings.apply')" :disable="!form.groupBy" data-testid="board-settings-apply" @click="apply" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.board-settings { width: 28rem; max-width: 100%; }
</style>
