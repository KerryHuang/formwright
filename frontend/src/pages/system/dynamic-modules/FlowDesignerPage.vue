<script setup lang="ts">
import { useQuasar } from 'quasar';
import { computed, nextTick, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { onBeforeRouteLeave, onBeforeRouteUpdate, useRoute, useRouter } from 'vue-router';
import { useApprovalFlow, useApprovalFlows } from 'src/application/dynamic/queries/approval-flow-queries';
import { useModuleDetail } from 'src/application/dynamic/queries/modules-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useWorkflowQuery } from 'src/application/dynamic/queries/workflow-queries';
import { topoOrder } from 'src/domain/dynamic/approval-graph-edit';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { toSchemaFields } from 'src/presentation/dynamic/designer/schema-fields';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useSessionToast } from 'src/stores/session-notices';
import DesignerNodeList from 'src/presentation/dynamic/approval-designer/graph/DesignerNodeList.vue';
import DesignerIssues from 'src/presentation/dynamic/approval-designer/graph/DesignerIssues.vue';
import DraftConflictDialog from 'src/presentation/dynamic/approval-designer/graph/DraftConflictDialog.vue';
import PublishDialog from 'src/presentation/dynamic/approval-designer/graph/PublishDialog.vue';
import DesignerCanvas from 'src/presentation/dynamic/approval-designer/graph/DesignerCanvas.vue';
import DesignerPalette from 'src/presentation/dynamic/approval-designer/graph/DesignerPalette.vue';
import DesignerPropertyPanel from 'src/presentation/dynamic/approval-designer/graph/DesignerPropertyPanel.vue';
import DesignerTrialPanel from 'src/presentation/dynamic/approval-designer/graph/DesignerTrialPanel.vue';
import DesignerToolbar from 'src/presentation/dynamic/approval-designer/graph/DesignerToolbar.vue';
import { FLOW_SELECTION, toVueFlow, type AddKind } from 'src/presentation/dynamic/approval-designer/graph/designer-graph';
import type { TrialOverlay } from 'src/presentation/dynamic/approval-designer/graph/designer-trial';
import { useDesignerActions } from 'src/presentation/dynamic/approval-designer/graph/use-designer-actions';
import { useGraphDesigner } from 'src/presentation/dynamic/approval-designer/graph/use-graph-designer';
import { useStructureEdit } from 'src/presentation/dynamic/approval-designer/graph/use-structure-edit';
import { useApprovalLimits } from 'src/presentation/dynamic/approval-designer/use-approval-limits';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { i18n } from 'src/i18n/instance';
import { installedLocales } from 'src/i18n/locale-settings';
import { ensureLocaleMessages } from 'src/i18n/ui-messages';

// 流程圖設計頁（§10.2）：路由層動態載入的獨立頁面，Vue Flow 只在畫布、節點、線三個檔案。
const { t, locale } = useI18n();
const $q = useQuasar();
const route = useRoute();
const router = useRouter();

const moduleKey = computed(() => String(route.params.moduleKey));
const isNewRoute = computed(() => route.name === 'flow-designer-new');
const flowKey = computed(() => (isNewRoute.value ? null : String(route.params.flowKey)));
// A hand-typed ?target= that is not a positive integer is ignored (nothing prefilled).
const target = computed(() => { const n = Number(route.query.target); return Number.isInteger(n) && n > 0 ? n : null; });

const moduleQuery = useModuleDetail(moduleKey);
const workflow = useWorkflowQuery(moduleKey);
const flowQuery = useApprovalFlow(flowKey);
const flowsQuery = useApprovalFlows(moduleKey);
const me = useMe();

/** U62：只有讀取權的設計者可以進來看，畫布與面板唯讀。 */
const canEdit = computed(() => !!me.data.value?.designer.edit);
const designer = useGraphDesigner(() => canEdit.value);
const fields = computed(() => (moduleQuery.data.value ? toSchemaFields(moduleQuery.data.value) : []));

