<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, ref, toRef } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRetryIntegration, useSetIntegration } from 'src/application/dynamic/queries/apps-queries';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { joinList } from 'src/i18n/translate';
import type { AppDetail, AppIntegrationInfo, AppIntegrationNotifyEvent } from 'src/services/api/dynamic-api';
import CatchUpDialog from './CatchUpDialog.vue';
import NotifyGroupsDialog from './NotifyGroupsDialog.vue';
import { useAppActions } from './use-app-actions';

/** 積木包詳細頁的整合區（階段 5 設計 §9.2）：狀態與原因、啟停、受阻時重試、補連動、調整變更通知的群組（#576）。390 用卡片，其餘用表格。 */
// partnersState：夥伴清單還沒載入或載入失敗時，不能把「不知道」寫成「沒開」
const props = defineProps<{ app: AppDetail; appName: (id: string) => string; isOpen: (id: string) => boolean; partnersState: 'loading' | 'failed' | 'ready' }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const { me, send: sendApp } = useAppActions();
const key = computed(() => props.app.key);
const setEnabled = useSetIntegration(key);
const retry = useRetryIntegration(key);
const app = toRef(props, 'app');

const name = (n: Parameters<typeof resolveI18n>[0]) => resolveI18n(n, locale.value);
// 後端要系統管理員＋設計器 Edit；看得到這一頁的一定是系統管理員，這裡只看設計器
const canEdit = computed(() => me.data.value?.isSystemAdmin === true && !!me.data.value?.designer.edit);
const busy = computed(() => setEnabled.isPending.value || retry.isPending.value);
const partners = (i: AppIntegrationInfo) => joinList(i.partners.map((p) => props.appName(p.id)));
const COLORS: Record<AppIntegrationInfo['status'], string> = {
  Active: 'positive', Suspended: 'warning', Waiting: 'secondary', Held: 'warning', Blocked: 'negative', Disabled: 'secondary',
};

// 等待、暫停、擋下的原因多半是夥伴沒開：用夥伴名稱寫；其他原因（撞名、夥伴是範本等）照後端的說明，去掉前面的代碼
function reason(i: AppIntegrationInfo): string {
  if (['Waiting', 'Suspended', 'Held'].includes(i.status)) {
    if (app.value.status !== 'Open') return t('apps.detail.integration.ownerClosed');
    if (props.partnersState === 'loading') return '';
    if (props.partnersState === 'failed') return t('apps.detail.integration.partnersFailed');
    const missing = i.partners.filter((p) => !props.isOpen(p.id));
    if (missing.length) return t('apps.detail.integration.notOpen', { apps: joinList(missing.map((p) => props.appName(p.id))) });
  }
  return (i.reason ?? '').replace(/^[A-Za-z]+:\s*/, '');
}

function send(i: AppIntegrationInfo, enabled: boolean) {
  const sent = sendApp(key.value);
  setEnabled.mutate({ code: i.code, enabled }, {
    onSuccess: (r) => {
      disabling.value = null;
      sent.warn(r);
      $q.notify({ type: 'positive', message: t(enabled ? 'apps.detail.integration.enabled' : 'apps.detail.integration.disabled', { name: name(i.name) }) });
    },
    onError: (e) => sent.fail(e, t('apps.detail.integration.failed')),
  });
}
// 停用先確認：停用期間的單據不會自動補連動
const disabling = ref<AppIntegrationInfo | null>(null);
const toggle = (i: AppIntegrationInfo) => { if (i.enabled) disabling.value = i; else send(i, true); };
function doRetry(i: AppIntegrationInfo) {
  const sent = sendApp(key.value);
  retry.mutate(i.code, {
    // 重試可能仍受阻：結果看重抓後的狀態，這裡只說已重試
    onSuccess: (r) => {
      $q.notify({ type: 'info', message: t('apps.detail.integration.retried') });
      sent.warn(r);
    },
    onError: (e) => sent.fail(e, t('apps.detail.integration.failed')),
  });
}
const catching = ref<AppIntegrationInfo | null>(null);
const notifying = ref<{ code: string; event: AppIntegrationNotifyEvent } | null>(null);
const notified = (e: AppIntegrationNotifyEvent) => (e.groups.length ? joinList(e.groups.map((g) => name(g.name))) : t('apps.detail.integration.notify.nobody'));
</script>

