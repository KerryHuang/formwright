<script setup lang="ts">
import { computed, reactive, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useQuasar } from 'quasar';
import { useModules } from 'src/application/dynamic/queries/modules-queries';
import { useGroups } from 'src/application/dynamic/queries/permissions-queries';
import { useSavePeriodLock } from 'src/application/dynamic/queries/period-lock-queries';
import { useNotifyError } from 'src/components/framework/useNotifyError';
import DeniedField from 'src/components/framework/DeniedField.vue';
import { useLockedWhenDenied } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { isExactCount, type PeriodLockDefinition, type PeriodLockGroup, type PeriodLockMemberInput, type PeriodLockPreview } from 'src/domain/dynamic/period-lock-types';
import type { I18nText, ModuleDetail, WorkflowResponse } from 'src/domain/dynamic/types';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useSessionToast } from 'src/stores/session-notices';

// 定義編輯（系統管理員，s3b §12.2）：名稱、成員（模組、依據欄位、未完成狀態）、可鎖定與可解鎖的群組、「有未完成記錄時仍可鎖定」。
// 成員只列非明細模組；依據欄位只列該模組自己的日期或日期時間欄位（不收公式、帶出）；存檔前顯示受影響筆數。
// 390 寬全螢幕，成員表改成每個成員一張小卡。
const props = defineProps<{ group: PeriodLockGroup | null }>();
const emit = defineEmits<{ close: [] }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const toast = useSessionToast();
const notifyError = useNotifyError();
const save = useSavePeriodLock();
const groups = useGroups();
const identity = useIdentityStore();
const modules = useModules();
// 群組或模組名單在這次開框期間被拒過：選項與已選的名稱都不能再看；定義是整份送出，所以也不能存，重開才恢復
const groupsLocked = useLockedWhenDenied(() => true, groups);
const modulesLocked = useLockedWhenDenied(() => true, modules);
const optionsDenied = computed(() => groupsLocked.value || modulesLocked.value);

const original: I18nText | undefined = props.group ? { ...props.group.name } : undefined;
const form = reactive<PeriodLockDefinition>({
  code: props.group?.code ?? '',
  name: props.group ? { ...props.group.name } : {},
  members: props.group?.members.map((m) => ({ module: m.module, dateField: m.dateField, openStates: [...m.openStates] })) ?? [],
  lockGroups: [...(props.group?.lockGroups ?? [])],
  unlockGroups: [...(props.group?.unlockGroups ?? [])],
  allowOpenRecords: props.group?.allowOpenRecords ?? false,
});
const errors = ref<Record<string, string[]>>({});
const impact = ref<PeriodLockPreview | null>(null);

// 模組明細（欄位）與狀態流程（未完成狀態的選項）依需要載入；沒有狀態流程的模組不能選未完成狀態
const details = reactive<Record<string, ModuleDetail | undefined>>({});
const workflows = reactive<Record<string, WorkflowResponse | null>>({});
async function loadDetail(key: string) {
  if (!key || details[key]) return;
  try {
    details[key] = await dynamicApi.getModule(key);
  } catch (e) {
    notifyError(e);
    return;
  }
  workflows[key] = await dynamicApi.getWorkflow(key).catch(() => null);
}
watch(() => form.members.map((m) => m.module), (keys) => { for (const k of keys) void loadDetail(k); }, { immediate: true });

const moduleOptions = computed(() => (modules.data.value ?? [])
  .filter((m) => !m.detailOf && m.status === 'Active')
  .map((m) => ({ label: resolveI18n(m.name, locale.value), value: m.key })));
const groupOptions = computed(() => (groups.data.value ?? []).map((g) => ({ label: resolveI18n(g.name, locale.value), value: g.id })));

const dateFields = (m: PeriodLockMemberInput) => (details[m.module]?.blocks ?? []).flatMap((b) => b.fields)
  .filter((f) => (f.type === 'date' || f.type === 'datetime') && f.status === 'Active' && !f.config.fill && !f.config.lookup
    && !(f.config as unknown as Record<string, unknown>).derivedFrom)
  .map((f) => ({ label: resolveI18n(f.label, locale.value), value: f.key }));
function stateOptions(m: PeriodLockMemberInput) {
  const d = details[m.module];
  const statusId = workflows[m.module]?.statusFieldId;
  const status = d?.blocks.flatMap((b) => b.fields).find((f) => f.id === statusId);
  return (status?.options ?? []).map((o) => ({ label: resolveI18n(o.label, locale.value), value: o.id }));
}

function addMember() {
  form.members.push({ module: '', dateField: '', openStates: [] });
}
function onModule(i: number, key: string) {
  form.members[i] = { module: key, dateField: '', openStates: [] };
  void loadDetail(key);
}

const body = (): PeriodLockDefinition => ({ ...form, code: props.group ? undefined : form.code, rowVersion: props.group?.rowVersion });

// 受影響筆數：定義變了就重算（只算目前已鎖定的組）
let seq = 0;
watch(() => JSON.stringify(form), async () => {
  impact.value = null;
  if (!props.group?.lockedThrough || form.members.some((m) => !m.module || !m.dateField)) return;
  const mine = ++seq;
  try {
    const p = await dynamicApi.previewPeriodLockDefinition(body(), props.group.code);
    if (mine === seq) impact.value = p;
  } catch {
    // 預覽失敗不擋編輯；存檔時伺服器照樣驗證
  }
}, { immediate: true });

