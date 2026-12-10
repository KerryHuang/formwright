<script setup lang="ts">
import { computed, onBeforeUnmount, onMounted, ref } from 'vue';
import { useRoute } from 'vue-router';
import { useI18n } from 'vue-i18n';
import { holdAiConnectTicket } from 'src/application/mcp/ai-connect-session';
import DateSelect from 'src/components/framework/DateSelect.vue';
import type { McpOAuthInspect } from 'src/domain/mcp/mcp-types';
import { formatTime } from 'src/domain/ops/ops-format';
import { joinList } from 'src/i18n/translate';
import { AI_CONNECT_GUIDE_URL, leavePage, takeAiConnectFragment } from 'src/presentation/mcp/ai-connect-ticket';
import { scopeText } from 'src/presentation/mcp/token-text';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import { dynamicApi } from 'src/services/api/dynamic-api';
import type { ApiError } from 'src/services/api/http';
import { useIdentityStore } from 'src/stores/use-identity-store';

// AI 服務連接器同意頁（mcp4 設計 §7、§10.1）。能不能連、可勾哪些範圍、要不要重新驗證都由後端 inspect 算好，前端只照著顯示；
// client 名稱是對方自報的文字，一律用文字插值（不用 v-html）。允許、拒絕成功後整頁導回 AI 服務。
const { t, te } = useI18n();
const route = useRoute();
const identity = useIdentityStore();

type View = 'loading' | 'invalid' | 'blocked' | 'form';
const view = ref<View>('loading');
const reason = ref<string | null>(null);
const reasonHost = ref<string | null>(null);
const info = ref<McpOAuthInspect | null>(null);
let ticket: string | null = null;
let releaseTicket = () => {};
let unmounted = false;

const scopes = ref<string[]>([]);
const expiresOn = ref<string | null>(null);
const revokeExisting = ref(true);
const password = ref('');
const code = ref('');
const recoveryCode = ref('');
const useRecovery = ref(false);
const busy = ref(false);
const error = ref('');

const reasonText = computed(() => {
  const key = `aiConnect.reasons.${reason.value ?? 'oauthRequestExpired'}`;
  return te(key) ? t(key, { host: reasonHost.value ?? '' }) : t('aiConnect.reasons.other');
});

onMounted(async () => {
  // 登入過期清掉身分時，版面（router-view 以使用者為 key）會在導去登入頁前重掛本頁：這個實例不能把暫存讀掉
  if (!identity.userId) return;
  const fragment = takeAiConnectFragment(route.hash);
  ticket = fragment.ticket;
  if (ticket) releaseTicket = holdAiConnectTicket(ticket);
  // 授權端點在 redirect 可信之前的錯誤：不知道要導回哪裡，只顯示原因
  if (fragment.error || !ticket) {
    reason.value = fragment.error;
    reasonHost.value = fragment.host;
    view.value = 'invalid';
    return;
  }
  try {
    const r = await dynamicApi.inspectMcpOAuth(ticket);
    info.value = r;
    if (r.blocked) {
      reason.value = r.blocked;
      reasonHost.value = r.host ?? null;
      view.value = 'blocked';
      return;
    }
    scopes.value = [...(r.defaultScopes ?? [])];
    expiresOn.value = r.defaultExpiresOn ?? null;
    revokeExisting.value = true;
    view.value = 'form';
  } catch (e) {
    reason.value = (e as ApiError | null)?.code ?? null;
    view.value = 'invalid';
  }
});

onBeforeUnmount(() => {
  unmounted = true;
  releaseTicket();
});

function toggleScope(scope: string, on: boolean) {
  scopes.value = on ? [...scopes.value, scope] : scopes.value.filter((s) => s !== scope);
}

