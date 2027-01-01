<script setup lang="ts">
import { computed, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useAdminGroups } from 'src/application/dynamic/queries/admin-queries';
import { useRefetchApp, useSetIntegrationNotify } from 'src/application/dynamic/queries/apps-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { joinList } from 'src/i18n/translate';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import type { AppIntegrationNotifyEvent } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import LoadFailed from './LoadFailed.vue';
import DeniedField from 'src/components/framework/DeniedField.vue';
import { useLockedWhenDenied } from 'src/components/framework/useDialogScope';
import { useSessionToast } from 'src/stores/session-notices';

/** 調整整合事件的變更通知群組（#576）：多選，全部拿掉就是不通知任何人。 */
const props = defineProps<{ appKey: string; code: string; event: AppIntegrationNotifyEvent }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const toast = useSessionToast();
const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);
const adminGroups = useAdminGroups({ networkMode: 'always' });
const save = useSetIntegrationNotify(computed(() => props.appKey));
const refetchApp = useRefetchApp(computed(() => props.appKey));

/** 畫面上的設定以哪一版為準：打開時的，或被別人改過後重抓的。 */
const current = ref(props.event);
const picked = ref<number[]>(props.event.groups.map((g) => g.id));
const error = ref('');
const stale = ref(false);

const existing = computed(() => (adminGroups.data.value ?? []).map((g) => ({ value: g.id, label: name(g.nameI18n) })));
// 看過的群組名稱：選了之後群組才被刪掉，還說得出是哪一個
const seen = new Map<number, string>();
watch([existing, current], () => {
  for (const g of current.value.groups) seen.set(g.id, name(g.name));
  for (const o of existing.value) seen.set(o.value, o.label);
}, { immediate: true });
/** 選了但已經不存在的群組：要移除才能存。 */
const missing = computed(() => (adminGroups.data.value ? picked.value.filter((id) => !existing.value.some((o) => o.value === id)) : [])
  .map((id) => ({ value: id, label: seen.get(id) ?? `#${id}` })));
const options = computed(() => [...existing.value, ...missing.value.map((m) => ({ ...m, label: t('apps.detail.integration.notify.deleted', { name: m.label }) }))]);
// 名單在這次開框期間被拒過就不能改也不能存，重開才恢復（#634）
const locked = useLockedWhenDenied(() => true, adminGroups);
// 重抓期間還不知道選到的群組在不在，抓完才能存
const ready = computed(() => !locked.value && !!adminGroups.data.value && !adminGroups.isError.value && !adminGroups.isFetching.value);
const busy = ref(false);

async function submit() {
  error.value = '';
  stale.value = false;
  busy.value = true;
  try {
    await save.mutateAsync({ code: props.code, event: props.event.event, groupIds: picked.value, token: current.value.token });
    toast({ type: 'positive', message: t('apps.detail.integration.notify.saved') });
    emit('close');
  } catch (e) {
    const err = e as ApiError;
    // 群組可能剛被刪掉：重抓選項，把已經不在的標出來
    void adminGroups.refetch();
    const changed = err.status === 409 && err.code === 'integrationNotifyStale';
    if (!(changed || err.status === 404) || !(await reload(changed)))
      error.value = joinList(leftoverMessages(err, [])) || t('apps.detail.integration.notify.failed');
  } finally {
    busy.value = false;
  }
}

/** 設定已經被別人改過：換成最新的讓使用者再確認，不自動重送；事件已經不在就關掉。回傳有沒有處理好。 */
async function reload(changed: boolean) {
  try {
    const latest = (await refetchApp()).integrations.find((i) => i.code === props.code)?.notifyEvents.find((x) => x.event === props.event.event);
    if (!latest) {
      toast({ type: 'warning', message: t('apps.detail.integration.notify.gone') });
      emit('close');
      return true;
    }
    if (!changed) return false;
    current.value = latest;
    picked.value = latest.groups.map((g) => g.id);
    stale.value = true;
    return true;
  } catch {
    return false;
  }
}
</script>

<template>
  <q-dialog :model-value="true" :persistent="busy" @update:model-value="emit('close')">
    <q-card class="notify-dialog" data-testid="integration-notify-dialog">
      <q-card-section class="text-subtitle1">{{ t('apps.detail.integration.notify.title', { event: name(current.name) }) }}</q-card-section>
      <q-card-section class="q-pt-none">
        <LoadFailed v-if="adminGroups.isError.value" class="q-mb-sm" :message="t('apps.detail.groupMap.groupsFailed')" :loading="adminGroups.isFetching.value"
          data-testid="integration-notify-groups-failed" @retry="adminGroups.refetch()" />
        <DeniedField v-if="locked" reopen :label="t('apps.detail.integration.notify.groups')" />
        <q-select v-else v-model="picked" dense outlined multiple use-chips emit-value map-options :options="options" :loading="adminGroups.isLoading.value"
          :label="t('apps.detail.integration.notify.groups')" :disable="busy || !adminGroups.data.value" data-testid="integration-notify-groups" />
        <div v-if="stale" class="text-warning q-mt-sm" role="alert" data-testid="integration-notify-stale">{{ t('apps.detail.integration.notify.stale') }}</div>
        <div v-if="missing.length" class="text-negative q-mt-sm" role="alert" data-testid="integration-notify-missing">{{ t('apps.detail.integration.notify.missing', { groups: joinList(missing.map((m) => m.label)) }) }}</div>
        <p class="text-caption text-muted q-mt-sm q-mb-none">{{ t('apps.detail.integration.notify.hint') }}</p>
        <div v-if="error" class="text-negative q-mt-sm" role="alert" data-testid="integration-notify-error">{{ error }}</div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" :disable="busy" @click="emit('close')" />
        <q-btn color="primary" no-caps :label="t('dynamic.save')" :loading="busy" :disable="!ready || missing.length > 0" data-testid="integration-notify-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.notify-dialog { width: 100%; max-width: 480px; overflow-wrap: anywhere; }
</style>
