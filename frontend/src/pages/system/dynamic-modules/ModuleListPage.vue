<script setup lang="ts">
import { useFileTooBig } from 'src/components/framework/useFileTooBig';
import { Notify, useQuasar, type QTableColumn } from 'quasar';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRouter } from 'vue-router';
import { useDesignerMutation, useModules } from 'src/application/dynamic/queries/modules-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useEntities } from 'src/application/dynamic/queries/relation-queries';
import { useImportTemplate } from 'src/application/dynamic/queries/templates-queries';
import { compactI18n, resolveI18n } from 'src/domain/dynamic/i18n-text';
import { appNameHints } from 'src/domain/dynamic/menu-nav';
import { duplicateModuleName } from 'src/domain/dynamic/module-name';
import type { I18nText } from 'src/domain/dynamic/types';
import { errorFor, notifyApiError } from 'src/presentation/dynamic/designer/api-error';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';
import TemplateDialog from 'src/presentation/dynamic/designer/TemplateDialog.vue';
import IconSelect, { MODULE_ICONS } from 'src/presentation/dynamic/designer/IconSelect.vue';
import ShowCodesToggle from 'src/presentation/dynamic/designer/ShowCodesToggle.vue';
import { dynamicApi, type ModuleSummary } from 'src/services/api/dynamic-api';
import RowActionMenu from 'src/components/framework/RowActionMenu.vue';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope, useSentFrom } from 'src/components/framework/useDialogScope';
import { useSessionToast } from 'src/stores/session-notices';
import SelectNoOption from 'src/components/framework/SelectNoOption.vue';
import { useSelectFilter } from 'src/components/framework/useSelectFilter';
import type { ApiError } from 'src/services/api/http';
import { MODULE_KEY_RE } from 'src/domain/dynamic/module-key';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { useIdentityStore } from 'src/stores/use-identity-store';

const { t, locale } = useI18n();
const identity = useIdentityStore();
const codes = useDesignerCodesStore();
const $q = useQuasar();
const toast = useSessionToast();
const router = useRouter();
const modules = useModules();
const forbidden = modules.forbidden;

const columns = computed(() => ([
  { name: 'key', label: t('designer.key'), align: 'left', field: 'key', classes: 'code' },
  { name: 'name', label: t('designer.name'), align: 'left', field: (m) => resolveI18n(m.name, locale.value) },
  { name: 'programCode', label: t('designer.programCode'), align: 'left', field: 'programCode', classes: 'code' },
  { name: 'status', label: t('designer.status'), align: 'left', field: (m) => t(`designer.moduleStatus.${m.status}`) },
  { name: 'version', label: t('designer.version'), align: 'right', field: 'version' },
  { name: 'actions', label: '', align: 'right', field: 'key' },
] satisfies QTableColumn<ModuleSummary>[]).filter((c) => codes.show || (c.name !== 'key' && c.name !== 'programCode')));

/** 同名模組在名稱旁加積木包名稱，規則與側欄相同（顯示代碼關著時才分得出來） */
const appHints = computed(() => appNameHints(modules.data.value ?? [], locale.value));

/** 點整列進設計器：hover、手指與第一欄連結色 */
const rowClass = () => 'row-clickable';
const openModule = (m: ModuleSummary) => router.push(`/system/dynamic-modules/${m.key}`);

const headerName = (key: string) => {
  const h = modules.data.value?.find((m) => m.key === key);
  return h ? resolveI18n(h.name, locale.value) : key;
};

const notifyFail = (e: unknown, shown: string[] = []) =>
  notifyApiError((o) => $q.notify(o), e as ApiError, shown, t('designer.saveFailed'));
const activate = useDesignerMutation((key: string) => dynamicApi.activateModule(key), (key) => key, ['menu']);
const deactivate = useDesignerMutation((key: string) => dynamicApi.deactivateModule(key), (key) => key, ['menu']);
const toggle = (m: ModuleSummary, on: boolean) =>
  (on ? activate : deactivate).mutate(m.key, {
    onSuccess: () => $q.notify({ type: 'positive', message: t(on ? 'designer.activated' : 'designer.deactivated') }),
    onError: (e) => notifyFail(e),
  });

const me = useMe();
const canAdd = computed(() => !!me.data.value?.designer.add);
// 從範本建立會重播修改指令（區塊、欄位、規則），只有新增權限一定 403
const canInstantiate = computed(() => canAdd.value && !!me.data.value?.designer.edit);
const templateDialog = ref(false);
const fileInput = ref<HTMLInputElement | null>(null);
const importErrors = ref<string[]>([]);
const importTemplate = useImportTemplate();
const fileTooBig = useFileTooBig();
async function onFile(ev: Event) {
  const input = ev.target as HTMLInputElement;
  const file = input.files?.[0];
  if (!file) return;
  const tooBig = fileTooBig(file, identity.nameLimits?.templateBytes);
  if (tooBig) {
    input.value = '';
    Notify.create({ type: 'negative', message: tooBig });
    return;
  }
  const here = dialogs.mark();
  const text = await file.text();
  input.value = '';
  if (!here()) return;
  importTemplate.mutate(text, {
    onSuccess: (tpl) => Notify.create({ type: 'positive', message: t('designer.template.importDone', { name: resolveI18n(tpl.name, locale.value) }) }),
    onError: (e) => {
      const err = e as unknown as ApiError;
      if (err.errors?.template?.length && here()) importErrors.value = err.errors.template;
      else notifyFail(e);
    },
  });
}

