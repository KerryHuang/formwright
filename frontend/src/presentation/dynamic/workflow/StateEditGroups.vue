<script setup lang="ts">
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import SelectNoOption from 'src/components/framework/SelectNoOption.vue';
import { useSelectFilter } from 'src/components/framework/useSelectFilter';
import DeniedField from 'src/components/framework/DeniedField.vue';

/**
 * 狀態的可修改群組（gr1 K-01）：「有修改權限的人」（沒有清單）或「只有這些群組」（群組多選，同轉移的群組多選）。
 * 唯讀狀態停用（勾唯讀時草稿已清空，後端也會擋）；空清單由後端擋下並把訊息顯示在狀態列下。
 */
const props = defineProps<{
  optionId: number;
  modelValue: number[] | undefined;
  groupOptions: { value: number; label: string }[];
  /** 群組名單被拒：已選的只說沒有權限，不顯示名稱。 */
  groupsDenied?: boolean;
  disable: boolean;
  readOnlyState: boolean;
}>();
const emit = defineEmits<{ 'update:modelValue': [groupIds: number[] | null] }>();
const { t } = useI18n();

const mode = computed(() => (props.modelValue ? 'groups' : 'anyone'));
const modeOptions = computed(() => [
  { value: 'anyone', label: t('docflow.workflow.editGroups.anyone') },
  { value: 'groups', label: t('docflow.workflow.editGroups.only') },
]);
const sel = useSelectFilter<{ value: number; label: string }>([]);
const setMode = (v: 'anyone' | 'groups') => emit('update:modelValue', v === 'groups' ? (props.modelValue ?? []) : null);
</script>

<template>
  <div class="column no-wrap q-gutter-y-xs" :data-testid="`state-edit-groups-${optionId}`">
    <div class="row items-start q-col-gutter-sm">
      <q-select
        class="col-12 col-sm-4" :model-value="mode" :options="modeOptions" :label="t('docflow.workflow.editGroups.label')"
        :disable="disable || readOnlyState" emit-value map-options outlined dense :data-testid="`state-edit-mode-${optionId}`"
        @update:model-value="setMode"
      />
      <DeniedField v-if="mode === 'groups' && groupsDenied" class="col-12 col-sm-8" :label="t('docflow.workflow.editGroups.groups')" />
      <q-select
        v-else-if="mode === 'groups'" class="col-12 col-sm-8" :model-value="modelValue" :options="sel.filterBy(groupOptions)"
        :label="t('docflow.workflow.editGroups.groups')" :disable="disable || readOnlyState"
        multiple use-chips emit-value map-options outlined dense use-input input-debounce="0" :data-testid="`state-edit-group-ids-${optionId}`"
        @filter="sel.onFilter" @popup-hide="sel.reset" @update:model-value="(v: number[] | null) => emit('update:modelValue', v ?? [])"
      >
        <template #no-option><SelectNoOption /></template>
      </q-select>
    </div>
    <div v-if="readOnlyState" class="text-caption text-muted" :data-testid="`state-edit-groups-readonly-${optionId}`">
      {{ t('docflow.workflow.editGroups.readOnlyHint') }}
    </div>
  </div>
</template>
