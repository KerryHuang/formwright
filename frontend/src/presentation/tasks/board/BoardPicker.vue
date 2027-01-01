<script setup lang="ts">
import { computed, ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useSentFrom } from 'src/components/framework/useDialogScope';
import { useCreateTaskView, useDeleteTaskView } from 'src/application/dynamic/queries/task-board-queries';
import { saveAsConfig } from 'src/domain/dynamic/task-board-config';
import { compactI18n, resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { I18nText } from 'src/domain/dynamic/types';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';
import type { ApiError } from 'src/services/api/http';
import type { TaskViewConfig, TaskViewDetail, TaskViewKind, TaskViewList, TaskViewSummary } from 'src/domain/dynamic/task-board-types';
import { useViewText } from './view-text';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useSessionToast } from 'src/stores/session-notices';

/**
 * 看板選擇器：預設看板、我的看板、分享給我的（帶建立者姓名）、另存為新看板。甘特圖（kind=gantt）用同一個元件，字換成甘特圖的（§11.5.4.1）。
 * 自己的看板可以分享與刪除；分享給我的看板只有系統管理員能刪（管理員看得到所有有分享的看板，只有刪除，不能分享或改設定）。
 * 名稱是多語（名稱多語設計 §10），清單依目前語系解析；currentName 由父元件解析好傳入；另存時用多語輸入框。
 * 按鈕沒有 aria-label：看板名稱與「（未儲存）」就是它的可及名稱。每一列的「選這個看板」與動作按鈕是並排的兄弟節點，不互相包含。
 */
const props = withDefaults(defineProps<{
  /** 看板或甘特圖；決定用字與「另存」建立的種類。 */
  kind?: TaskViewKind;
  views: TaskViewList | undefined;
  failed?: boolean;
  currentId: number | null;
  currentName: string;
  /** 目前畫面套用了尚未儲存的設定。 */
  unsaved: boolean;
  isAdmin: boolean;
  hasSubordinates: boolean;
  /** 目前畫面使用的設定：「另存為新看板」存的就是它。 */
  config: TaskViewConfig | null;
}>(), { kind: 'board' });
const emit = defineEmits<{
  select: [id: number | null];
  share: [id: number];
  deleted: [id: number];
  created: [detail: TaskViewDetail<TaskViewConfig>];
  retry: [];
}>();
const { t, locale } = useI18n();
const identity = useIdentityStore();
const nameOf = (v: TaskViewSummary) => resolveI18n(v.name, locale.value);
const vt = useViewText(() => props.kind);
const create = useCreateTaskView();
const del = useDeleteTaskView();

const mine = computed(() => props.views?.mine ?? []);
const shared = computed(() => props.views?.shared ?? []);
const ownerOf = (v: TaskViewSummary) => {
  const name = v.ownerName ?? v.ownerUserId;
  return v.ownerActive ? name : t('tasks.inactiveUser', { name });
};

// 選單裡的按鈕開出對話框後，選單與按鈕都已卸載，關閉時 Quasar 沒有地方可還焦點；焦點掉到 body 時放回選擇器按鈕
const button = ref<{ $el: HTMLElement } | null>(null);
function focusButton() { if (!document.activeElement || document.activeElement === document.body) button.value?.$el.focus(); }
defineExpose({ focusButton });

// 結果回來時框可能已經關掉、或改成別的對象：還是同一次才關框、寫錯誤、換看板，否則只用通知說（#634）
const toast = useSessionToast();
const late = useLateNotify(() => [['task-views', props.kind], ...(props.currentId === null ? [] : [['task-view', props.currentId]])]);

