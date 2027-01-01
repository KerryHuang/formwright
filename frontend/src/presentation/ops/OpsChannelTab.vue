<script setup lang="ts">
import { useNotifyError } from 'src/components/framework/useNotifyError';
import { useQuasar, type QSelect } from 'quasar';
import { computed, nextTick, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSaveSmtpChannel, useSmtpChannel, useTestSmtpChannel } from 'src/application/dynamic/queries/ops-queries';
import { formatTime, mailTestError } from 'src/domain/ops/ops-format';
import { enabledLocales, nativeName } from 'src/i18n/locale-settings';
import { joinList } from 'src/i18n/translate';
import { useServerDraft } from './use-server-draft';
import type { SmtpChannel } from 'src/domain/ops/ops-types';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import type { ApiError } from 'src/services/api/http';

// 告警通道分頁（維運設計 §17.3 第 4 項；使用者裁決 2026-11-19 帳號信與告警信共用 SMTP 連線）：
// 只有通道自己的欄位（啟用、收件信箱、信件語系）＋寄測試信＋最近狀態；連線在「寄信設定」頁。Demo 站整頁唯讀。
/** `paused`：資料庫中斷，整個分頁被藏起來。 */
const props = defineProps<{ paused?: boolean }>();
const { t, te } = useI18n();
const $q = useQuasar();
const notifyError = useNotifyError();
const channel = useSmtpChannel();
const c = computed(() => channel.data.value);
const readonly = computed(() => !c.value?.editable);

const forbidden = channel.forbidden;

type ChannelSettings = { enabled: boolean; toAddresses: string[]; mailLocale: string | null };
const settingsOf = (v: SmtpChannel): ChannelSettings => ({ enabled: v.enabled, toAddresses: [...v.toAddresses], mailLocale: v.mailLocale.isFactory ? null : v.mailLocale.value });
const { draft, conflict, saving, load, save: saveDraft } = useServerDraft({
  queryKey: ['ops-channel'],
  pick: settingsOf,
  version: (v) => v.version,
  current: () => c.value && settingsOf(c.value),
  blank: { enabled: false, toAddresses: [], mailLocale: null },
  // 收件人只差順序不算改過
  compareAs: (v) => ({ ...v, toAddresses: [...v.toAddresses].sort() }),
});

// 收件人打到一半、還沒按 Enter 的字不在草稿裡；分頁被藏起來時欄位失焦，QSelect 會把它清掉，恢復後放回去
const toSelect = ref<QSelect>();
let typing = '';
watch(() => props.paused, async (paused) => {
  if (paused) typing = (toSelect.value?.$el as HTMLElement | undefined)?.querySelector('input')?.value ?? '';
  else if (typing) {
    await nextTick();
    toSelect.value?.updateInputValue(typing, true);
  }
});

// 只列啟用語系；已存的語言之後被停用時仍列出並標「已停用」，只能維持、不能新選（照常寄）
const savedLocale = computed(() => (c.value && !c.value.mailLocale.isFactory ? c.value.mailLocale.value : null));
const localeOptions = computed(() => {
  const opts: { value: string | null; label: string; disable?: boolean }[] = [
    { value: null, label: t('ops.channel.localeFactory', { name: nativeName(c.value?.mailLocale.factory ?? '') }) },
    ...enabledLocales().map((code) => ({ value: code as string, label: nativeName(code) })),
  ];
  const saved = savedLocale.value;
  if (saved && !opts.some((o) => o.value === saved)) opts.push({ value: saved, label: `${nativeName(saved)}（${t('ops.channel.localeDisabled')}）`, disable: true });
  return opts;
});

const errors = ref<Record<string, string[]>>({});
const err = (k: string) => (errors.value[k] ?? []).join('；');
const save = useSaveSmtpChannel();
async function submit() {
  errors.value = {};
  try {
    // 信件語言沒改就不送（省略＝不變）：已存的語言即使已停用也不會被後端擋
    const done = await saveDraft(({ mailLocale, ...sent }, now, version) => save.mutateAsync({ version, ...sent, ...(mailLocale !== now.mailLocale && { mailLocale }) }));
    if (done) $q.notify({ type: 'positive', message: t('ops.saved') });
  } catch (e) {
    const x = e as ApiError;
    errors.value = x.errors ?? {};
    if (!x.errors) notifyError(x, t('ops.saveFailed'));
  }
}
function useLatest() {
  errors.value = {};
  load();
}

