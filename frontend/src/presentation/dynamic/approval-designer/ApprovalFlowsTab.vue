<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, nextTick, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRouter } from 'vue-router';
import { useApprovalFlows, useDeleteApprovalFlow, useReorderApprovalFlows, useSaveApprovalFlow } from 'src/application/dynamic/queries/approval-flow-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useWorkflowQuery } from 'src/application/dynamic/queries/workflow-queries';
import RowActionMenu from 'src/components/framework/RowActionMenu.vue';
import type { ApprovalFlow } from 'src/domain/dynamic/approval-flow-types';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { ModuleDetail } from 'src/domain/dynamic/types';
import { joinList } from 'src/i18n/translate';
import { leftoverMessages } from 'src/presentation/dynamic/designer/api-error';
import { toSchemaFields } from 'src/presentation/dynamic/designer/schema-fields';
import { conditionSummary } from 'src/presentation/dynamic/rules/condition-summary';
import type { ApiError } from 'src/services/api/http';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { groupFlows, moveKeys, moveKeyTo } from './flow-groups';

// focusTarget only highlights (it also comes from the address); createOnEmpty is the state machine tab's button asking for the new-flow page. focusFlow: the flow whose card gets the keyboard focus back.
const props = defineProps<{ module: ModuleDetail; focusTarget?: number | null; createOnEmpty?: boolean; focusFlow?: string | null }>();
const { t, locale } = useI18n();
const $q = useQuasar();
const router = useRouter();
const mobile = computed(() => $q.screen.lt.sm);
const codes = useDesignerCodesStore();

const key = computed(() => props.module.key);
const unsupported = computed(() => !!props.module.detailOf || props.module.kind === 'extension');
const workflow = useWorkflowQuery(key);
const flows = useApprovalFlows(key, () => !unsupported.value);
const me = useMe();
const saveFlow = useSaveApprovalFlow(key);
const reorder = useReorderApprovalFlows(key);
const remove = useDeleteApprovalFlow(key);

const readonly = computed(() => !me.data.value?.designer.edit);
const busy = computed(() => saveFlow.isPending.value || reorder.isPending.value || remove.isPending.value);
const fields = computed(() => toSchemaFields(props.module));

const statusField = computed(() => props.module.blocks.flatMap((b) => b.fields).find((f) => f.id === workflow.data.value?.statusFieldId));
const optionLabel = (id: number) => {
  const o = statusField.value?.options.find((x) => x.id === id);
  return o ? resolveI18n(o.label, locale.value) : String(id);
};
const groups = computed(() => groupFlows(flows.data.value ?? [], workflow.data.value ?? undefined, optionLabel, props.focusTarget));
const summary = (f: ApprovalFlow) => conditionSummary((f.definition ?? f.draft?.definition)?.when, fields.value, t, locale.value);
/** Sequence: its stages (U61 keeps "n 關" for the stored shape); graph: its approval nodes; a draft-only flow has no definition, so no count. */
const stageCount = (f: ApprovalFlow) => (!f.definition ? null : f.definition.shape === 'graph' ? f.definition.nodes.filter((n) => n.kind === 'approval').length : f.definition.stages.length);
const isGraph = (f: ApprovalFlow) => f.definition?.shape === 'graph';
/** U61: a graph with a fork or a condition node gets the "含分支" badge. */
const hasBranches = (f: ApprovalFlow) => f.definition?.shape === 'graph' && f.definition.nodes.some((n) => n.kind === 'fork' || n.kind === 'condition');

function fail(e: unknown) {
  const err = e as ApiError;
  const lines = leftoverMessages(err, []);
  $q.notify({ type: 'negative', message: lines.length ? joinList(lines) : t('designer.saveFailed') });
}

// ---- toggle active: the whole flow goes back unchanged except `active` (the backend keeps the version when the definition is the same) ----
const confirmingOff = ref<ApprovalFlow | null>(null);
function setActive(f: ApprovalFlow, active: boolean) {
  // A draft-only flow has no version to switch on; it is published from the designer first.
  if (!f.definition) return;
  const { key: k, name, toOptionId, priority, definition } = f;
  saveFlow.mutate({ key: k, input: { key: k, name, toOptionId, priority, active, definition } }, {
    onSuccess: () => $q.notify({ type: 'positive', message: t(active ? 'approval.designer.list.activated' : 'approval.designer.list.deactivated') }),
    onError: fail,
  });
}
function onToggle(f: ApprovalFlow, on: boolean) {
  if (on) setActive(f, true);
  else confirmingOff.value = f;
}
function confirmOff() {
  const f = confirmingOff.value;
  confirmingOff.value = null;
  if (f) setActive(f, false);
}

