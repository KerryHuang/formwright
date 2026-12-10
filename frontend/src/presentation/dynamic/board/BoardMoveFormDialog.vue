<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRecord, useSaveRecord } from 'src/application/dynamic/queries/records-queries';
import type { DetailRowPayload, DynamicRecord, ModuleSchema } from 'src/domain/dynamic/types';
import DynamicForm from 'src/presentation/dynamic/components/DynamicForm.vue';
import { isStale, messagesOutside } from 'src/presentation/dynamic/designer/api-error';
import { joinList } from 'src/i18n/translate';
import type { ApiError } from 'src/services/api/http';
import { newIdempotencyKey } from 'src/services/api/idempotency';

/**
 * 拖到要補欄位的欄（後端回 400、錯誤不在分欄欄位上）時開的表單（階段 5 設計 §6.4）：同一份動態表單，分欄欄位已預填成目標欄，
 * 填完存檔才移動；取消就留在原欄。版本過期時通知並關閉，由看板重新整理。
 */
const props = defineProps<{
  schema: ModuleSchema; recordId: number; groupByKey: string; value: unknown; columnLabel: string; initialErrors?: Record<string, string[]>;
}>();
const open = defineModel<boolean>({ required: true });
const emit = defineEmits<{ saved: []; stale: [] }>();
const { t } = useI18n();
const $q = useQuasar();

const recordQuery = useRecord(computed(() => (open.value ? props.recordId : Number.NaN)));
const save = useSaveRecord();
const serverErrors = ref<Record<string, string[]>>();
let idempotencyKey = newIdempotencyKey();
watch(open, (v) => {
  if (!v) return;
  serverErrors.value = props.initialErrors;
  idempotencyKey = newIdempotencyKey();
  void recordQuery.refetch();
});

/** 表單看到的記錄：分欄欄位換成目標欄的值，規則（例如「輸單時要填原因」）照目標狀態判斷必填。 */
const record = computed<DynamicRecord | undefined>(() => {
  const r = recordQuery.data.value;
  return r ? { ...r, values: { ...r.values, [props.groupByKey]: props.value } } : undefined;
});

async function onSubmit(values: Record<string, unknown>, details: Record<string, DetailRowPayload[]>) {
  const r = recordQuery.data.value;
  if (!r) return;
  serverErrors.value = undefined;
  try {
    // 編輯模式只送改過的值；分欄欄位是預填的，要自己帶上
    await save.mutateAsync({
      moduleKey: props.schema.key, id: r.id, values: { ...values, [props.groupByKey]: props.value }, rowVersion: r.rowVersion,
      details: Object.keys(details).length ? details : undefined, idempotencyKey,
    });
    open.value = false;
    emit('saved');
  } catch (e) {
    const err = e as ApiError;
    if (err.status === 422) idempotencyKey = newIdempotencyKey();
    if (err.status === 400 && err.errors) {
      serverErrors.value = err.errors;
      const keys = ['_record', ...props.schema.blocks.flatMap((b) => b.fields.map((f) => f.key))];
      const rest = messagesOutside(err.errors, keys);
      if (rest.length) $q.notify({ type: 'negative', message: joinList(rest) });
    } else if (err.status === 409 && isStale(err)) {
      $q.notify({ type: 'warning', message: t('recordBoard.stale') });
      open.value = false;
      emit('stale');
    } else $q.notify({ type: 'negative', message: err.message ?? t('recordBoard.moveFailed') });
  }
}
</script>

<template>
  <q-dialog v-model="open" persistent>
    <q-card class="board-move-form" data-testid="board-move-form">
      <q-card-section class="row items-center no-wrap">
        <div class="text-h6 col ellipsis-2-lines">{{ t('recordBoard.formTitle', { column: columnLabel }) }}</div>
        <q-btn flat round dense icon="close" :aria-label="t('dynamic.cancel')" data-testid="board-move-form-close" @click="open = false" />
      </q-card-section>
      <q-card-section class="board-move-form__body">
        <q-inner-loading :showing="!record" />
        <DynamicForm
          v-if="record" mode="edit" :schema="schema" :record="record" :server-errors="serverErrors" :saving="save.isPending.value" @submit="onSubmit"
        />
      </q-card-section>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.board-move-form { width: 52rem; max-width: 100%; }
.board-move-form__body { max-height: 75vh; overflow-y: auto; }
</style>