const test = useTestSmtpChannel();
function sendTest() {
  test.mutate(undefined, {
    onSuccess: (r) => $q.notify({ type: 'positive', message: t('ops.mail.testSent', { to: joinList(r.sentTo) }) }),
    onError: (e) => $q.notify({ type: 'negative', message: mailTestError(e as unknown as ApiError, t, te) }),
  });
}

</script>

<template>
  <!-- 權限被收回：手上的舊資料也不能再看、再改；其他錯誤照列舊資料，填到一半的留著 -->
  <ForbiddenNotice v-if="forbidden" />
  <div v-else-if="channel.isError.value && !c" class="text-negative">{{ t('ops.loadFailed') }}</div>
  <div v-else-if="!c" class="text-muted">{{ t('designer.loading') }}</div>
  <div v-else class="column no-wrap q-gutter-y-md channel-tab">
    <q-banner v-if="readonly" dense class="bg-info-soft" data-testid="channel-readonly">{{ t('ops.channel.demoReadonly') }}</q-banner>
    <q-banner v-if="!c.mailConfigured" dense class="bg-info-soft" data-testid="channel-mail-missing">
      {{ t('ops.channel.mailMissing') }}
      <template #action>
        <q-btn flat dense no-caps color="primary" to="/system/mail" :label="t('ops.channel.toMail')" data-testid="channel-to-mail" />
      </template>
    </q-banner>
    <div v-else-if="!c.enabled" class="text-muted" data-testid="channel-off">{{ t('ops.channel.off') }}</div>

    <q-banner v-if="conflict" dense rounded class="bg-warning-soft" role="alert" data-testid="channel-conflict">
      {{ t('ops.draftConflict') }}
      <template #action>
        <q-btn flat dense no-caps color="primary" :label="t('ops.mail.useLatest')" :disable="saving" data-testid="channel-use-latest" @click="useLatest" />
      </template>
    </q-banner>

    <q-toggle v-model="draft.enabled" :label="t('ops.channel.enabled')" :disable="readonly" data-testid="channel-enabled" />
    <q-select
      ref="toSelect" v-model="draft.toAddresses" multiple use-chips use-input new-value-mode="add-unique" hide-dropdown-icon dense outlined
      :label="t('ops.channel.toAddresses')" :hint="t('ops.channel.toAddressesHint')" :readonly="readonly" :error="!!err('toAddresses')"
      :error-message="err('toAddresses')" data-testid="channel-to"
    />
    <q-select
      v-model="draft.mailLocale" :options="localeOptions" emit-value map-options dense outlined :label="t('ops.channel.mailLocale')"
      :readonly="readonly" :error="!!err('mailLocale')" :error-message="err('mailLocale')" data-testid="channel-locale"
    />
    <div class="row q-gutter-sm">
      <q-btn color="primary" no-caps :label="t('ops.save')" :disable="readonly" :loading="saving" data-testid="channel-save" @click="submit" />
      <q-btn
        outline color="primary" no-caps :label="t('ops.mail.sendTest')" :disable="readonly || !c.mailConfigured" :loading="test.isPending.value"
        data-testid="channel-test" @click="sendTest"
      />
    </div>
    <div class="text-caption text-muted">{{ t('ops.channel.testHint') }}</div>

    <q-list dense bordered separator data-testid="channel-status">
      <q-item>
        <q-item-section>
          <q-item-label caption>{{ t('ops.channel.lastSuccess') }}</q-item-label>
          <q-item-label>{{ formatTime(c.lastSuccessUtc) }}</q-item-label>
        </q-item-section>
      </q-item>
      <q-item>
        <q-item-section>
          <q-item-label caption>{{ t('ops.channel.lastFailure') }}</q-item-label>
          <q-item-label style="overflow-wrap: anywhere">
            {{ formatTime(c.lastFailureUtc) }}<template v-if="c.lastError">（{{ c.lastError }}）</template>
          </q-item-label>
        </q-item-section>
      </q-item>
      <q-item>
        <q-item-section>
          <q-item-label caption>{{ t('ops.channel.consecutiveFailures') }}</q-item-label>
          <q-item-label>{{ c.consecutiveFailures }}</q-item-label>
        </q-item-section>
      </q-item>
    </q-list>
  </div>
</template>

<style scoped>
.channel-tab { max-width: 720px; }
</style>