// ---- 另存為新看板 ----
const saving = ref(false);
const name = ref<I18nText>({});
const nameInput = ref<{ validate(): Promise<boolean> } | null>(null);
const nameError = ref('');
const createError = ref('');
const scopeSwapped = computed(() => !props.hasSubordinates && props.config?.scope === 'subordinates');
function openSaveAs() {
  name.value = {};
  nameError.value = '';
  createError.value = '';
  saving.value = true;
}
const sentSaveAs = useSentFrom(() => saving.value);
async function submitSaveAs() {
  const trimmed = compactI18n(name.value);
  nameError.value = trimmed ? '' : vt('picker.nameRequired');
  if (!trimmed || !props.config || !(await nameInput.value?.validate())) return;
  createError.value = '';
  const still = sentSaveAs();
  const notifyLate = late();
  try {
    const detail = await create.mutateAsync({ kind: props.kind, name: trimmed, config: saveAsConfig(props.config, props.hasSubordinates) });
    const message = vt('picker.created', { name: resolveI18n(detail.name, locale.value) });
    if (!still()) { notifyLate({ type: 'positive', message }); return; }
    saving.value = false;
    toast({ type: 'positive', message });
    emit('created', detail);
  } catch {
    // 伺服器的錯誤文字是中文，不直接顯示
    if (still()) createError.value = vt('picker.createFailed');
    else notifyLate({ type: 'negative', message: `${resolveI18n(trimmed, locale.value)}${t('tasks.colon')}${vt('picker.createFailed')}` });
  }
}

// ---- 刪除 ----
const deleting = ref<TaskViewSummary | null>(null);
const deleteError = ref('');
const sentDelete = useSentFrom(() => deleting.value);
async function confirmDelete() {
  const v = deleting.value;
  if (!v) return;
  deleteError.value = '';
  const still = sentDelete();
  const notifyLate = late();
  // 頁面只在目前就是這一張時才換回預設看板
  const done = () => { if (still()) deleting.value = null; emit('deleted', v.id); };
  try {
    await del.mutateAsync(v.id);
    toast({ type: 'positive', message: vt('picker.deleted') });
    done();
  } catch (e) {
    // 已被別人刪掉：目的達成，當成已刪除（清單由 mutation 重抓）
    if ((e as ApiError).status === 404) done();
    else if (still()) deleteError.value = vt('picker.deleteFailed');
    else notifyLate({ type: 'negative', message: `${nameOf(v)}${t('tasks.colon')}${vt('picker.deleteFailed')}` });
  }
}
</script>