const dialog = ref(false);
const emptyForm = () => ({ key: '', name: {} as I18nText, icon: MODULE_ICONS[0]!, section: {} as I18nText, kind: 'standalone' as 'standalone' | 'extension', hostEntityKey: null as string | null });
const form = ref(emptyForm());
const entities = useEntities();
const kindOptions = computed(() => (['standalone', 'extension'] as const).map((v) => ({ value: v, label: t(`designer.extension.${v}`) })));
const entityOptions = computed(() => (entities.data.value ?? []).map((e) => ({ value: e.key, label: resolveI18n(e.name, locale.value) })));
const hostSel = useSelectFilter(entityOptions);
const hostError = ref(false);
const error = ref<ApiError | null>(null);
const nameInput = ref<{ validate(): Promise<boolean> } | null>(null);
const create = useDesignerMutation(
  () => dynamicApi.createModule({
    key: form.value.key, name: form.value.name, icon: form.value.icon, section: compactI18n(form.value.section), kind: form.value.kind,
    ...(form.value.kind === 'extension' ? { hostEntityKey: form.value.hostEntityKey! } : {}),
  }),
  () => form.value.key,
);

function warnDuplicateName(name: string) {
  $q.notify({
    type: 'warning', message: t('designer.duplicateName', { name }), timeout: 10000, multiLine: true,
    attrs: { 'data-testid': 'module-name-duplicate-hint' },
  });
}

function openDialog() {
  form.value = emptyForm();
  error.value = null;
  hostError.value = false;
  dialog.value = true;
}
const sentCreate = useSentFrom(() => dialog.value);
async function submit() {
  const here = sentCreate();
  if (!(await nameInput.value?.validate()) || !here()) return;
  error.value = null;
  hostError.value = form.value.kind === 'extension' && !form.value.hostEntityKey;
  if (hostError.value) return;
  // 撞名只提醒、不擋存檔：用送出前的模組清單比對（建立成功後清單會重抓，新模組自己也在裡面）
  const { key } = form.value;
  const duplicate = duplicateModuleName(modules.data.value ?? [], form.value.name, locale.value);
  create.mutate(undefined, {
    onSuccess: () => {
      // 框已經關掉：人在做別的事，只說做完了，不帶去新模組
      if (!here()) { toast({ type: 'positive', message: t('common.lateDone') }); return; }
      dialog.value = false;
      if (duplicate) warnDuplicateName(duplicate);
      router.push(`/system/dynamic-modules/${key}`);
    },
    onError: (e) => {
      if (here()) error.value = e as unknown as ApiError;
      notifyFail(e, here() ? ['Key', 'Name', 'HostEntityKey', 'Section'] : []);
    },
  });
}

