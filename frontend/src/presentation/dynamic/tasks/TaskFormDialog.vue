<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSentFrom } from 'src/components/framework/useDialogScope';
import { useUsers } from 'src/application/dynamic/queries/permissions-queries';
import { useCreateTask } from 'src/application/dynamic/queries/tasks-queries';
import DateSelect from 'src/components/framework/DateSelect.vue';
import GenericSelect from 'src/components/framework/GenericSelect.vue';
import { startAfterDue, type TaskDetail } from 'src/domain/dynamic/task-types';
import type { ApiError } from 'src/services/api/http';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { joinList } from 'src/i18n/translate';

// Creates a task: on a record (recordId) or a personal one (no recordId).
const props = defineProps<{ modelValue: boolean; recordId?: number; defaultAssignee?: string }>();
const emit = defineEmits<{ 'update:modelValue': [value: boolean]; created: [task: TaskDetail] }>();
const { t } = useI18n();
const identity = useIdentityStore();
const users = useUsers();
const create = useCreateTask();

const title = ref('');
const description = ref('');
const assignee = ref<string | null>(null);
const dueDate = ref<string | null>(null);
const startDate = ref<string | null>(null);
const startServerError = ref('');
const error = ref('');
const titleError = ref('');

// 結果回來時框可能已經關掉或重開：不關掉新的草稿，失敗改用通知說（#634）
const late = useLateNotify(() => (props.recordId == null ? [] : [['record', props.recordId], ['record-tasks', props.recordId]]));
const sentFrom = useSentFrom(() => props.modelValue);
// Start blank every time it opens, so a cancelled draft does not leak into the next task.
watch(() => props.modelValue, (open) => {
  if (!open) return;
  title.value = '';
  description.value = '';
  assignee.value = props.defaultAssignee ?? null;
  dueDate.value = null;
  startDate.value = null;
  startServerError.value = '';
  error.value = '';
  titleError.value = '';
});

watch([startDate, dueDate], () => { startServerError.value = ''; });
const startError = computed(() => (startAfterDue(startDate.value, dueDate.value) ? t('tasks.startAfterDue') : startServerError.value));

const userOptions = computed(() => (users.data.value ?? []).map((u) => ({ value: u.userId, label: u.displayName })));

async function submit() {
  const name = title.value.trim();
  titleError.value = name ? '' : t('tasks.titleRequired');
  if (!name || startAfterDue(startDate.value, dueDate.value)) return;
  error.value = '';
  const still = sentFrom();
  const notifyLate = late();
  try {
    const task = await create.mutateAsync({
      recordId: props.recordId,
      body: {
        title: name, description: description.value.trim() || null, assigneeUserId: assignee.value, dueDate: dueDate.value, startDate: startDate.value,
      },
    });
    emit('created', task);
    if (still()) emit('update:modelValue', false);
  } catch (e) {
    const err = e as ApiError;
    if (!still()) {
      notifyLate({ type: 'negative', message: `${name}${t('tasks.colon')}${err.errors ? joinList(Object.values(err.errors).flat()) : err.message || t('tasks.saveFailed')}` });
      return;
    }
    // 開始日的伺服器訊息掛在欄位下，其餘照舊顯示在表單底下
    const { startDate: startErrors, ...others } = err.errors ?? {};
    startServerError.value = startErrors?.[0] ?? '';
    const text = err.errors ? Object.values(others).flat().join(t('common.listSeparator')) : err.message;
    error.value = text || (startErrors ? '' : t('tasks.saveFailed'));
  }
}
</script>

<template>
  <q-dialog :model-value="modelValue" @update:model-value="(v) => emit('update:modelValue', v)">
    <q-card style="width: 480px; max-width: 95vw" data-testid="task-form">
      <q-card-section class="text-h6">{{ t('tasks.createTitle') }}</q-card-section>
      <q-card-section class="q-gutter-md">
        <q-input
          v-model="title" :label="`${t('tasks.fields.title')} *`" :maxlength="identity.nameLimits?.taskTitle" outlined dense autofocus
          :error="!!titleError" :error-message="titleError" data-testid="task-form-title" @keyup.enter="submit"
        />
        <q-input v-model="description" :label="t('tasks.fields.description')" type="textarea" :maxlength="identity.nameLimits?.taskDescription" autogrow outlined dense data-testid="task-form-description" />
        <GenericSelect v-model="assignee" :label="t('tasks.fields.assignee')" :options="userOptions" data-testid="task-form-assignee" @update:model-value="(v) => (assignee = v as string | null)" />
        <DateSelect v-model="startDate" :label="t('tasks.fields.startDate')" :error="startError" data-testid="task-form-start" />
        <DateSelect v-model="dueDate" :label="t('tasks.fields.dueDate')" />
        <div v-if="error" class="text-negative text-caption" data-testid="task-form-error">{{ error }}</div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('tasks.cancel')" v-close-popup />
        <q-btn color="primary" :label="t('tasks.create')" :loading="create.isPending.value" :disable="!!startError" data-testid="task-form-submit" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