<template>
  <section class="q-mb-lg" data-testid="app-integrations">
    <div class="text-subtitle1 text-weight-medium">{{ t('apps.detail.integration.title') }}</div>
    <div v-if="!app.integrations.length" class="text-muted">{{ t('apps.detail.integration.empty') }}</div>
    <template v-else>
      <div v-if="!canEdit" class="text-caption text-muted q-mb-xs" data-testid="integration-readonly">{{ t('apps.detail.integration.readonlyHint') }}</div>
      <div class="integrations" role="table" :aria-label="t('apps.detail.integration.title')">
        <div class="integration integration--head text-caption text-muted" role="row">
          <span role="columnheader">{{ t('apps.detail.integration.name') }}</span>
          <span role="columnheader">{{ t('apps.detail.status') }}</span>
          <span role="columnheader">{{ t('apps.detail.integration.onPartnerClosed') }}</span>
          <span role="columnheader">{{ t('apps.detail.actions') }}</span>
        </div>
        <div v-for="i in app.integrations" :key="i.code" class="integration" role="row" :data-testid="`integration-${i.code}`">
          <div role="cell">
            <div class="text-weight-medium">{{ name(i.name) }}</div>
            <div class="text-caption text-muted">{{ t('apps.detail.integration.partners', { apps: partners(i) }) }}</div>
            <div v-for="e in i.notifyEvents" :key="e.event" class="text-caption" data-testid="integration-notify">
              {{ t('apps.detail.integration.notify.line', { event: name(e.name), groups: notified(e) }) }}
              <q-btn flat dense no-caps size="sm" color="primary" :label="t('apps.detail.integration.notify.adjust')" :aria-label="t('apps.detail.integration.notify.title', { event: name(e.name) })"
                :disable="!canEdit" data-testid="integration-notify-adjust" @click="notifying = { code: i.code, event: e }" />
            </div>
          </div>
          <div role="cell">
            <q-badge :color="COLORS[i.status]" data-testid="integration-status">{{ t(`apps.detail.integration.state.${i.status}`) }}</q-badge>
            <div v-if="reason(i)" class="text-body2" data-testid="integration-reason">{{ reason(i) }}</div>
            <div v-for="n in i.notices ?? []" :key="n" class="text-caption text-warning" data-testid="integration-notice">{{ n }}</div>
            <div v-if="i.status === 'Suspended'" class="text-caption text-warning" data-testid="integration-suspended-note">
              {{ t('apps.detail.integration.suspendedNote') }}
              <template v-if="i.catchUp.length">{{ t('apps.detail.integration.suspendedCatchUp') }}</template>
            </div>
          </div>
          <div role="cell">
            <span class="integration__wide">{{ t(`apps.detail.integration.policy.${i.onPartnerClosed}`) }}</span>
            <span class="integration__label">{{ t('apps.detail.integration.onPartnerClosedLine', { policy: t(`apps.detail.integration.policy.${i.onPartnerClosed}`) }) }}</span>
          </div>
          <div role="cell" class="integration__actions">
            <q-btn v-if="i.catchUp.length" outline dense no-caps class="text-default" :label="t('dynamic.catchUp.run')" data-testid="integration-catch-up" @click="catching = i" />
            <q-btn v-if="i.status === 'Blocked'" color="primary" dense no-caps :label="t('apps.detail.integration.retry')" :disable="!canEdit || busy" data-testid="integration-retry" @click="doRetry(i)" />
            <q-btn outline dense no-caps class="text-default" :label="t(i.enabled ? 'apps.detail.integration.disable' : 'apps.detail.integration.enable')"
              :disable="!canEdit || busy" data-testid="integration-toggle" @click="toggle(i)" />
          </div>
        </div>
      </div>
    </template>

    <q-dialog :model-value="!!disabling" @update:model-value="disabling = null">
      <q-card v-if="disabling" class="integration-dialog" data-testid="integration-disable-dialog">
        <q-card-section class="text-subtitle1">{{ t('apps.detail.integration.disableTitle', { name: name(disabling.name) }) }}</q-card-section>
        <q-card-section class="q-pt-none">{{ t('apps.detail.integration.disableHint') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn flat no-caps :label="t('dynamic.cancel')" @click="disabling = null" />
          <q-btn color="negative" no-caps :label="t('apps.detail.integration.disable')" :loading="setEnabled.isPending.value" data-testid="integration-disable-confirm" @click="send(disabling, false)" />
        </q-card-actions>
      </q-card>
    </q-dialog>
    <CatchUpDialog v-if="catching" :app-key="app.key" :integration="catching" @close="catching = null" />
    <NotifyGroupsDialog v-if="notifying" :app-key="app.key" :code="notifying.code" :event="notifying.event" @close="notifying = null" />
  </section>
</template>

<style scoped>
.integrations { border: 1px solid var(--t-border); border-radius: 4px; }
.integration { display: grid; grid-template-columns: minmax(0, 3fr) minmax(0, 4fr) minmax(0, 2fr) minmax(0, 3fr); gap: 0.75rem; padding: 0.5rem 0.75rem; align-items: start; }
.integration + .integration { border-top: 1px solid var(--t-border); }
.integration > * { min-width: 0; overflow-wrap: anywhere; }
.integration__actions { display: flex; flex-wrap: wrap; gap: 0.5rem; }
.integration__label { display: none; }
.integration-dialog { width: 100%; max-width: 480px; overflow-wrap: anywhere; }
/* 390：每個整合一張卡片，操作鈕在下方 */
@media (max-width: 599px) {
  .integrations { border: 0; }
  .integration { grid-template-columns: minmax(0, 1fr); border: 1px solid var(--t-border); border-radius: 4px; gap: 0.5rem; margin-bottom: 0.5rem; }
  .integration--head { display: none; }
  .integration__label { display: inline; }
  .integration__wide { display: none; }
}
</style>