async function approve() {
  if (!ticket || busy.value) return;
  busy.value = true;
  error.value = '';
  const date = expiresOn.value && /^\d{4}-\d{2}-\d{2}$/.test(expiresOn.value) ? expiresOn.value : null;
  const proof = !info.value?.reauthRequired ? {}
    : !info.value.secondFactorRequired ? { password: password.value }
      : useRecovery.value ? { password: password.value, recoveryCode: recoveryCode.value.trim() } : { password: password.value, code: code.value.trim() };
  try {
    const r = await dynamicApi.approveMcpOAuth({ ticket, scopes: [...scopes.value], expiresOn: date, revokeExisting: revokeExisting.value, ...proof });
    if (unmounted) return;
    password.value = '';
    releaseTicket();
    leavePage(r.redirectUrl);
  } catch (e) {
    if (unmounted) return;
    const err = e as unknown as ApiError;
    error.value = joinList(leftoverMessages(err, [])) || t('aiConnect.failed');
    // 填表期間超過「剛登入」時限（設計 U-01）：重新 inspect 取得要不要驗證，已勾的範圍與到期日不動，畫面多出密碼欄
    if (err?.code === 'reauthFailed' && !info.value?.reauthRequired) await refreshReauth();
    busy.value = false;
  }
}

async function refreshReauth() {
  if (!ticket) return;
  try {
    const r = await dynamicApi.inspectMcpOAuth(ticket);
    if (r.blocked) {
      reason.value = r.blocked;
      reasonHost.value = r.host ?? null;
      view.value = 'blocked';
      return;
    }
    info.value = r;
  } catch {
    // 讀不到就維持原畫面與訊息，使用者回 AI 服務重新連線
  }
}

async function deny() {
  if (!ticket || busy.value) return;
  busy.value = true;
  error.value = '';
  try {
    const r = await dynamicApi.denyMcpOAuth(ticket);
    if (unmounted) return;
    releaseTicket();
    leavePage(r.redirectUrl);
  } catch (e) {
    if (unmounted) return;
    error.value = joinList(leftoverMessages(e as unknown as ApiError, [])) || t('aiConnect.failed');
    busy.value = false;
  }
}
</script>

