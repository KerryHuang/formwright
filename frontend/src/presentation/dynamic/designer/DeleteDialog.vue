<script setup lang="ts">
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { useQueryClient } from '@tanstack/vue-query';
import { computed, onUnmounted, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { refreshAfterDelete } from 'src/application/dynamic/queries/modules-queries';
import type { DeleteCheck, DeleteTargetRef } from 'src/domain/dynamic/types';
import { useLeaveNotify } from 'src/presentation/dynamic/use-leave-notify';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { useSessionToast } from 'src/stores/session-notices';

/**
 * 模組、欄位、區塊的安全刪除：先預檢（擋下就列出原因與來源），可刪才顯示永久清除的警告與筆數，
 * 確認時把使用者看到的筆數一起送出；後端筆數對不上（又有人刪了記錄）會回 409，這裡換成新數字並要求重新確認。
 * 刪掉整個模組成功後帶去模組清單。`module`：這一頁的模組，區塊與欄位的名稱都從它讀來。
 */
const props = defineProps<{ modelValue: boolean; target: DeleteTargetRef | null; name: string; module: string }>();
const emit = defineEmits<{ 'update:modelValue': [value: boolean] }>();

const { t } = useI18n();
const toast = useSessionToast();
const notifyError = useNotifyError();
const qc = useQueryClient();
const { watchLeave, openResult } = useLeaveNotify(() => [['module', props.module]]);
let gone = false;
onUnmounted(() => { gone = true; });

const loading = ref(false);
const forbidden = ref(false);
const check = ref<DeleteCheck | null>(null);
const stale = ref(false);
const typedKey = ref('');
const acknowledged = ref(false);
const deleting = ref(false);

const moduleKey = computed(() => (props.target?.kind === 'module' ? props.target.key : null));
const confirmed = computed(() => (moduleKey.value !== null ? typedKey.value === moduleKey.value : acknowledged.value));
const canSubmit = computed(() => !!check.value?.canDelete && confirmed.value && !deleting.value);

function resetConfirmation() {
  typedKey.value = '';
  acknowledged.value = false;
}

async function load() {
  const { target } = props;
  if (!target) return;
  // 檢查途中可以先關掉、改刪別的：晚到的結果只屬於當時那一個（#634）
  const here = () => props.target === target;
  loading.value = true;
  forbidden.value = false;
  check.value = null;
  stale.value = false;
  resetConfirmation();
  try {
    const result = await dynamicApi.deleteCheck(target);
    if (here()) check.value = result;
  } catch (e) {
    if (!here()) return;
    if (isForbidden(e)) forbidden.value = true;
    else notifyError(e, t('designer.delete.checkFailed'));
  } finally {
    if (here()) loading.value = false;
  }
}

watch(() => props.modelValue, (open) => { if (open) void load(); }, { immediate: true });

async function submit() {
  if (!props.target || !check.value || !canSubmit.value) return;
  deleting.value = true;
  // 換到另一個模組時頁面沿用、props 換人：名稱送出前就記下
  const label = { name: props.name };
  const target = props.target;
  const trip = watchLeave(() => !gone && props.modelValue && props.target === target, { deletes: target.kind === 'module' });
  try {
    await dynamicApi.deleteTarget(target, check.value.purge.records);
    // 刪掉的是整個模組時，這一頁可能已經先讀到 404、把框收掉，那不算離開：只看人還在不在這一次進入的頁面
    const place = await (target.kind === 'module' ? trip.away() : trip.where());
    if (place === 'ended') return;
    const left = () => trip.notifyLeft('positive', t('designer.delete.leftDone', label));
    if (place === 'here') {
      toast({ type: 'positive', message: t('designer.delete.done') });
      emit('update:modelValue', false);
    } else left();
    const refreshed = refreshAfterDelete(qc, target);
    if (place !== 'here' || target.kind !== 'module') return;
    await refreshed;
    // 清單重抓期間自己走掉的，不再帶去模組清單
    if (await trip.away() === 'here') await openResult(trip, '/system/dynamic-modules', t('designer.modules'), left);
  } catch (e) {
    const err = e as ApiError;
    const place = await trip.where();
    if (place === 'ended') return;
    if (place === 'left') {
      const reason = err.deleteCheck
        ? (err.deleteCheck.canDelete ? [t('designer.delete.purgeChanged')] : err.deleteCheck.blockers.map(blockerLine))
        : [err.message || t('designer.delete.failed')];
      trip.notifyLeft('negative', t('designer.delete.leftFailed', label), reason);
      return;
    }
    if (err.status === 409 && err.deleteCheck) {
      // 筆數變了或剛被別人引用：換成最新的檢查結果，已輸入的確認作廢
      stale.value = err.deleteCheck.canDelete;
      check.value = err.deleteCheck;
      resetConfirmation();
    } else if (isForbidden(e)) {
      forbidden.value = true;
    } else {
      notifyError(err, t('designer.delete.failed'));
    }
  } finally {
    trip.stop();
    deleting.value = false;
  }
}

// 模組啟用中、還有記錄的 name 本身就是模組顯示名稱；其他原因有 moduleName 就用（缺時退回代碼），與 name 相同不重複列
// 看不到的來源（hidden）只列種類與後端說明句，說明句已含筆數，不再接「N 筆」
const blockerLine = (b: DeleteCheck['blockers'][number]) => {
  if (b.hidden) return [t(`designer.delete.kind.${b.kind}`), b.name].join(' · ');
  const module = b.kind === 'moduleActive' || b.kind === 'liveRecords' ? null : (b.moduleName ?? b.moduleKey);
  return [t(`designer.delete.kind.${b.kind}`), module !== b.name ? module : null, b.name, b.count != null ? t('designer.delete.count', { n: b.count }) : null]
    .filter((x) => x != null && x !== '').join(' · ');
};
</script>

<template>
  <q-dialog :model-value="modelValue" persistent data-testid="delete-dialog" @update:model-value="emit('update:modelValue', $event)">
    <q-card style="min-width: 480px; max-width: 90vw">
      <q-card-section class="text-h6">{{ t('designer.delete.title', { name }) }}</q-card-section>

      <q-card-section v-if="loading" class="text-muted">{{ t('designer.delete.checking') }}</q-card-section>

      <q-card-section v-else-if="forbidden" class="text-negative" data-testid="delete-forbidden">
        {{ t('designer.delete.forbidden') }}
      </q-card-section>

      <q-card-section v-else-if="check && !check.canDelete">
        <div class="q-mb-sm">{{ t('designer.delete.blockedIntro') }}</div>
        <q-list dense bordered separator data-testid="delete-blockers">
          <q-item v-for="(b, i) in check.blockers" :key="`${b.kind}-${b.moduleKey}-${b.id}-${i}`">
            <q-item-section>{{ blockerLine(b) }}</q-item-section>
          </q-item>
        </q-list>
      </q-card-section>

      <q-card-section v-else-if="check" class="q-gutter-md">
        <div v-if="stale" class="text-negative" data-testid="delete-stale">{{ t('designer.delete.purgeChanged') }}</div>
        <div class="text-negative" data-testid="delete-warning">
          <div class="text-weight-bold">{{ t('designer.delete.warnTitle') }}</div>
          <div>
            {{ check.purge.records + check.purge.indexRows + check.purge.historyRows > 0
              ? t('designer.delete.warnPurge', check.purge)
              : t('designer.delete.warnNone') }}
          </div>
        </div>
        <q-input
          v-if="moduleKey !== null" v-model="typedKey" outlined dense autofocus data-testid="delete-confirm-input"
          :label="t('designer.delete.confirmKey', { key: moduleKey })"
        />
        <q-checkbox v-else v-model="acknowledged" :label="t('designer.delete.confirmCheck')" data-testid="delete-confirm-check" />
      </q-card-section>

      <q-card-actions align="right">
        <q-btn flat :label="t('designer.close')" :disable="deleting" data-testid="delete-close" @click="emit('update:modelValue', false)" />
        <q-btn
          v-if="check?.canDelete && !forbidden" color="negative" :label="t('designer.delete.submit')" :disable="!canSubmit"
          :loading="deleting" data-testid="delete-submit" @click="submit"
        />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>