<template>
  <div class="board-picker">
    <q-btn ref="button" outline dense no-caps icon-right="arrow_drop_down" class="board-picker-btn" aria-haspopup="menu" data-testid="board-picker">
      <span class="ellipsis board-picker-name">{{ currentName }}</span>
      <span v-if="unsaved" class="q-ml-xs text-muted text-no-wrap" data-testid="board-unsaved">{{ vt('unsaved') }}</span>
      <q-menu class="board-picker-menu" data-testid="picker-menu">
        <q-list dense style="min-width: 260px; max-width: 92vw">
          <q-item v-close-popup clickable :active="currentId === null" data-testid="picker-item-default" @click="emit('select', null)">
            <q-item-section>{{ vt('picker.default') }}</q-item-section>
          </q-item>
          <div v-if="failed" class="q-pa-sm text-negative" role="alert" data-testid="picker-load-failed">
            {{ vt('picker.loadFailed') }}
            <q-btn flat dense no-caps color="primary" :label="vt('retry')" data-testid="picker-retry" @click="emit('retry')" />
          </div>

          <q-separator />
          <q-item-label header data-testid="picker-group-mine">{{ vt('picker.mine') }}</q-item-label>
          <q-item v-if="!mine.length && !failed" dense><q-item-section class="text-muted">{{ vt('picker.noMine') }}</q-item-section></q-item>
          <div v-for="v in mine" :key="v.id" class="row no-wrap items-center">
            <q-item v-close-popup clickable class="col" :active="currentId === v.id" :data-testid="`picker-item-${v.id}`" @click="emit('select', v.id)">
              <q-item-section>
                <q-item-label class="ellipsis">{{ nameOf(v) }}</q-item-label>
                <q-item-label v-if="v.shareCount" caption>{{ vt('picker.sharedCount') }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-btn
              v-close-popup flat dense round icon="share" :aria-label="vt('picker.shareFor', { name: nameOf(v) })"
              :data-testid="`picker-share-${v.id}`" @click="emit('share', v.id)"
            />
            <q-btn
              v-close-popup flat dense round icon="delete" :aria-label="vt('picker.deleteFor', { name: nameOf(v) })"
              :data-testid="`picker-delete-${v.id}`" @click="deleting = v"
            />
          </div>

          <q-separator />
          <q-item-label header data-testid="picker-group-shared">{{ vt('picker.shared') }}</q-item-label>
          <q-item v-if="!shared.length && !failed" dense><q-item-section class="text-muted">{{ vt('picker.noShared') }}</q-item-section></q-item>
          <div v-for="v in shared" :key="v.id" class="row no-wrap items-center">
            <q-item v-close-popup clickable class="col" :active="currentId === v.id" :data-testid="`picker-item-${v.id}`" @click="emit('select', v.id)">
              <q-item-section>
                <q-item-label class="ellipsis">{{ nameOf(v) }}</q-item-label>
                <q-item-label caption class="ellipsis">{{ vt('picker.ownedBy', { name: ownerOf(v) }) }}</q-item-label>
              </q-item-section>
            </q-item>
            <q-btn
              v-if="isAdmin" v-close-popup flat dense round icon="delete" :aria-label="vt('picker.deleteFor', { name: nameOf(v) })"
              :data-testid="`picker-delete-${v.id}`" @click="deleting = v"
            />
          </div>

          <q-separator />
          <q-item v-close-popup clickable :disable="!config" data-testid="picker-save-as" @click="openSaveAs">
            <q-item-section avatar><q-icon name="save_as" /></q-item-section>
            <q-item-section>{{ vt('picker.saveAs') }}</q-item-section>
          </q-item>
        </q-list>
      </q-menu>
    </q-btn>

    <q-dialog v-model="saving" :maximized="$q.screen.lt.sm" @hide="focusButton">
      <q-card :style="$q.screen.lt.sm ? undefined : 'width: 380px; max-width: 95vw'" data-testid="picker-save-as-dialog">
        <q-card-section class="text-h6">{{ vt('picker.saveAsTitle') }}</q-card-section>
        <q-card-section class="q-pt-none column q-gutter-y-sm">
          <I18nTextInput
            ref="nameInput" v-model="name" :maxlength="identity.nameLimits?.taskViewName" :label="vt('picker.name')" :error="nameError || undefined"
            data-testid="picker-name" @keyup.enter="submitSaveAs"
          />
          <div v-if="scopeSwapped" class="text-caption text-muted" data-testid="picker-scope-swapped">{{ vt('picker.scopeSwapped') }}</div>
          <div v-if="createError" class="text-negative" role="alert" data-testid="picker-create-error">{{ createError }}</div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat no-caps :label="vt('settings.close')" data-testid="picker-name-cancel" />
          <q-btn color="primary" no-caps :label="vt('picker.create')" :loading="create.isPending.value" data-testid="picker-name-ok" @click="submitSaveAs" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog :model-value="deleting !== null" :maximized="$q.screen.lt.sm" @update:model-value="(v) => { if (!v) deleting = null; }" @hide="focusButton">
      <q-card :style="$q.screen.lt.sm ? undefined : 'width: 380px; max-width: 95vw'" data-testid="picker-delete-confirm">
        <q-card-section class="text-h6">{{ vt('picker.deleteTitle') }}</q-card-section>
        <q-card-section class="q-pt-none">
          <div class="text-weight-medium" style="overflow-wrap: anywhere">{{ deleting ? nameOf(deleting) : '' }}</div>
          <div>{{ deleting && !deleting.isOwner ? vt('picker.deleteBodyShared', { owner: ownerOf(deleting) }) : vt('picker.deleteBody') }}</div>
          <div v-if="deleteError" class="text-negative q-mt-sm" role="alert" data-testid="picker-delete-error">{{ deleteError }}</div>
        </q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat no-caps :label="vt('settings.close')" data-testid="picker-delete-cancel" />
          <q-btn color="negative" no-caps :label="t('tasks.delete')" :loading="del.isPending.value" data-testid="picker-delete-ok" @click="confirmDelete" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </div>
</template>

<style scoped>
.board-picker { display: inline-block; max-width: 100%; }
.board-picker-btn { max-width: 100%; }
.board-picker-name { max-width: 60vw; }
</style>