// ---- 載入：第一次拿到資料、或換了另一條流程時載入；之後的重抓（存檔後 invalidate）不覆蓋工作副本 ----
const loadFailed = ref(false);
const notFound = computed(() => flowQuery.gone.value || (flowQuery.error.value as ApiError | null)?.status === 404);
/** 沒有權限：讀不到流程、模組或單據流程（403），或沒有編輯權的人進「新增流程」。 */
const cannotCreate = computed(() => isNewRoute.value && !!me.data.value && !canEdit.value);
const forbidden = computed(() => flowQuery.forbidden.value || isForbidden(moduleQuery.error.value) || isForbidden(workflow.error.value) || cannotCreate.value);
// 新節點名稱涵蓋每個已安裝語系：先載入各語系的文字（最多等 STARTUP_BUDGET_MS），建初始圖與允許新增節點都在這之後（i4b 計畫判斷 16）
const namesReady = ref(false);
void ensureLocaleMessages(i18n, installedLocales()).finally(() => { namesReady.value = true; });
watch([() => flowQuery.data.value, flowKey, moduleKey, () => !!me.data.value && namesReady.value], ([flow, key, , ready]) => {
  if (!ready) return;
  if (key === null) {
    if (!designer.loaded.value || !designer.server.value.isNew) { designer.load(null, target.value); loadFailed.value = false; }
    return;
  }
  if (!flow || flow.key !== key) return;
  // 網址的模組和流程實際所屬模組不一致（流程代碼全站唯一）：換到正確網址
  if (flow.moduleKey !== moduleKey.value) { void router.replace({ name: 'flow-designer', params: { moduleKey: flow.moduleKey, flowKey: key }, query: route.query }); return; }
  if (designer.loaded.value && designer.server.value.key === key) return;
  loadFailed.value = !designer.load(flow);
}, { immediate: true });

const meta = designer.meta;
/** §10.7：已發布的版本還是關卡格式時，畫面上是後端轉好的圖；發布後才以流程圖保存。 */
const sequenceNotice = computed(() => {
  const f = flowQuery.data.value;
  return f && f.key === flowKey.value && f.definition?.shape === 'sequence' ? f.pendingCount : null;
});

// ---- 存草稿、驗證、發布、捨棄（Task 10）----
let suppressRedirect = false;
/** 新流程第一次存成功後網址換成它的代碼：還是同一條流程，不算換目標。 */
let createdKey: string | null = null;
/** 第幾個對象：換到另一條流程（或模組）就加一。 */
const subject = ref(0);
const toast = useSessionToast();
const actions = useDesignerActions(designer, {
  moduleKey: () => moduleKey.value,
  flows: () => flowsQuery.data.value ?? [],
  reload: async () => (await flowQuery.refetch()).data,
  onCreated: (key) => { createdKey = key; if (!suppressRedirect) void router.replace({ name: 'flow-designer', params: { moduleKey: moduleKey.value, flowKey: key }, query: route.query }); },
  onDeleted: () => back(),
  subject: () => subject.value,
  denied: () => forbidden.value,
  notify: (type, message) => toast({ type, message }),
  late: useLateNotify(() => [['approval-flows', moduleKey.value], ...(flowKey.value === null ? [] : [['approval-flow', flowKey.value]])]),
  t,
});
const confirmDiscard = ref(false);
const listOpen = ref(false);
const confirmDelete = ref(false);
const title = computed(() => {
  if (!designer.loaded.value) return t('approval.designer.graph.title');
  const name = resolveI18n(meta.value?.name, locale.value);
  return name || meta.value?.key || t('approval.designer.graph.titleNew');
});

// ---- 版面：手機（<600）全螢幕對話框、平板（600–1023）右側抽屜、筆電以上右側固定面板（桌機較寬，§10.5）----
const phone = computed(() => $q.screen.lt.sm);
const tablet = computed(() => $q.screen.gt.xs && $q.screen.lt.md);
const docked = computed(() => !phone.value && !tablet.value);
// 手機觸控的按鈕至少 44px，工具列一列放不下，次要操作收進「更多」；滑鼠（含縮窄的桌機視窗）不變
const coarseQuery = typeof window !== 'undefined' && typeof window.matchMedia === 'function' ? window.matchMedia('(pointer: coarse)') : null;
const coarse = ref(!!coarseQuery?.matches);
const onPointerChange = () => { coarse.value = !!coarseQuery?.matches; };
coarseQuery?.addEventListener?.('change', onPointerChange);
onBeforeUnmount(() => coarseQuery?.removeEventListener?.('change', onPointerChange));
const panelWidth = computed(() => ($q.screen.gt.lg ? 440 : 360));
const panelOpen = ref(false);
const showPanel = computed(() => docked.value || panelOpen.value);
const selection = designer.selection;