// ---- order ----
function applyOrder(toOptionId: number, keys: string[] | null) {
  // The list is the cached order until the reorder and its refetch finish; a second move now would be computed from stale keys.
  if (!keys || readonly.value || busy.value) return;
  reorder.mutate({ toOptionId, keys }, {
    onSuccess: () => $q.notify({ type: 'positive', message: t('approval.designer.list.reordered') }),
    onError: fail,
  });
}
const move = (toOptionId: number, list: ApprovalFlow[], f: ApprovalFlow, dir: -1 | 1) =>
  applyOrder(toOptionId, moveKeys(list.map((x) => x.key), f.key, dir));
const dragging = ref<{ key: string; toOptionId: number } | null>(null);
function onDrop(toOptionId: number, list: ApprovalFlow[], target: ApprovalFlow) {
  const d = dragging.value;
  dragging.value = null;
  if (d && d.toOptionId === toOptionId) applyOrder(toOptionId, moveKeyTo(list.map((x) => x.key), d.key, target.key));
}

// ---- delete (unused flows only) ----
const confirmingDelete = ref<ApprovalFlow | null>(null);
function confirmDelete() {
  const f = confirmingDelete.value;
  confirmingDelete.value = null;
  if (f) remove.mutate(f.key, { onSuccess: () => $q.notify({ type: 'positive', message: t('approval.designer.list.deleted') }), onError: fail });
}

// ---- create / edit: everything goes to the graph designer page (U57); a read-only designer can open it too (U62) ----
function openCreate(toOptionId: number | null) {
  if (readonly.value) return;
  void router.push({ name: 'flow-designer-new', params: { moduleKey: key.value }, query: toOptionId != null ? { target: String(toOptionId) } : {} });
}
function openEdit(f: ApprovalFlow) {
  void router.push({ name: 'flow-designer', params: { moduleKey: key.value, flowKey: f.key } });
}
// The state machine tab's "create the flow" link: a target that has no flow yet goes straight to the designer's new-flow page (one that already has flows is only highlighted).
const wantCreate = ref<number | null>(null);
watch([() => props.focusTarget, () => props.createOnEmpty], ([id, create]) => { wantCreate.value = create ? (id ?? null) : null; }, { immediate: true });
watch([wantCreate, () => flows.data.value, () => me.data.value], ([id, list]) => {
  if (id == null || !list || !me.data.value) return;
  wantCreate.value = null;
  if (!list.some((f) => f.toOptionId === id)) openCreate(id);
}, { immediate: true });

// ---- back from the designer page: the keyboard focus returns to the flow's card, or to the add button when that flow is gone (deleted) or was never saved ----
const wantFocusFlow = ref<string | null>(props.focusFlow ?? null);
watch(() => props.focusFlow, (k) => { wantFocusFlow.value = k ?? null; });
watch([wantFocusFlow, () => flows.data.value, () => workflow.data.value], async ([k, list, wf]) => {
  if (k == null || !list || !wf) return;
  wantFocusFlow.value = null;
  await nextTick();
  const el = document.querySelector<HTMLElement>(`[data-testid="flow-card-${k}"]`) ?? document.querySelector<HTMLElement>('[data-testid="flow-add"]');
  el?.focus();
}, { immediate: true });

// ---- focus a group when the state machine tab sent us here ----
const highlighted = ref<number | null>(null);
let timer: ReturnType<typeof setTimeout> | undefined;
watch(() => props.focusTarget, async (id) => {
  if (id == null) return;
  highlighted.value = id;
  await nextTick();
  document.querySelector(`[data-testid="flow-group-${id}"]`)?.scrollIntoView?.({ block: 'start', behavior: 'smooth' });
  clearTimeout(timer);
  timer = setTimeout(() => { highlighted.value = null; }, 2500);
}, { immediate: true });

const nameOf = (f: ApprovalFlow) => resolveI18n(f.name, locale.value);
const actionsOf = (list: ApprovalFlow[], f: ApprovalFlow, i: number) => [
  { label: t('approval.designer.list.edit'), run: () => openEdit(f), testid: `flow-edit-${f.key}` },
  { label: t('approval.designer.list.moveUp'), run: () => move(f.toOptionId, list, f, -1), disable: busy.value || i === 0, testid: `flow-up-${f.key}` },
  { label: t('approval.designer.list.moveDown'), run: () => move(f.toOptionId, list, f, 1), disable: busy.value || i === list.length - 1, testid: `flow-down-${f.key}` },
  f.used
    ? { label: t('approval.designer.list.usedMenu'), run: () => {}, disable: true, testid: `flow-used-${f.key}` }
    : { label: t('approval.designer.list.delete'), run: () => { confirmingDelete.value = f; }, disable: busy.value, negative: true, testid: `flow-delete-${f.key}` },
];
// 設定被拒就收掉，恢復後不再自己打開（#634）
useDialogScope({ denied: () => flows.forbidden.value || workflow.forbidden.value }, () => { confirmingOff.value = null; confirmingDelete.value = null; });
</script>

