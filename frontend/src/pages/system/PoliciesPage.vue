<script setup lang="ts">
import { Dialog, useQuasar } from 'quasar';
import { computed, reactive, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { useDialogScope, useOpenedDialog } from 'src/components/framework/useDialogScope';
import { useAuthOptions } from 'src/application/dynamic/queries/auth-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useSaveSystemPolicy, useSystemPolicies } from 'src/application/dynamic/queries/policies-queries';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { setBusinessOffset } from 'src/domain/dynamic/business-time';
import { groupByCategory, policyHelpText, policyRangeText, policyValueText, samePolicyValue, type PolicyValue, type SystemPolicy } from 'src/domain/dynamic/policy-types';
import { TWO_FACTOR_MODE, TWO_FACTOR_REQUIRE_ADMINS, adminsFixed, operatorMustEnrollAfterSave } from 'src/domain/dynamic/two-factor-policy';
import PolicyValueEditor from 'src/presentation/policies/PolicyValueEditor.vue';
import { useRecipientNames } from 'src/presentation/policies/useRecipientNames';
import { joinList } from 'src/i18n/translate';
import { useSessionNotify, useSessionToast } from 'src/stores/session-notices';

const { t, locale } = useI18n();
const me = useMe();
const notifyKept = useSessionNotify();
const isAdmin = computed(() => me.data.value?.isSystemAdmin === true);
// 非系統管理員不送請求（API 本來就會回 403）
const policies = useSystemPolicies({ enabled: isAdmin });
const save = useSaveSystemPolicy();
const { options: recipientOptions, names, ready: recipientsReady } = useRecipientNames(isAdmin);
// Demo 站的帳號安全分類唯讀（帳號安全設計 §13.5）：後端照樣回 403，這裡不讓人改了才被擋（走查 G2）
const authOptions = useAuthOptions();
const readonlyRow = (p: SystemPolicy) => authOptions.data.value?.demoLoginEnabled === true && p.category === 'auth';
// 強制模式下「選用時強制系統管理員」固定包含、不能改（§8.7，後端存檔時也不看）；看的是已存的生效模式
const effectiveOf = (code: string) => policies.data.value?.find((x) => x.code === code)?.effective;
const fixedAdmins = (p: SystemPolicy) => p.code === TWO_FACTOR_REQUIRE_ADMINS && adminsFixed(effectiveOf(TWO_FACTOR_MODE));
// 只收群組的收件人政策（auth.twoFactorGroups）：選項只列群組
const optionsFor = (p: SystemPolicy) => (p.groupsOnly ? recipientOptions.value.filter((o) => o.value.startsWith('group:')) : recipientOptions.value);

/** 草稿＝沒設時看到預設值；存檔失敗時保留，讓使用者改。 */
const drafts = reactive<Record<string, PolicyValue>>({});
/** 按過「恢復預設值」、還沒儲存：儲存時送 null 清掉設定。 */
const resets = reactive<Record<string, boolean>>({});
const errors = reactive<Record<string, string>>({});
const invalid = reactive<Record<string, boolean>>({});
/** 換掉編輯器（丟掉打到一半的文字）用的序號。 */
const editorSeq = reactive<Record<string, number>>({});
const groups = computed(() => groupByCategory(policies.data.value ?? []));
watch(() => policies.data.value, (list) => {
  for (const p of list ?? []) if (!(p.code in drafts)) drafts[p.code] = p.value ?? p.factory;
}, { immediate: true });

const nameKey = (code: string) => `policies.items.${code}.name`;
const locked = (p: SystemPolicy) => readonlyRow(p) || fixedAdmins(p);
/** 有還沒儲存的改動（含清空到不能送出的欄位）：切分類前要確認。 */
const changed = (p: SystemPolicy) => !locked(p) && (!!resets[p.code] || !!invalid[p.code] || !samePolicyValue(drafts[p.code], p.effective));
/** 這次儲存要送出的項目。 */
const dirty = (p: SystemPolicy) => changed(p) && !invalid[p.code];

function setDraft(p: SystemPolicy, value: PolicyValue) {
  if (!samePolicyValue(drafts[p.code], value)) resets[p.code] = false;
  drafts[p.code] = value;
}
function restore(p: SystemPolicy, value: PolicyValue) {
  drafts[p.code] = value;
  invalid[p.code] = false;
  editorSeq[p.code] = (editorSeq[p.code] ?? 0) + 1;
}
/** 只改草稿，按分類的儲存才生效。 */
function reset(p: SystemPolicy) {
  restore(p, p.factory);
  resets[p.code] = true;
}

// ---- 分類分頁：目前分類記在網址，重新整理不跳回第一類 ----
const $q = useQuasar();
const toast = useSessionToast();
const route = useRoute();
const router = useRouter();
const vertical = computed(() => $q.screen.gt.sm);
const group = computed(() => groups.value.find((g) => g.category === route.query.category) ?? groups.value[0]);
const saving = ref(false);

const asking = useOpenedDialog();
// 收掉確認框等於按取消：後面的項目不會送出
useDialogScope({ denied: () => policies.losses.value }, asking.hide);
function ask(message: string, ok: string): Promise<boolean> {
  return new Promise((resolve) => {
    asking.track(Dialog.create({ message, cancel: true, persistent: true, ok: { label: ok } }))
      .onOk(() => resolve(true))
      .onCancel(() => resolve(false));
  });
}

async function selectCategory(category: string) {
  const current = group.value;
  if (saving.value || !current || category === current.category) return;
  if (current.items.some(changed)) {
    if (!(await ask(t('policies.discardConfirm'), t('policies.discard')))) return;
    for (const p of current.items) {
      restore(p, p.value ?? p.factory);
      resets[p.code] = false;
    }
  }
  for (const p of current.items) errors[p.code] = '';
  await router.replace({ query: { ...route.query, category } });
}

// ---- 儲存：一個分類照順序逐項呼叫單項 API ----
const TIME_ZONE = 'locale.timeZone';

/** 存檔後自己要立刻綁定雙因素（§8.7）、或改營運時區（設計 §3.5）：送出那一項之前先確認。 */
function confirmItem(p: SystemPolicy, value: PolicyValue | null): Promise<boolean> {
  const m = me.data.value;
  const effective = Object.fromEntries((policies.data.value ?? []).map((x) => [x.code, x.effective]));
  if (m && operatorMustEnrollAfterSave(p.code, value, p.factory, effective, m)) return ask(t('policies.twoFactorSelfWarning'), t('policies.confirm'));
  if (p.code === TIME_ZONE) return ask(t('policies.timeZoneWarning'), t('policies.confirm'));
  return Promise.resolve(true);
}

/** 成功後本頁立即換用新偏移，其他分頁由 useBusinessTimeWatch 要求重新整理。回傳是否成功，失敗訊息寫在那一列。 */
async function send(p: SystemPolicy, value: PolicyValue | null): Promise<boolean> {
  errors[p.code] = '';
  try {
    const r = await save.mutateAsync({ code: p.code, value });
    resets[p.code] = false;
    restore(p, r.value ?? r.factory);
    if (p.code === TIME_ZONE) setBusinessOffset(String(r.effective));
    return true;
  } catch (e) {
    const err = e as { errors?: Record<string, string[]>; message?: string };
    errors[p.code] = err.errors?.value?.[0] ?? err.message ?? t('policies.saveFailed');
    return false;
  }
}

async function saveCategory(items: SystemPolicy[]) {
  if (saving.value) return;
  saving.value = true;
  let saved = 0;
  let failed = 0;
  // 送出清單與值先定下來：前面幾項存檔後清單會重抓
  const queue = items.filter(dirty).map((p) => ({ p, value: resets[p.code] ? null : drafts[p.code]! }));
  // 送出途中權限被收回：剩下的不再送，說出哪些已經存了
  const lost = policies.losses.value;
  const stopped = () => policies.losses.value > lost;
  const done = new Set<string>();
  try {
    for (const { p, value } of queue) {
      if (stopped() || !(await confirmItem(p, value)) || stopped()) break;
      if (await send(p, value)) {
        saved++;
        done.add(p.code);
      } else failed++;
    }
  } finally {
    saving.value = false;
  }
  if (stopped() && done.size < queue.length) {
    const list = (yes: boolean) => joinList(queue.filter(({ p }) => done.has(p.code) === yes).map(({ p }) => t(nameKey(p.code)))) || t('policies.none');
    notifyKept({ type: 'warning', message: t('policies.stopped', { saved: list(true), rest: list(false) }) });
    return;
  }
  if (failed) toast({ type: 'warning', message: t('policies.savedPartial', { n: saved, m: failed }) });
  else if (saved) toast({ type: 'positive', message: t('policies.savedCount', { n: saved }) });
}
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="(me.data.value && !me.data.value.isSystemAdmin) || policies.forbidden.value" />
    <template v-else-if="policies.data.value">
      <div class="text-h6 q-mb-xs">{{ t('policies.title') }}</div>
      <div class="text-muted q-mb-md">{{ t('policies.hint') }}</div>
      <div v-if="group" :class="vertical ? 'row no-wrap items-start q-col-gutter-md' : 'column no-wrap q-gutter-y-md'">
        <div :class="{ 'col-auto': vertical }">
          <q-tabs
            :model-value="group.category" :vertical="vertical" :align="vertical ? undefined : 'left'" outside-arrows mobile-arrows no-caps
            :aria-label="t('policies.categoriesAria')" data-testid="policy-categories" @update:model-value="selectCategory"
          >
            <q-tab v-for="g in groups" :key="g.category" :name="g.category" :label="t(`policies.categories.${g.category}`)" :data-testid="`policy-category-${g.category}`" />
          </q-tabs>
        </div>
        <section :class="{ col: vertical }" style="min-width: 0">
          <div class="text-subtitle1 text-weight-medium q-mb-sm">{{ t(`policies.categories.${group.category}`) }}</div>
          <q-card v-for="p in group.items" :key="p.code" flat bordered class="q-mb-md" :data-testid="`policy-row-${p.code}`">
            <q-card-section class="row q-col-gutter-md">
              <div class="col-12 col-md-6">
                <div class="text-weight-medium">
                  {{ t(nameKey(p.code)) }}
                  <q-badge v-if="p.scope === 'module'" outline color="primary" class="q-ml-sm">{{ t('policies.moduleOverridable') }}</q-badge>
                </div>
                <div class="text-muted text-caption">{{ policyHelpText(p, t) }}</div>
                <div class="text-caption q-mt-sm" style="overflow-wrap: anywhere">
                  {{ t('policies.current') }}：{{ policyValueText(p, p.effective, t, locale, names) }}／{{ t('policies.factory') }}：{{ policyValueText(p, p.factory, t, locale, names) }}<template v-if="policyRangeText(p, t)">／{{ t('policies.range') }}：{{ policyRangeText(p, t) }}</template>
                </div>
              </div>
              <div class="col-12 col-md-6">
                <PolicyValueEditor
                  :key="editorSeq[p.code] ?? 0" :model-value="drafts[p.code]!" :meta="p" :label="t(nameKey(p.code))" hide-label
                  :recipient-options="optionsFor(p)" :recipients-ready="recipientsReady" :disable="saving || locked(p)"
                  @update:model-value="(v: PolicyValue) => setDraft(p, v)" @update:valid="(v: boolean) => (invalid[p.code] = !v)"
                />
                <div v-if="errors[p.code]" class="text-negative text-caption q-mt-xs" :data-testid="`policy-error-${p.code}`">{{ errors[p.code] }}</div>
                <div v-if="readonlyRow(p)" class="text-muted text-caption q-mt-xs" :data-testid="`policy-readonly-${p.code}`">{{ t('policies.demoAuthReadonly') }}</div>
                <div v-else-if="fixedAdmins(p)" class="text-muted text-caption q-mt-xs" :data-testid="`policy-fixed-${p.code}`">{{ t('policies.twoFactorAdminsFixed') }}</div>
                <div v-else-if="p.value != null && !resets[p.code]" class="q-mt-xs">
                  <q-btn flat no-caps dense :label="t('policies.reset')" :disable="saving" :data-testid="`policy-reset-${p.code}`" @click="reset(p)" />
                </div>
              </div>
            </q-card-section>
          </q-card>
          <div v-if="!group.items.every(readonlyRow)" class="row justify-end">
            <q-btn
              color="primary" unelevated no-caps class="q-px-lg" :label="t('policies.save')" :loading="saving" :disable="saving || !group.items.some(dirty)"
              :data-testid="`policy-save-${group.category}`" @click="saveCategory(group.items)"
            />
          </div>
        </section>
      </div>
    </template>
    <div v-else-if="policies.isError.value" class="text-negative" data-testid="policies-load-error">{{ t('policies.loadFailed') }}</div>
  </q-page>
</template>