const dialogs = useDialogScope({ denied: () => forbidden.value }, () => {
  templateDialog.value = false;
  importErrors.value = [];
  dialog.value = false;
  form.value = emptyForm();
  error.value = null;
  hostError.value = false;
});
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else class="row items-center q-gutter-y-sm q-mb-md">
      <div class="text-h6">{{ t('designer.modules') }}</div>
      <q-space />
      <ShowCodesToggle class="q-mr-md" />
      <template v-if="canAdd">
        <q-btn outline color="primary" icon="upload_file" class="q-mr-sm" :label="t('designer.template.import')" data-testid="import-template" @click="fileInput?.click()" />
        <q-btn v-if="canInstantiate" outline color="primary" icon="library_add" class="q-mr-sm" :label="t('designer.template.fromTemplate')" data-testid="from-template" @click="templateDialog = true" />
        <input ref="fileInput" type="file" accept=".json,application/json" hidden data-testid="import-template-input" @change="onFile">
      </template>
      <q-btn color="primary" icon="add" :label="t('designer.newModule')" data-testid="new-module" @click="openDialog" />
    </div>
    <q-table
      v-if="!forbidden" flat bordered row-key="id" :rows="modules.data.value ?? []" :columns="columns" :loading="modules.isFetching.value"
      :rows-per-page-options="[0]" hide-pagination :no-data-label="t('designer.noModules')" :table-row-class-fn="rowClass" :grid="$q.screen.lt.sm"
      @row-click="(_e, row) => openModule(row)"
    >
      <template #body-cell-name="{ row, value }">
        <q-td>
          {{ value }}
          <span v-if="appHints.get(row.key)" class="text-caption text-muted q-ml-sm" :data-testid="`app-name-${row.key}`">{{ appHints.get(row.key) }}</span>
          <q-badge v-if="row.detailOf" outline color="primary" class="q-ml-sm" :data-testid="`detail-of-${row.key}`">
            {{ t('designer.detailOf', { header: headerName(row.detailOf) }) }}
          </q-badge>
        </q-td>
      </template>
      <template #body-cell-actions="{ row }">
        <q-td class="text-right" @click.stop>
          <q-btn flat dense color="primary" :label="t('designer.activate')" :disable="row.status === 'Active'" @click="toggle(row, true)" />
          <q-btn flat dense color="negative" :label="t('designer.deactivate')" :disable="row.status !== 'Active'" @click="toggle(row, false)" />
        </q-td>
      </template>
      <template #item="{ row, cols }">
        <div class="col-12 q-py-xs">
          <q-card
            flat bordered class="cursor-pointer card-clickable" tabindex="0" :data-testid="`module-card-${row.key}`"
            @click="openModule(row)" @keydown.enter.self.prevent="openModule(row)" @keydown.space.self.prevent="openModule(row)"
          >
            <q-card-section class="q-py-sm" style="overflow-wrap: anywhere">
              <span class="text-subtitle2">{{ resolveI18n(row.name, locale) }}</span>
              <span v-if="appHints.get(row.key)" class="text-caption text-muted q-ml-sm" :data-testid="`app-name-${row.key}`">{{ appHints.get(row.key) }}</span>
              <q-badge v-if="row.detailOf" outline color="primary" class="q-ml-sm" :data-testid="`detail-of-${row.key}`">
                {{ t('designer.detailOf', { header: headerName(row.detailOf) }) }}
              </q-badge>
            </q-card-section>
            <q-list dense>
              <q-item v-for="c in cols.filter((x: { name: string; value: unknown }) => x.name !== 'name' && x.name !== 'actions' && x.value !== '')" :key="c.name">
                <q-item-section>
                  <q-item-label caption>{{ c.label }}</q-item-label>
                  <q-item-label :class="c.classes" style="overflow-wrap: anywhere">{{ c.value }}</q-item-label>
                </q-item-section>
              </q-item>
            </q-list>
            <q-card-actions align="right" @click.stop>
              <RowActionMenu
                :testid="`module-more-${row.key}`"
                :actions="[
                  { label: t('designer.activate'), disable: row.status === 'Active', run: () => toggle(row, true) },
                  { label: t('designer.deactivate'), disable: row.status !== 'Active', negative: true, run: () => toggle(row, false) },
                ]"
              />
            </q-card-actions>
          </q-card>
        </div>
      </template>
    </q-table>

    <TemplateDialog v-if="templateDialog" v-model="templateDialog" />
    <q-dialog :model-value="importErrors.length > 0" @update:model-value="importErrors = []">
      <q-card style="min-width: 400px" data-testid="import-errors">
        <q-card-section class="text-h6">{{ t('designer.template.import') }}</q-card-section>
        <q-card-section class="text-negative">
          <div v-for="m in importErrors" :key="m">{{ m }}</div>
        </q-card-section>
        <q-card-actions align="right"><q-btn v-close-popup flat :label="t('designer.close')" /></q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog v-model="dialog" persistent>
      <q-card style="min-width: 480px; max-width: 90vw">
        <q-card-section class="text-h6">{{ t('designer.newModule') }}</q-card-section>
        <q-card-section class="q-gutter-md">
          <q-input
            v-model="form.key" :label="`${t('designer.key')} *`" :hint="t('designer.keyHint')" outlined dense
            :rules="[(v: string) => MODULE_KEY_RE.test(v) || t('designer.keyInvalid')]" lazy-rules
            :error="!!errorFor(error, 'Key') || undefined" :error-message="errorFor(error, 'Key')"
          />
          <I18nTextInput ref="nameInput" v-model="form.name" :label="t('designer.name')" :error="errorFor(error, 'Name')" />
          <IconSelect v-model="form.icon" :label="t('designer.icon')" />
          <I18nTextInput v-model="form.section" :label="t('designer.section')" :hint="t('designer.sectionHint')" :maxlength="identity.nameLimits?.moduleSection" optional
            data-testid="module-section" :error="errorFor(error, 'Section')" />
          <div data-testid="module-kind">
            <div class="text-caption text-muted">{{ t('designer.extension.kind') }}</div>
            <q-option-group v-model="form.kind" :options="kindOptions" inline dense />
          </div>
          <div v-if="form.kind === 'extension'" data-testid="host-entity">
            <q-select v-model="form.hostEntityKey" :options="hostSel.filtered.value" :label="`${t('designer.extension.hostEntity')} *`"
              emit-value map-options outlined dense
              :error="hostError || !!errorFor(error, 'HostEntityKey')"
              :error-message="hostError ? t('designer.extension.hostEntityRequired') : errorFor(error, 'HostEntityKey')" use-input input-debounce="0" fill-input hide-selected @filter="hostSel.onFilter" @popup-hide="hostSel.reset">
              <template #no-option><SelectNoOption /></template>
            </q-select>
          </div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn flat :label="t('designer.close')" @click="dialog = false" />
          <q-btn color="primary" :label="t('designer.create')" :disable="!MODULE_KEY_RE.test(form.key)" :loading="create.isPending.value" @click="submit" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>