// ---- 試算（§10.6、J80）：試算模式開著時，右側（手機是整個畫布區）換成試算面板，結果疊在畫布上；結束試算清掉疊圖。
// 手機的面板蓋住畫布，所以可以先收起來（`trialSheet`）看疊圖，用畫布下方的列回到面板或結束。面板開過就一直掛著（v-show），發起人與欄位值才不會因收起而重填。----
const trialOpen = ref(false);
const trialSheet = ref(true);
const trialMounted = ref(false);
const trialOverlay = ref<TrialOverlay | null>(null);
const trialShown = computed(() => trialOpen.value && (!phone.value || trialSheet.value));
function toggleTrial() {
  if (trialOpen.value) { endTrial(); return; }
  trialMounted.value = true;
  trialOpen.value = true;
  trialSheet.value = true;
  panelOpen.value = false;
}
function endTrial() { trialOpen.value = false; trialOverlay.value = null; }

type Point = { x: number; y: number };
const canvas = ref<{ fitAll(): void; focusNode(id: string, rightInset?: number): void; dropAt(x: number, y: number): { position: Point; edgeId: string | null } | null; centerPosition(): Point } | null>(null);

// ---- 結構編輯（fg3e，§10.3）：平板以上、有編輯權才有節點面板、連線、線上「＋」、刪除與整理排版；手機與唯讀不顯示（§10.5、U62）----
const structure = computed(() => canEdit.value && !phone.value);
const approvalLimits = useApprovalLimits(moduleKey);
const edit = useStructureEdit(designer, {
  structure: () => structure.value,
  limits: () => ({ ready: approvalLimits.ready.value, maxStages: approvalLimits.limits.value.maxStages, maxBranches: approvalLimits.limits.value.maxBranches }),
});
function onPaletteDrop(kind: AddKind, x: number, y: number) {
  const hit = canvas.value?.dropAt(x, y);
  if (hit) edit.place(kind, hit.position, hit.edgeId);
}
function onPaletteAdd(kind: AddKind) {
  const at = canvas.value?.centerPosition();
  if (at) edit.place(kind, at, null);
}
async function tidy() {
  edit.tidy();
  await nextTick();
  canvas.value?.fitAll();
}
/**
 * Delete（與 Mac 的 Backspace）刪除選取的節點或線（J75 deleteKeyCode=null，走自己的動作）。
 * 只在焦點在畫布裡或沒有焦點（body）時才刪；屬性面板、工具列、對話框、選單裡的任何控制項（單選、開關、按鈕、下拉）都不攔。
 */
function onKeydown(e: KeyboardEvent) {
  if (e.key !== 'Delete' && e.key !== 'Backspace') return;
  if (!structure.value || !edit.removable.value || e.defaultPrevented || e.isComposing) return;
  const el = e.target instanceof Element ? e.target : null;
  const onCanvas = !el || el === document.body || el === document.documentElement || !!el.closest('[data-testid="de-canvas"]');
  if (!onCanvas || el?.closest('input, textarea, select, [contenteditable="true"]')) return;
  e.preventDefault();
  edit.remove();
}
const vf = computed(() => {
  const state = designer.state.value;
  if (!state) return { nodes: [], edges: [] };
  return toVueFlow(state, { locale: locale.value, t, fields: fields.value, issues: designer.issues.value, selection: selection.value, trial: trialOverlay.value }, { draggable: canEdit.value && !phone.value });
});
/** 手機的首屏只框住拓撲順序的前 3 個節點（J66，使用者 11-16 確認）；平板以上整張圖。 */
const initialNodes = computed(() => (phone.value && designer.state.value ? topoOrder(designer.state.value.definition).slice(0, 3) : undefined));
const canvasId = computed(() => (designer.server.value.isNew ? 'designer-new' : `designer-${designer.server.value.key}`));

