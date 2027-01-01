<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useDeletePeriodLock, usePeriodLocks } from 'src/application/dynamic/queries/period-lock-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope, useOpenedDialog } from 'src/components/framework/useDialogScope';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { PeriodLockGroup } from 'src/domain/dynamic/period-lock-types';
import PeriodLockDefinitionDialog from 'src/presentation/period-locks/PeriodLockDefinitionDialog.vue';
import PeriodLockHistoryDialog from 'src/presentation/period-locks/PeriodLockHistoryDialog.vue';
import PeriodLockHistoryList from 'src/presentation/period-locks/PeriodLockHistoryList.vue';
import PeriodLockThroughDialog from 'src/presentation/period-locks/PeriodLockThroughDialog.vue';
import { isForbidden } from 'src/services/api/http';

// 期間鎖定頁（s3b §12.2）：每個鎖定組一張卡——名稱、鎖定日或「尚未鎖定」、成員（模組＋依據欄位）、「鎖定到…」「解鎖到…」（依授權）、
// 最近 5 筆歷程與「看全部」。系統管理員另可新增、編輯定義、刪除（應用程式宣告的不能刪）。390 與 820 單欄，1366 起兩欄。
const { t, locale } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const locks = usePeriodLocks();
const remove = useDeletePeriodLock();
const list = computed(() => locks.data.value?.groups ?? []);
const forbidden = computed(() => isForbidden(locks.error.value));

const through = ref<{ group: PeriodLockGroup; mode: 'lock' | 'unlock' } | null>(null);
const defining = ref<{ group: PeriodLockGroup | null } | null>(null);
const historyOf = ref<PeriodLockGroup | null>(null);
const name = (g: PeriodLockGroup) => resolveI18n(g.name, locale.value);
const atMax = computed(() => !!locks.data.value && list.value.length >= locks.data.value.maxGroups);

const confirming = useOpenedDialog();
function confirmDelete(g: PeriodLockGroup) {
  confirming.track($q.dialog({ message: t('periodLocks.deleteConfirm', { name: name(g) }), cancel: true, persistent: true })).onOk(async () => {
    try {
      await remove.mutateAsync(g.code);
    } catch (e) {
      notifyError(e);
    }
  });
}

useDialogScope({ denied: () => forbidden.value }, () => {
  through.value = null;
  defining.value = null;
  historyOf.value = null;
  confirming.hide();
});
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="locks.isError.value" class="text-negative">{{ t('ops.loadFailed') }}</div>
    <div v-else-if="!locks.data.value" class="text-muted">{{ t('designer.loading') }}</div>
    <div v-else class="column no-wrap q-gutter-y-md">
      <div class="row items-center q-gutter-sm">
        <div class="text-h6 col">{{ t('periodLocks.title') }}</div>
        <q-btn
          v-if="locks.data.value.canDefine" color="primary" no-caps icon="add" :label="t('periodLocks.add')" :disable="atMax"
          data-testid="period-lock-add" @click="defining = { group: null }"
        >
          <q-tooltip v-if="atMax">{{ t('periodLocks.max', { n: locks.data.value.maxGroups }) }}</q-tooltip>
        </q-btn>
      </div>
      <div class="text-caption text-muted">{{ t('periodLocks.hint') }}</div>
      <div v-if="!list.length" class="text-muted" data-testid="period-locks-empty">{{ t('periodLocks.empty') }}</div>
      <div class="period-locks-grid">
        <q-card v-for="g in list" :key="g.code" flat bordered :data-testid="`period-lock-${g.code}`">
          <q-card-section class="column q-gutter-y-xs">
            <div class="row items-center q-gutter-sm">
              <div class="text-subtitle1 wrap-anywhere">{{ name(g) }}</div>
              <q-badge v-if="g.fromApp" color="muted">{{ t('periodLocks.fromApp') }}</q-badge>
            </div>
            <div :class="g.lockedThrough ? 'text-weight-medium' : 'text-muted'" :data-testid="`period-lock-through-${g.code}`">
              <q-icon :name="g.lockedThrough ? 'lock' : 'lock_open'" class="q-mr-xs" />
              {{ g.lockedThrough ? t('periodLocks.lockedThrough', { date: g.lockedThrough }) : t('periodLocks.notLocked') }}
            </div>
          </q-card-section>
          <q-separator />
          <q-card-section class="column q-gutter-y-xs">
            <div class="text-caption text-muted">{{ t('periodLocks.members') }}</div>
            <ul class="q-my-none q-pl-md wrap-anywhere">
              <li v-for="m in g.members" :key="m.module">
                {{ t('periodLocks.member', { module: resolveI18n(m.moduleName, locale), field: resolveI18n(m.dateFieldLabel, locale) }) }}
                <div v-if="!m.dateFieldRequired && locks.data.value.canDefine" class="text-caption text-muted">{{ t('periodLocks.requiredHint') }}</div>
              </li>
            </ul>
          </q-card-section>
          <q-separator />
          <q-card-section class="column q-gutter-y-xs">
            <div class="text-caption text-muted">{{ t('periodLocks.history') }}</div>
            <PeriodLockHistoryList :items="g.recentHistory" />
          </q-card-section>
          <q-card-actions class="row wrap">
            <q-btn
              v-if="g.canLock" color="primary" no-caps icon="lock" :label="t('periodLocks.lock')" :data-testid="`period-lock-lock-${g.code}`"
              @click="through = { group: g, mode: 'lock' }"
            />
            <q-btn
              v-if="g.canUnlock && g.lockedThrough" outline color="primary" no-caps icon="lock_open" :label="t('periodLocks.unlock')"
              :data-testid="`period-lock-unlock-${g.code}`" @click="through = { group: g, mode: 'unlock' }"
            />
            <q-btn flat no-caps color="primary" :label="t('periodLocks.historyAll')" :data-testid="`period-lock-history-${g.code}`" @click="historyOf = g" />
            <q-space />
            <template v-if="locks.data.value.canDefine">
              <q-btn flat no-caps icon="edit" :label="t('periodLocks.edit')" :data-testid="`period-lock-edit-${g.code}`" @click="defining = { group: g }" />
              <q-btn
                v-if="!g.fromApp" flat no-caps color="negative" icon="delete" :label="t('periodLocks.delete')" :data-testid="`period-lock-delete-${g.code}`"
                @click="confirmDelete(g)"
              />
            </template>
          </q-card-actions>
        </q-card>
      </div>
    </div>
    <PeriodLockThroughDialog
      v-if="through && locks.data.value" :group="through.group" :mode="through.mode" :today="locks.data.value.today" @close="through = null"
    />
    <PeriodLockDefinitionDialog v-if="defining" :group="defining.group" @close="defining = null" />
    <PeriodLockHistoryDialog v-if="historyOf" :group="historyOf" @close="historyOf = null" />
  </q-page>
</template>

<style scoped>
.period-locks-grid {
  display: grid;
  grid-template-columns: minmax(0, 1fr);
  gap: 16px;
}
@media (min-width: 1200px) {
  .period-locks-grid {
    grid-template-columns: repeat(2, minmax(0, 1fr));
  }
}
.wrap-anywhere {
  overflow-wrap: anywhere;
}
</style>