<template>
  <div v-if="unsupported" class="text-muted">{{ t('docflow.workflow.unsupported') }}</div>
  <div v-else-if="workflow.isError.value || flows.isError.value" class="text-negative">{{ t('dynamic.loadFailed') }}</div>
  <div
    v-else-if="workflow.isPending.value || flows.isPending.value" class="column q-gutter-y-sm"
    role="status" aria-busy="true" :aria-label="t('designer.loading')" data-testid="loading-skeleton"
  >
    <q-skeleton v-for="n in 3" :key="n" type="rect" height="96px" />
  </div>
  <div v-else-if="workflow.data.value === null" class="text-muted" data-testid="flows-no-workflow">{{ t('approval.designer.list.noWorkflow') }}</div>
  <div v-else class="column q-gutter-y-md" data-testid="flows-tab">
    <div class="row items-center no-wrap">
      <div class="col text-caption text-muted">{{ t('approval.designer.list.hint') }}</div>
      <q-btn v-if="!readonly" class="q-ml-sm" color="primary" dense icon="add" :label="t('approval.designer.list.add')" data-testid="flow-add" @click="openCreate(null)" />
    </div>

    <section
      v-for="g in groups" :key="g.toOptionId" :class="{ 'flow-group--focus': highlighted === g.toOptionId }" class="flow-group"
      role="group" :aria-label="t('approval.designer.list.groupAria', { state: g.label })" :data-testid="`flow-group-${g.toOptionId}`"
    >
      <div class="text-subtitle1 text-weight-medium">{{ g.label }}</div>
      <div v-if="g.entries.length" class="text-caption text-muted" :data-testid="`flow-entries-${g.toOptionId}`">
        {{ t('approval.designer.list.entries', { entries: joinList(g.entries, locale) }) }}
      </div>
      <div v-else-if="g.flows.length" class="text-caption text-warning" :data-testid="`flow-no-entry-${g.toOptionId}`">{{ t('approval.designer.list.noEntryWarning') }}</div>
      <div v-if="g.requested" class="text-caption text-warning" :data-testid="`flow-draft-${g.toOptionId}`">{{ t('approval.designer.list.draftTarget') }}</div>
      <div v-if="!g.flows.length" class="text-caption text-muted q-mt-xs">{{ t('approval.designer.list.noFlows') }}</div>

      <q-card
        v-for="(f, i) in g.flows" :key="f.key" flat bordered class="q-mt-sm q-pa-sm flow-card--open" :class="{ 'flow-card--off': !f.active }" :data-testid="`flow-card-${f.key}`"
        tabindex="0" :aria-label="`${t(readonly ? 'approval.designer.graph.view' : 'approval.designer.list.edit')} ${nameOf(f)}`" @click="openEdit(f)" @keydown.enter.self.prevent="openEdit(f)" @keydown.space.self.prevent="openEdit(f)"
        :draggable="!mobile && !readonly && !busy && g.flows.length > 1" @dragstart="dragging = { key: f.key, toOptionId: g.toOptionId }"
        @dragover.prevent @drop.prevent="onDrop(g.toOptionId, g.flows, f)" @dragend="dragging = null"
      >
        <div class="row items-start no-wrap">
          <div class="col" style="min-width: 0">
            <div class="text-body1 ellipsis-2-lines">{{ resolveI18n(f.name, locale) }}</div>
            <div v-if="codes.show" class="text-caption text-muted code">{{ f.key }}</div>
            <div class="text-caption q-mt-xs" style="overflow-wrap: anywhere">{{ t('approval.designer.list.condition') }}：{{ summary(f) }}</div>
            <div class="row q-gutter-xs q-mt-xs">
              <q-badge v-if="stageCount(f) !== null" outline color="primary" :label="t(isGraph(f) ? 'approval.designer.list.nodes' : 'approval.designer.list.stages', { n: stageCount(f) })" :data-testid="`flow-stages-${f.key}`" />
              <q-badge v-if="hasBranches(f)" outline color="primary" :label="t('approval.designer.list.branches')" :data-testid="`flow-branches-${f.key}`" />
              <q-badge v-if="f.version != null" outline color="primary" :label="t('approval.designer.list.version', { v: f.version })" />
              <q-badge v-else outline color="warning" :label="t('approval.designer.list.unpublished')" :data-testid="`flow-unpublished-${f.key}`" />
              <q-badge v-if="f.version != null && f.draft" outline color="warning" :label="t('approval.designer.list.hasDraft')" :data-testid="`flow-has-draft-${f.key}`" />
              <q-badge outline :color="f.pendingCount ? 'warning' : 'primary'" :label="t('approval.designer.list.pending', { n: f.pendingCount })" :data-testid="`flow-pending-${f.key}`" />
            </div>
          </div>
          <div v-if="!readonly" class="row no-wrap items-center q-ml-sm" @click.stop @keydown.stop>
            <q-toggle
              :model-value="f.active" :label="t('approval.designer.list.active')" :disable="busy || !f.definition" :aria-label="`${t('approval.designer.list.active')} ${resolveI18n(f.name, locale)}`"
              :data-testid="`flow-active-${f.key}`" @update:model-value="(v: boolean) => onToggle(f, v)"
            />
            <RowActionMenu v-if="mobile" :actions="actionsOf(g.flows, f, i)" :testid="`flow-menu-${f.key}`" :aria-label="`${t('common.moreActions')} ${nameOf(f)}`" />
            <div v-else class="row no-wrap items-center">
              <q-btn flat dense round icon="edit" :aria-label="`${t('approval.designer.list.edit')} ${nameOf(f)}`" :data-testid="`flow-edit-${f.key}`" @click="openEdit(f)">
                <q-tooltip>{{ t('approval.designer.list.edit') }} {{ nameOf(f) }}</q-tooltip>
              </q-btn>
              <q-btn flat dense round icon="arrow_upward" :aria-label="`${t('approval.designer.list.moveUp')} ${nameOf(f)}`" :disable="busy || i === 0" :data-testid="`flow-up-${f.key}`" @click="move(g.toOptionId, g.flows, f, -1)">
                <q-tooltip>{{ t('approval.designer.list.moveUp') }} {{ nameOf(f) }}</q-tooltip>
              </q-btn>
              <q-btn flat dense round icon="arrow_downward" :aria-label="`${t('approval.designer.list.moveDown')} ${nameOf(f)}`" :disable="busy || i === g.flows.length - 1" :data-testid="`flow-down-${f.key}`" @click="move(g.toOptionId, g.flows, f, 1)">
                <q-tooltip>{{ t('approval.designer.list.moveDown') }} {{ nameOf(f) }}</q-tooltip>
              </q-btn>
              <q-btn
                v-if="!f.used" flat dense round icon="delete" color="negative" :aria-label="`${t('approval.designer.list.delete')} ${nameOf(f)}`" :disable="busy"
                :data-testid="`flow-delete-${f.key}`" @click="confirmingDelete = f"
              >
                <q-tooltip>{{ t('approval.designer.list.delete') }} {{ nameOf(f) }}</q-tooltip>
              </q-btn>
              <div v-else class="row no-wrap items-center q-ml-xs" :title="t('approval.designer.list.usedNoDelete')" :data-testid="`flow-used-${f.key}`">
                <q-icon name="lock" size="xs" class="q-mr-xs text-muted" />
                <span class="text-caption text-muted" :data-testid="`flow-used-label-${f.key}`">{{ t('approval.designer.list.usedLabel') }}</span>
              </div>
            </div>
          </div>
        </div>
      </q-card>
    </section>

    <q-dialog :model-value="confirmingOff !== null" @update:model-value="confirmingOff = null">
      <q-card>
        <q-card-section data-testid="flow-off-confirm-text">{{ confirmingOff?.pendingCount ? t('approval.designer.list.deactivateConfirm', { n: confirmingOff.pendingCount }) : t('approval.designer.list.deactivateConfirmNone') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat :label="t('dynamic.cancel')" />
          <q-btn color="negative" :label="t('approval.designer.list.deactivate')" data-testid="flow-off-confirm" @click="confirmOff" />
        </q-card-actions>
      </q-card>
    </q-dialog>

    <q-dialog :model-value="confirmingDelete !== null" @update:model-value="confirmingDelete = null">
      <q-card>
        <q-card-section>{{ t('approval.designer.list.deleteConfirm', { name: confirmingDelete ? resolveI18n(confirmingDelete.name, locale) : '' }) }}</q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat :label="t('dynamic.cancel')" />
          <q-btn color="negative" :label="t('approval.designer.list.delete')" data-testid="flow-delete-confirm" @click="confirmDelete" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </div>
</template>

<style scoped>
.flow-group { padding-bottom: 8px; }
.flow-group--focus { outline: 2px solid var(--q-primary); outline-offset: 4px; border-radius: 4px; }
.flow-card--open { cursor: pointer; }
.flow-card--off { opacity: 0.7; }
.flow-card--off:hover { opacity: 1; }
</style>