const fieldError = (key: string) => errors.value[key]?.join(' ');

async function submit() {
  errors.value = {};
  try {
    await save.mutateAsync({ code: props.group?.code, body: body() });
    toast({ type: 'positive', message: t('periodLocks.saved') });
    emit('close');
  } catch (e) {
    const err = e as { errors?: Record<string, string[]> };
    if (err.errors) errors.value = err.errors;
    notifyError(e);
  }
}
</script>

<template>
  <q-dialog :model-value="true" persistent :maximized="$q.screen.lt.sm" @update:model-value="emit('close')">
    <q-card :style="$q.screen.lt.sm ? undefined : 'width: 760px; max-width: 95vw'" data-testid="period-lock-definition-dialog">
      <q-card-section class="text-h6 wrap-anywhere">
        {{ group ? t('periodLocks.defTitleEdit', { name: resolveI18n(group.name, locale) }) : t('periodLocks.defTitleNew') }}
      </q-card-section>
      <q-card-section class="column q-gutter-y-md">
        <q-input
          v-if="!group" v-model="form.code" outlined dense :label="`${t('periodLocks.code')} *`" :hint="identity.nameLimits ? t('periodLocks.codeHint', { max: identity.nameLimits.periodLockCode }) : undefined"
          :error="!!fieldError('code')" :error-message="fieldError('code')" data-testid="period-lock-code"
        />
        <I18nTextInput v-model="form.name" :original="original" :label="t('periodLocks.name')" :error="fieldError('name')" />

        <div v-if="optionsDenied" class="text-negative" data-testid="period-lock-options-denied">{{ t('dynamic.loadFailed') }}</div>
        <div class="text-subtitle2">{{ t('periodLocks.members') }}</div>
        <div v-if="fieldError('members')" class="text-negative text-caption">{{ fieldError('members') }}</div>
        <q-card v-for="(m, i) in form.members" :key="i" flat bordered :data-testid="`period-lock-member-${i}`">
          <q-card-section class="row q-col-gutter-sm items-start">
            <div class="col-12 col-sm-4">
              <DeniedField v-if="modulesLocked" reopen :label="t('periodLocks.module')" />
              <q-select
                v-else :model-value="m.module" :options="moduleOptions" emit-value map-options outlined dense :label="t('periodLocks.module')"
                :error="!!fieldError(`members[${i}].module`)" :error-message="fieldError(`members[${i}].module`)" @update:model-value="(v: string) => onModule(i, v)"
              />
            </div>
            <div v-if="!modulesLocked" class="col-12 col-sm-4">
              <q-select
                v-model="m.dateField" :options="dateFields(m)" emit-value map-options outlined dense :label="t('periodLocks.dateField')" :disable="!m.module"
                :hint="m.module && details[m.module] && !dateFields(m).length ? t('periodLocks.noDateField') : undefined"
                :error="!!fieldError(`members[${i}].dateField`)" :error-message="fieldError(`members[${i}].dateField`)"
              />
            </div>
            <div v-if="!modulesLocked" class="col-12 col-sm-4">
              <q-select
                v-model="m.openStates" :options="stateOptions(m)" emit-value map-options multiple use-chips outlined dense
                :label="t('periodLocks.openStates')" :disable="!stateOptions(m).length"
              />
            </div>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn flat dense no-caps color="negative" icon="delete" :label="t('periodLocks.removeMember')" @click="form.members.splice(i, 1)" />
          </q-card-actions>
        </q-card>
        <div>
          <q-btn outline no-caps color="primary" icon="add" :disable="modulesLocked" :label="t('periodLocks.addMember')" data-testid="period-lock-add-member" @click="addMember" />
        </div>
        <div class="text-caption text-muted">{{ t('periodLocks.requiredHint') }}</div>

        <DeniedField v-if="groupsLocked" reopen :label="t('periodLocks.lockGroups')" data-testid="period-lock-lock-groups" />
        <q-select
          v-else v-model="form.lockGroups" :options="groupOptions" emit-value map-options multiple use-chips outlined dense :label="t('periodLocks.lockGroups')"
          data-testid="period-lock-lock-groups"
        />
        <DeniedField v-if="groupsLocked" reopen :label="t('periodLocks.unlockGroups')" data-testid="period-lock-unlock-groups" />
        <q-select
          v-else v-model="form.unlockGroups" :options="groupOptions" emit-value map-options multiple use-chips outlined dense :label="t('periodLocks.unlockGroups')"
          data-testid="period-lock-unlock-groups"
        />
        <q-toggle v-model="form.allowOpenRecords" :label="t('periodLocks.allowOpen')" data-testid="period-lock-allow-open" />
        <div v-if="impact" class="text-warning" data-testid="period-lock-impact">
          {{ impact.openTotal != null && impact.members.every(isExactCount)
            ? t('periodLocks.impact', { records: impact.members.reduce((s, r) => s + (r.records ?? 0), 0), open: impact.openTotal })
            : t('periodLocks.impactUncounted') }}
        </div>
      </q-card-section>
      <q-card-actions align="right">
        <q-btn flat no-caps :label="t('dynamic.cancel')" @click="emit('close')" />
        <q-btn color="primary" no-caps :label="t('periodLocks.save')" :disable="optionsDenied" :loading="save.isPending.value" data-testid="period-lock-save" @click="submit" />
      </q-card-actions>
    </q-card>
  </q-dialog>
</template>

<style scoped>
.wrap-anywhere {
  overflow-wrap: anywhere;
}
</style>