async function open(sel: typeof selection.value) {
  designer.select(sel);
  if (trialOpen.value) return; // 試算中右側是試算面板，不開屬性（要改先結束試算）
  if (!docked.value) panelOpen.value = true;
  if (sel.kind === 'node' && tablet.value) { await nextTick(); canvas.value?.focusNode(sel.id, panelWidth.value); }
}
async function pickIssue(sel: typeof selection.value) {
  await open(sel);
  if (sel.kind === 'node') canvas.value?.focusNode(sel.id, tablet.value ? panelWidth.value : 0);
}
// ?node=（px1c）：開啟積木包結果的「到設計器調整」連過來；載入後選到該節點、打開屬性面板，節點不存在（設計者已改過）就忽略
const nodeParam = computed(() => (typeof route.query.node === 'string' && route.query.node ? route.query.node : null));
let appliedNode = '';
watch([() => designer.loaded.value, () => designer.server.value.key, flowKey, nodeParam], async ([loaded, serverKey, key, id]) => {
  if (!loaded || !id || key === null || serverKey !== key || appliedNode === `${key}:${id}`) return;
  appliedNode = `${key}:${id}`;
  if (!designer.state.value?.definition.nodes?.some((n) => n.id === id)) return;
  await nextTick(); // 畫布在載入完成後才掛上
  await pickIssue({ kind: 'node', id });
}, { immediate: true });
const onPaneClick = () => { designer.select(FLOW_SELECTION); if (!docked.value) panelOpen.value = false; };
const openFlowProps = () => { designer.select(FLOW_SELECTION); panelOpen.value = true; };

function back() {
  // `flow` lets the tab return the keyboard focus to this flow's card (it falls back to the add button when the flow was deleted or never saved).
  void router.replace({ path: `/system/dynamic-modules/${moduleKey.value}`, query: { tab: 'approvalFlows', ...(!designer.server.value.isNew && meta.value?.toOptionId != null ? { target: String(meta.value.toOptionId) } : {}), ...(flowKey.value ? { flow: flowKey.value } : {}) } });
}

// ---- 未儲存保護（U52）：站內換頁跳自訂對話框；關分頁、重新整理只有瀏覽器原生提示 ----
const leaving = ref<((go: boolean) => void) | null>(null);
function confirmLeave() {
  // 沒有權限時看不到也存不了，不再問要不要儲存
  if (!designer.dirty.value || forbidden.value) return true;
  return new Promise<boolean>((resolve) => { leaving.value = (go) => { leaving.value = null; resolve(go); }; });
}

// ---- 對話框跟著目前這條流程走（#634）----
watch([flowKey, moduleKey], ([key, mod], [oldKey, oldMod]) => {
  if (oldKey !== null || key !== createdKey || mod !== oldMod) subject.value += 1;
  createdKey = null;
}, { flush: 'sync' });
useDialogScope({ denied: () => flowQuery.losses.value + moduleQuery.losses.value + workflow.losses.value + Number(cannotCreate.value), target: () => subject.value }, () => {
  actions.reset();
  confirmDiscard.value = false;
  confirmDelete.value = false;
  edit.answerFork(null);
  listOpen.value = false;
  panelOpen.value = false;
  endTrial();
  trialMounted.value = false;
  leaving.value?.(false);
});
onBeforeRouteLeave(confirmLeave);
// 同一個路由 record 只換參數（設計頁 A 換到設計頁 B）不會觸發 leave，用同一套確認
onBeforeRouteUpdate(confirmLeave);
/** 「儲存草稿並離開」：存成功才離開；新流程存完不換網址（要走的是使用者原本要去的地方）。 */
async function saveAndLeave() {
  const go = leaving.value;
  if (!go) return;
  suppressRedirect = true;
  const saved = await actions.saveDraft();
  suppressRedirect = false;
  if (saved) go(true);
  else if (actions.conflict.value) go(false); // 409：關掉離開對話框，只留衝突對話框；解決後使用者再離開一次
}
function onBeforeUnload(e: BeforeUnloadEvent) {
  if (!designer.dirty.value) return;
  e.preventDefault();
  e.returnValue = '';
}
onMounted(() => { window.addEventListener('beforeunload', onBeforeUnload); window.addEventListener('keydown', onKeydown); });
onBeforeUnmount(() => { window.removeEventListener('beforeunload', onBeforeUnload); window.removeEventListener('keydown', onKeydown); });
</script>