<template>
  <q-page padding class="row justify-center items-start">
    <q-card flat bordered class="ai-connect-card" data-testid="ai-connect">
      <q-card-section v-if="view === 'loading'" class="row justify-center">
        <q-spinner size="32px" />
      </q-card-section>

      <template v-else-if="view === 'invalid' || view === 'blocked'">
        <q-card-section>
          <div class="text-h6">{{ t('aiConnect.blockedTitle') }}</div>
          <div class="q-mt-sm ai-wrap" data-testid="ai-connect-reason">{{ reasonText }}</div>
          <div v-if="error" class="text-negative q-mt-sm" data-testid="ai-connect-error">{{ error }}</div>
        </q-card-section>
        <q-card-actions v-if="view === 'blocked'" :align="$q.screen.lt.sm ? undefined : 'right'" :vertical="$q.screen.lt.sm">
          <q-btn color="primary" no-caps :label="t('aiConnect.back')" :loading="busy" data-testid="ai-connect-back" @click="deny" />
        </q-card-actions>
      </template>

      <q-form v-else-if="info" @submit.prevent="approve">
        <q-card-section>
          <div class="text-h6 ai-wrap" data-testid="ai-connect-title">{{ t('aiConnect.title', { name: info.clientName ?? '' }) }}</div>
          <i18n-t keypath="aiConnect.source" tag="div" scope="global" class="text-body2 q-mt-xs ai-wrap" data-testid="ai-connect-source">
            <template #client><code class="ai-host">{{ info.clientHost }}</code></template>
            <template #redirect><code class="ai-host">{{ info.redirectHost }}</code></template>
          </i18n-t>
        </q-card-section>

        <q-card-section v-if="info.loopback" class="q-pt-none">
          <q-banner dense class="bg-warning-soft" data-testid="ai-connect-loopback">{{ t('aiConnect.loopback') }}</q-banner>
        </q-card-section>

        <q-card-section class="q-pt-none q-gutter-sm">
          <div class="ai-wrap" data-testid="ai-connect-identity">{{ t('aiConnect.identity', { name: info.displayName ?? '', id: info.userId ?? '' }) }}</div>
          <fieldset class="ai-fieldset" data-testid="ai-connect-scopes">
            <legend class="text-caption">{{ t('aiTokens.dialog.scopes') }}</legend>
            <div v-for="s in info.scopes ?? []" :key="s" class="q-mb-xs">
              <q-checkbox
                :model-value="scopes.includes(s)" dense :label="scopeText(t, te, s)" :data-testid="`ai-connect-scope-${s}`"
                @update:model-value="(v) => toggleScope(s, v)"
              />
              <div class="text-caption text-muted q-ml-lg ai-wrap">{{ s }}</div>
              <div v-if="te(`aiTokens.scopeHints.${s}`)" class="text-caption q-ml-lg ai-wrap">{{ t(`aiTokens.scopeHints.${s}`) }}</div>
            </div>
          </fieldset>
          <DateSelect
            v-model="expiresOn" :label="t('aiTokens.dialog.expiresOn')" :hint="t('aiTokens.dialog.expiresHint', { max: info.maxExpiresOn ?? '' })"
            data-testid="ai-connect-expires"
          />
          <div v-if="(info.existingCount ?? 0) > 0" data-testid="ai-connect-existing">
            <div class="ai-wrap">{{ t('aiConnect.existing', {
              name: info.clientName ?? '', count: info.existingCount ?? 0,
              date: info.existingLastUsedUtc ? formatTime(info.existingLastUsedUtc) : t('aiTokens.neverUsed'),
            }) }}</div>
            <q-checkbox v-model="revokeExisting" dense :label="t('aiConnect.revokeExisting')" data-testid="ai-connect-revoke-existing" />
          </div>
          <template v-if="info.reauthRequired">
            <q-input
              v-model="password" type="password" autocomplete="current-password" :label="t('aiTokens.dialog.password')"
              :hint="t('aiConnect.passwordHint')" dense outlined data-testid="ai-connect-password"
            />
            <template v-if="info.secondFactorRequired">
              <q-input
                v-if="!useRecovery" v-model="code" inputmode="numeric" autocomplete="one-time-code" maxlength="6" :label="t('twoFactor.code')"
                dense outlined data-testid="ai-connect-code"
              />
              <q-input v-else v-model="recoveryCode" autocomplete="off" :label="t('twoFactor.recoveryCode')" dense outlined data-testid="ai-connect-recovery" />
              <q-btn
                flat dense no-caps :label="useRecovery ? t('twoFactor.useCode') : t('twoFactor.useRecovery')" data-testid="ai-connect-toggle-recovery"
                @click="useRecovery = !useRecovery"
              />
            </template>
          </template>
          <div class="text-caption text-muted ai-wrap" data-testid="ai-connect-notice">
            {{ t('aiConnect.notice') }}
            <router-link to="/account/ai-tokens">{{ t('aiTokens.title') }}</router-link> ·
            <a :href="AI_CONNECT_GUIDE_URL" target="_blank" rel="noopener noreferrer">{{ t('aiConnect.guide') }}</a>
          </div>
          <div v-if="error" class="text-negative ai-wrap" data-testid="ai-connect-error">{{ error }}</div>
        </q-card-section>

        <q-card-actions :align="$q.screen.lt.sm ? undefined : 'right'" :vertical="$q.screen.lt.sm" class="q-px-md q-pb-md">
          <q-btn type="submit" color="primary" no-caps :label="t('aiConnect.approve')" :disable="busy" :loading="busy" data-testid="ai-connect-approve" />
          <q-btn flat no-caps :label="t('aiConnect.deny')" :disable="busy" data-testid="ai-connect-deny" @click="deny" />
        </q-card-actions>
      </q-form>
    </q-card>
  </q-page>
</template>

<style scoped>
.ai-connect-card { width: 100%; max-width: 560px; }
.ai-wrap { overflow-wrap: anywhere; }
.ai-host { font-family: ui-monospace, SFMono-Regular, Menlo, Consolas, monospace; font-weight: 700; overflow-wrap: anywhere; }
.ai-fieldset { border: 1px solid var(--t-border); border-radius: var(--t-radius); margin: 0; padding: 4px 12px 8px; }
</style>
