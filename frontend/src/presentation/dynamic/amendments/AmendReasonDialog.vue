<script setup lang="ts">
import { ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';

/**
 * 進入變更狀態前填變更原因（s2f §4.2）。必填時空白不送（後端一樣會擋，先擋只是少一次往返）；
 * 原因長度上限只在後端檢查，超過時由呼叫端顯示後端訊息。
 */
const props = defineProps<{ modelValue: boolean; stateLabel: string; reasonRequired: boolean; loading?: boolean }>();
const emit = defineEmits<{ 'update:modelValue': [boolean]; confirm: [reason: string] }>();
const { t } = useI18n();

const reason = ref('');
const missing = ref(false);
watch(() => props.modelValue, (open) => { if (open) { reason.value = ''; missing.value = false; } });

function confirm() {
  const text = reason.value.trim();
  if (props.reasonRequired && !text) {
    missing.value = true;
    return;
  }
  emit('confirm', text);
}
</script>

<template>
  <q-dialog :model-value="modelValue" persistent @update:model-value="(v: boolean) => emit('update:modelValue', v)">
    <q-card style="width: 480px; max-width: 95vw" data-testid="amend-dialog">
      <q-card-section class="text-h6">{{ t('dynamic.amend.dialogTitle', { state: stateLabel }) }}</q-card-section>
      <q-card-section class="q-pt-none">
        <q-input
          v-model="reason" type="textarea" outlined autogrow autofocus :label="t('dynamic.amend.reason')"
          :error="missing" :error-message="t('dynamic.amend.reasonRequired')" data-testid="amend-reason"
          @update:model-value="missing = false"
        />
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat :label="t('dynamic.cancel')" v-close-popup />
        <q-btn color="primary" :label="t('dynamic.amend.confirm')" :loading="loading" data-testid="amend-confirm" @click="confirm" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