<template>
  <q-page class="column no-wrap de-page" :style-fn="(offset: number, height: number) => ({ height: `${height - offset}px`, minHeight: 0 })" data-testid="flow-designer">
    <ForbiddenNotice v-if="forbidden" class="q-pa-md" />
    <div v-else-if="notFound" class="q-pa-md column items-start q-gutter-y-md" data-testid="de-not-found">
      <div class="text-h6">{{ t('approval.designer.graph.notFound') }}</div>
      <q-btn flat no-caps icon="arrow_back" :label="t('approval.designer.graph.back')" data-testid="de-back" @click="back" />
    </div>
    <div v-else-if="loadFailed || flowQuery.isError.value || moduleQuery.isError.value || me.isError.value" class="q-pa-md text-negative" data-testid="de-load-failed">
      {{ t('approval.designer.graph.loadFailed') }}
    </div>
    <div v-else-if="workflow.data.value === null" class="q-pa-md text-muted" data-testid="de-no-workflow">{{ t('approval.designer.list.noWorkflow') }}</div>
    <div
      v-else-if="!designer.loaded.value || !moduleQuery.data.value || !workflow.data.value" class="col column no-wrap q-pa-sm" style="gap: 8px"
      role="status" aria-busy="true" :aria-label="t('designer.loading')" data-testid="loading-skeleton"
    >
      <q-skeleton type="rect" height="40px" />
      <q-skeleton type="rect" class="col" height="auto" />
    </div>
    <template v-else>
      <div class="row items-center no-wrap q-pa-xs de-header">
        <q-btn flat dense round icon="arrow_back" :aria-label="t('approval.designer.graph.back')" data-testid="de-back" @click="back" />
        <div class="col q-px-sm ellipsis text-subtitle1" data-testid="de-title">{{ title }}</div>
        <q-badge v-if="designer.dirty.value" color="warning" text-color="dark" class="q-mr-sm" :label="t('approval.designer.graph.unsaved')" data-testid="de-unsaved" />
        <DesignerToolbar
          :readonly="!canEdit" :phone="phone" :compact="tablet" :collapsed="phone && coarse" :show-flow-props="!docked" :undoable="designer.undoable.value" :redoable="designer.redoable.value"
          :list-open="listOpen" :trial-open="trialOpen" :dirty="designer.dirty.value" :busy="actions.busy.value" :error-count="actions.errorCount.value"
          :can-discard="designer.server.value.published && designer.server.value.hasDraft" :can-delete="!designer.server.value.isNew && !designer.server.value.published"
          :structure="structure" :removable="edit.removable.value"
          @fit="canvas?.fitAll()" @flow-props="openFlowProps" @undo="designer.undo()" @redo="designer.redo()"
          @validate="actions.validate()" @save="actions.saveDraft()" @publish="actions.requestPublish()" @issues="actions.issuesOpen.value = true" @node-list="listOpen = !listOpen" @trial="toggleTrial"
          @discard="confirmDiscard = true" @delete-flow="confirmDelete = true" @relayout="tidy" @remove="edit.remove()"
        />
      </div>
      <q-banner v-if="sequenceNotice !== null" dense class="bg-info-soft" data-testid="de-sequence-notice">{{ sequenceNotice > 0 ? t('approval.designer.graph.sequenceNotice', { n: sequenceNotice }) : t('approval.designer.graph.sequenceNoticeNone') }}</q-banner>
      <q-banner v-if="!canEdit" dense class="bg-info-soft" data-testid="de-readonly">{{ t('approval.designer.graph.readonlyBanner') }}</q-banner>

      <DesignerNodeList v-if="listOpen" :designer="designer" :selection="selection" @pick="(id: string) => pickIssue({ kind: 'node', id })" @close="listOpen = false" />
      <DesignerIssues v-if="actions.issuesOpen.value" :designer="designer" @pick="pickIssue" @close="actions.issuesOpen.value = false" />
      <div class="col row no-wrap de-body">
        <DesignerPalette v-if="structure" :kinds="edit.paletteItems.value" :compact="tablet" @drop="onPaletteDrop" @add="onPaletteAdd" />
        <div class="col de-canvas-wrap">
          <DesignerCanvas
            ref="canvas" :canvas-id="canvasId" :nodes="vf.nodes" :edges="vf.edges" :draggable="canEdit && !phone" :initial-nodes="initialNodes"
            :can-connect="edit.connectable" :insert-kinds="edit.insertItems.value"
            @node-open="(id: string) => open({ kind: 'node', id })" @edge-open="(id: string) => open({ kind: 'edge', id })" @pane-click="onPaneClick"
            @node-move="(id: string, to: { x: number; y: number }) => designer.move(id, to)"
            @connect="edit.link" @edge-insert="edit.insert"
          />
          <aside v-if="tablet && panelOpen && !trialOpen" class="de-drawer" :style="{ width: `${panelWidth}px` }" data-testid="de-drawer">
            <DesignerPropertyPanel :designer="designer" :selection="selection" :module="moduleQuery.data.value!" :workflow="workflow.data.value!" closable @close="panelOpen = false" />
          </aside>
        </div>
        <aside v-if="docked" v-show="!trialOpen" class="de-dock" :style="{ width: `${panelWidth}px` }" data-testid="de-dock">
          <DesignerPropertyPanel :designer="designer" :selection="selection" :module="moduleQuery.data.value!" :workflow="workflow.data.value!" :closable="false" />
        </aside>
        <aside
          v-if="trialMounted" v-show="trialShown" :class="docked ? 'de-trial-docked' : tablet ? 'de-drawer' : 'de-trial-phone'"
          :style="phone ? undefined : { width: `${panelWidth}px` }" data-testid="de-trial-aside"
        >
          <DesignerTrialPanel
            :designer="designer" :module="moduleQuery.data.value!" :flows="flowsQuery.data.value ?? []" :phone="phone" :open="trialOpen"
            @overlay="(o: TrialOverlay | null) => (trialOverlay = o)" @close="endTrial" @show-on-canvas="trialSheet = false"
          />
        </aside>
        <div v-if="phone && trialOpen && !trialSheet" class="de-trial-bar row items-center no-wrap q-pa-xs q-gutter-x-xs" data-testid="de-trial-bar">
          <div class="col text-caption">{{ t('approval.designer.trialPanel.bar') }}</div>
          <q-btn flat dense no-caps color="primary" :label="t('approval.designer.trialPanel.backToTrial')" data-testid="de-trial-back" @click="trialSheet = true" />
          <q-btn flat dense no-caps :label="t('approval.designer.trialPanel.close')" data-testid="de-trial-end" @click="endTrial" />
        </div>
      </div>

      <q-dialog :model-value="phone && showPanel && !trialOpen" maximized @update:model-value="panelOpen = false">
        <q-card class="column no-wrap" data-testid="de-phone-panel">
          <DesignerPropertyPanel :designer="designer" :selection="selection" :module="moduleQuery.data.value!" :workflow="workflow.data.value!" closable @close="panelOpen = false" />
        </q-card>
      </q-dialog>
    </template>

    <PublishDialog :info="actions.publishInfo.value" :busy="actions.busy.value" @confirm="actions.confirmPublish()" @cancel="actions.cancelPublish()" />
    <DraftConflictDialog :conflict="actions.conflict.value" :busy="actions.busy.value" @resolve="actions.resolveConflict" />
    <q-dialog v-model="confirmDiscard" aria-labelledby="de-discard-title">
      <q-card style="min-width: min(420px, 92vw)" data-testid="discard-dialog">
        <q-card-section id="de-discard-title" class="text-h6 q-pb-none">{{ t('approval.designer.graph.discard') }}</q-card-section>
        <q-card-section>{{ t('approval.designer.graph.discardConfirm') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat no-caps :label="t('approval.designer.graph.cancel')" data-testid="discard-cancel" />
          <q-btn v-close-popup color="negative" unelevated no-caps :label="t('approval.designer.graph.discard')" data-testid="discard-confirm" @click="actions.discard()" />
        </q-card-actions>
      </q-card>
    </q-dialog>
    <q-dialog v-model="confirmDelete" aria-labelledby="de-delete-title">
      <q-card style="min-width: min(420px, 92vw)" data-testid="delete-dialog">
        <q-card-section id="de-delete-title" class="text-h6 q-pb-none">{{ t('approval.designer.graph.deleteFlow') }}</q-card-section>
        <q-card-section>{{ title }}</q-card-section>
        <q-card-actions align="right">
          <q-btn v-close-popup flat no-caps :label="t('approval.designer.graph.cancel')" />
          <q-btn v-close-popup color="negative" unelevated no-caps :label="t('approval.designer.graph.deleteFlow')" data-testid="delete-confirm" @click="actions.deleteFlow()" />
        </q-card-actions>
      </q-card>
    </q-dialog>
    <q-dialog :model-value="edit.askFork.value !== null" aria-labelledby="de-fork-title" @update:model-value="(v: boolean) => { if (!v) edit.answerFork(null); }">
      <q-card style="min-width: min(420px, 92vw)" data-testid="fork-dialog">
        <q-card-section id="de-fork-title" class="text-h6 q-pb-none">{{ t('approval.designer.graph.removeForkTitle') }}</q-card-section>
        <q-card-section>{{ t('approval.designer.graph.removeForkBody') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn flat no-caps :label="t('approval.designer.graph.cancel')" data-testid="fork-cancel" @click="edit.answerFork(null)" />
          <q-btn flat no-caps :label="t('approval.designer.graph.removeForkOnly')" data-testid="fork-only" @click="edit.answerFork(false)" />
          <q-btn color="negative" unelevated no-caps :label="t('approval.designer.graph.removeForkWithJoin')" data-testid="fork-with-join" @click="edit.answerFork(true)" />
        </q-card-actions>
      </q-card>
    </q-dialog>
    <q-dialog :model-value="leaving !== null" persistent aria-labelledby="de-leave-title">
      <q-card>
        <q-card-section id="de-leave-title" class="text-h6 q-pb-none">{{ t('approval.designer.graph.leaveTitle') }}</q-card-section>
        <q-card-section>{{ t('approval.designer.graph.leaveBody') }}</q-card-section>
        <q-card-actions align="right">
          <q-btn flat no-caps :label="t('approval.designer.graph.leaveCancel')" data-testid="de-leave-cancel" @click="leaving?.(false)" />
          <q-btn flat no-caps color="negative" :label="t('approval.designer.graph.leaveDiscard')" data-testid="de-leave-discard" @click="leaving?.(true)" />
          <q-btn v-if="canEdit" color="primary" unelevated no-caps :loading="actions.busy.value" :label="t('approval.designer.graph.leaveSave')" data-testid="de-leave-save" @click="saveAndLeave" />
        </q-card-actions>
      </q-card>
    </q-dialog>
  </q-page>
</template>

<style scoped>
.de-page { overflow: hidden; }
.de-header { border-bottom: 1px solid var(--t-border); }
.de-body { position: relative; min-height: 0; }
.de-canvas-wrap { position: relative; min-width: 0; min-height: 0; }
.de-dock { flex: none; border-left: 1px solid var(--t-border); background: var(--t-panel); min-height: 0; overflow: hidden; }
.de-trial-docked { flex: none; border-left: 1px solid var(--t-border); background: var(--t-panel); min-height: 0; overflow: hidden; }
.de-trial-phone { position: absolute; inset: 0; z-index: 6; background: var(--t-panel); overflow: hidden; }
.de-trial-bar {
  position: absolute; left: 0; right: 0; bottom: 0; z-index: 6; background: var(--t-panel); border-top: 1px solid var(--t-border);
}
.de-drawer {
  position: absolute; top: 0; right: 0; bottom: 0; max-width: 100%; z-index: 6; background: var(--t-panel);
  border-left: 1px solid var(--t-border); overflow: hidden;
}
</style>
