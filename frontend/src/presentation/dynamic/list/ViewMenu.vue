<script setup lang="ts">
import { Dialog } from 'quasar';
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useDialogScope, useOpenedDialog } from 'src/components/framework/useDialogScope';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import type { I18nText, ListView } from 'src/domain/dynamic/types';
import { requiredTextLocales } from 'src/i18n/locale-settings';

/** mineOnly：目前清單是否套著「只看我負責的」，另存時當勾選的預設值。 */
const props = defineProps<{ views: ListView[]; current?: ListView; modified: boolean; mineOnly?: boolean }>();
const emit = defineEmits<{
  select: [id: number | null];
  saveAs: [value: { name: I18nText; shared: boolean; isDefault: boolean; mineOnly: boolean }];
  update: [];
  remove: [];
  setDefault: [];
}>();
const { t, locale } = useI18n();
const me = useMe();

const nameOf = (v: ListView) => resolveI18n(v.name, locale.value);
/** 檢視有清單、看板兩種（階段 5 設計 §6.1），選單裡用圖示區分。 */
const iconOf = (v?: ListView) => (v?.display === 'board' ? 'view_kanban' : 'view_list');
const canEdit = computed(() => !!props.current && (props.current.isOwner || (props.current.shared && !!me.data.value?.designer.edit)));

const saving = ref(false);
const form = ref({ name: '', shared: false, isDefault: false, mineOnly: false });
function openSaveAs() {
  form.value = { name: '', shared: false, isDefault: false, mineOnly: !!props.mineOnly };
  saving.value = true;
}
function submit() {
  const name = form.value.name.trim();
  if (!name) return;
  // 名稱寫進每個必填語系（政策 locale.requiredText），並保留在目前介面語系
  saving.value = false;
  emit('saveAs', { name: { ...Object.fromEntries(requiredTextLocales().map((l) => [l, name])), [locale.value]: name }, shared: form.value.shared, isDefault: form.value.isDefault, mineOnly: form.value.mineOnly });
}
const confirming = useOpenedDialog();
function confirmRemove() {
  confirming.track(Dialog.create({ message: t('dynamic.view.confirmDelete'), cancel: true, persistent: true })).onOk(() => emit('remove'));
}
// 刪的是「目前的檢視」：檢視換了、換模組或沒權限（選單卸載）就收掉確認框
useDialogScope({ target: () => props.current?.id }, confirming.hide);
</script>

<template>
  <div class="row items-center no-wrap view-menu">
    <q-btn outline no-caps :icon="iconOf(current)" :label="current ? nameOf(current) : t('dynamic.view.none')" data-testid="view-btn">
      <q-menu>
        <q-list style="min-width: 14rem">
          <q-item v-close-popup clickable :active="!current" data-testid="view-none" @click="emit('select', null)">
            <q-item-section>{{ t('dynamic.view.none') }}</q-item-section>
          </q-item>
          <q-item v-for="v in views" :key="v.id" v-close-popup clickable :active="v.id === current?.id" @click="emit('select', v.id)">
            <q-item-section avatar><q-icon :name="iconOf(v)" :aria-label="t(`recordBoard.display.${v.display ?? 'list'}`)" /></q-item-section>
            <q-item-section>{{ nameOf(v) }}</q-item-section>
            <q-item-section v-if="v.isDefault" side><q-badge outline :label="t('dynamic.view.defaultMark')" /></q-item-section>
          </q-item>
          <q-separator />
          <q-item v-close-popup clickable data-testid="view-save-as" @click="openSaveAs">
            <q-item-section>{{ t('dynamic.view.saveAs') }}</q-item-section>
          </q-item>
          <template v-if="canEdit">
            <q-item v-close-popup clickable data-testid="view-update" @click="emit('update')">
              <q-item-section>{{ t('dynamic.view.update') }}</q-item-section>
            </q-item>
            <q-item v-if="!current!.isDefault" v-close-popup clickable data-testid="view-set-default" @click="emit('setDefault')">
              <q-item-section>{{ t('dynamic.view.setDefault') }}</q-item-section>
            </q-item>
            <q-item v-close-popup clickable class="text-negative" data-testid="view-delete" @click="confirmRemove">
              <q-item-section>{{ t('dynamic.view.delete') }}</q-item-section>
            </q-item>
          </template>
        </q-list>
      </q-menu>
    </q-btn>
    <q-badge v-if="current && modified" color="warning" text-color="dark" :label="t('dynamic.view.modified')" data-testid="view-modified" />

    <q-dialog v-model="saving">
      <q-card style="min-width: 20rem">
        <q-card-section class="column q-gutter-sm">
          <q-input v-model="form.name" :label="t('dynamic.view.name')" outlined dense autofocus data-testid="view-name" @keyup.enter="submit" />
          <q-toggle v-if="me.data.value?.designer.edit" v-model="form.shared" :label="t('dynamic.view.shared')" />
          <q-toggle v-model="form.isDefault" :label="t('dynamic.view.makeDefault')" />
          <q-checkbox v-model="form.mineOnly" :label="t('dynamic.view.mineOnly')" data-testid="view-mine-only" />
          <div class="text-caption text-muted">{{ t('dynamic.view.mineOnlyHint') }}</div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat :label="t('dynamic.cancel')" />
          <q-btn color="primary" unelevated :label="t('dynamic.save')" :disable="!form.name.trim()" data-testid="view-submit" @click="submit" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </div>
</template>

<style scoped>
/* 清單工具列在手機上讓這顆按鈕縮小：名稱太長就截斷，不把別的按鈕擠到下一列 */
.view-menu { gap: 8px; min-width: 0; }
.view-menu :deep([data-testid='view-btn']) { min-width: 0; max-width: 100%; }
.view-menu :deep([data-testid='view-btn'] .q-btn__content) { flex-wrap: nowrap; min-width: 0; }
.view-menu :deep([data-testid='view-btn'] .q-btn__content .block) { overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
</style>
