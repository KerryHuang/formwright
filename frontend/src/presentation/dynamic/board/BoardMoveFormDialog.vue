<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRecord, useSaveRecord } from 'src/application/dynamic/queries/records-queries';
import type { DetailRowPayload, ModuleSchema } from 'src/domain/dynamic/types';
import { useCloseWhenDenied } from 'src/components/framework/useDialogScope';
import { landedIn } from 'src/domain/dynamic/record-board';
import DynamicForm from 'src/presentation/dynamic/components/DynamicForm.vue';
import { isStale, messagesOutside } from 'src/presentation/dynamic/designer/api-error';
import { useSends } from 'src/presentation/dynamic/pending-sends';
import { joinList } from 'src/i18n/translate';
import type { ApiError } from 'src/services/api/http';
import { useSessionToast } from 'src/stores/session-notices';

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
const toast = useSessionToast();

const recordQuery = useRecord(computed(() => (open.value ? props.recordId : Number.NaN)), true);
const save = useSaveRecord();
const serverErrors = ref<Record<string, string[]>>();
const { sending, begin } = useSends();
watch(open, (v) => {
  if (!v) return;
  serverErrors.value = props.initialErrors;
  const id = props.recordId;
  // 第一次讀就已經不在（例如剛被別人刪掉）：沒有內容可以填，說明後收掉並讓看板重新整理，不能一直停在載入中
  void recordQuery.refetch().then(({ error }) => {
    if (!open.value || props.recordId !== id || (error as ApiError | null)?.status !== 404) return;
    toast({ type: 'warning', message: t('recordBoard.stale') });
    open.value = false;
    emit('stale');
  });
});
useCloseWhenDenied(() => (open.value ? props.recordId : null), () => recordQuery.losses.value, () => { open.value = false; });
const ready = computed(() => (recordQuery.forbidden.value || recordQuery.gone.value ? undefined : recordQuery.data.value));

/**
 * 表單拿原記錄當唯讀判斷與變更比對的基準（審查 r1 必修 1：目標狀態若會觸發「全單唯讀」，不能提前鎖住表單）；
 * 目標欄的值當成未存的變更預填，必填規則（例如「失敗時要填原因」）照目標狀態判斷。
 */
const changes = computed(() => ({ [props.groupByKey]: props.value }));
// 表單裡上傳附件會自己存檔、換掉版本；重新載入記錄時以載入的版本為準（同 FormPage）
const uploadedRowVersion = ref<string>();
watch(() => recordQuery.data.value?.rowVersion, () => { uploadedRowVersion.value = undefined; });

async function onSubmit(values: Record<string, unknown>, details: Record<string, DetailRowPayload[]>) {
  const r = ready.value;
  if (!open.value || !r || r.id !== props.recordId || r.moduleKey !== props.schema.key) return;
  const [key, value] = [props.groupByKey, props.value];
  const here = () => open.value && props.recordId === r.id && props.groupByKey === key && props.value === value;
  // 編輯模式只送改過的值；分欄欄位是預填的，要自己帶上
  const body = {
    moduleKey: props.schema.key, id: r.id, values: { ...values, [key]: value }, rowVersion: uploadedRowVersion.value ?? r.rowVersion,
    details: Object.keys(details).length ? details : undefined,
  };
  const send = begin(`edit:${r.id}`, body);
  if (!send) return;
  serverErrors.value = undefined;
  try {
    const saved = await save.mutateAsync({ ...body, idempotencyKey: send.key });
    send.succeeded();
    if (here()) open.value = false;
    // 後端略過不可寫的輸入仍回 200：分欄欄位沒變就是沒移成，通知並讓看板重新整理（審查 r1 必修 2）
    if (!landedIn(saved, key, value)) {
      toast({ type: 'negative', message: t('recordBoard.moveIgnored') });
      emit('stale');
      return;
    }
    emit('saved');
  } catch (e) {
    const err = e as ApiError;
    send.rejected(err.status);
    if (err.status === 400 && err.errors && here()) {
      serverErrors.value = err.errors;
      const keys = ['_record', ...props.schema.blocks.flatMap((b) => b.fields.map((f) => f.key))];
      const rest = messagesOutside(err.errors, keys);
      if (rest.length) toast({ type: 'negative', message: joinList(rest) });
    } else if (err.status === 409 && isStale(err)) {
      toast({ type: 'warning', message: t('recordBoard.stale') });
      if (here()) open.value = false;
      emit('stale');
    } else toast({ type: 'negative', message: err.message ?? t('recordBoard.moveFailed') });
  } finally {
    send.end();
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
        <q-inner-loading :showing="!ready" />
        <DynamicForm
          v-if="ready" mode="edit" :schema="schema" :record="ready" :changes="changes"
          :server-errors="serverErrors" :saving="sending(`edit:${recordId}`)" @submit="onSubmit" @row-version="(v) => (uploadedRowVersion = v)"
        />
      </q-card-section>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.board-move-form { width: 52rem; max-width: 100%; }
.board-move-form__body { max-height: 75vh; overflow-y: auto; }
</style>
