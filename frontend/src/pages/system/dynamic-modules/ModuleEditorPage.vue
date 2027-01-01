<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query';
import { useQuasar } from 'quasar';
import { computed, nextTick, onBeforeUnmount, ref, watch, type Ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute, useRouter } from 'vue-router';
import { enqueueModuleSave } from 'src/application/dynamic/module-save-queue';
import { refreshAfterDelete, useDesignerMutation, useModuleDetail } from 'src/application/dynamic/queries/modules-queries';
import { useMe } from 'src/application/dynamic/queries/permissions-queries';
import { useEffectivePolicies } from 'src/application/dynamic/queries/policies-queries';
import { useEntities } from 'src/application/dynamic/queries/relation-queries';
import { compactI18n, resolveI18n, sameI18n } from 'src/domain/dynamic/i18n-text';
import { duplicateModuleName } from 'src/domain/dynamic/module-name';
import { joinList } from 'src/i18n/translate';
import type { DeleteTargetRef, DesignerBlock, DesignerField, I18nText, Locale, ModuleDetail } from 'src/domain/dynamic/types';
import { errorFor, leftoverMessages, notifyApiError } from 'src/presentation/dynamic/designer/api-error';
import { useLeaveNotify, type Trip } from 'src/presentation/dynamic/use-leave-notify';
import DeleteDialog from 'src/presentation/dynamic/designer/DeleteDialog.vue';
import FieldEditorDialog from 'src/presentation/dynamic/designer/FieldEditorDialog.vue';
import I18nTextInput from 'src/presentation/dynamic/designer/I18nTextInput.vue';
import IconSelect, { MODULE_ICONS } from 'src/presentation/dynamic/designer/IconSelect.vue';
import SubjectSettings from 'src/presentation/dynamic/designer/SubjectSettings.vue';
import ShowCodesToggle from 'src/presentation/dynamic/designer/ShowCodesToggle.vue';
import ChecksTab from 'src/presentation/dynamic/checks/ChecksTab.vue';
import EventsTab from 'src/presentation/dynamic/events/EventsTab.vue';
import LedgerTab from 'src/presentation/dynamic/ledger/LedgerTab.vue';
import RulesTab from 'src/presentation/dynamic/rules/RulesTab.vue';
import TaskRulesTab from 'src/presentation/dynamic/tasks/TaskRulesTab.vue';
import ExportNameFillDialog from 'src/presentation/dynamic/upgrade/ExportNameFillDialog.vue';
import ModulePoliciesTab from 'src/presentation/policies/ModulePoliciesTab.vue';
import PreviewTab from 'src/presentation/dynamic/designer/PreviewTab.vue';
import PermissionsTab from 'src/presentation/dynamic/permissions/PermissionsTab.vue';
import PrintTab from 'src/presentation/dynamic/print/PrintTab.vue';
import ApprovalFlowsTab from 'src/presentation/dynamic/approval-designer/ApprovalFlowsTab.vue';
import WorkflowTab from 'src/presentation/dynamic/workflow/WorkflowTab.vue';
import { dynamicApi, type ModulePatch, type ExportNameFillGroup } from 'src/services/api/dynamic-api';
import RowActionMenu, { type RowAction } from 'src/components/framework/RowActionMenu.vue';
import ForbiddenNotice from 'src/components/framework/ForbiddenNotice.vue';
import { useDialogScope } from 'src/components/framework/useDialogScope';
import SelectNoOption from 'src/components/framework/SelectNoOption.vue';
import { useSelectFilter } from 'src/components/framework/useSelectFilter';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { useSameSession, useSessionNotify, useSessionToast } from 'src/stores/session-notices';
import { saveBlob } from 'src/services/file/save-blob';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { useIdentityStore } from 'src/stores/use-identity-store';

const { t, locale } = useI18n();
const codes = useDesignerCodesStore();
const $q = useQuasar();
const toast = useSessionToast();
const route = useRoute();
const router = useRouter();
const qc = useQueryClient();
const { data: useMeData } = useMe();
const moduleKey = computed(() => String(route.params.moduleKey));
// Detail and extension modules have no workflow, so no approval flows either.
const hasApprovalFlows = computed(() => !!mod.value && !mod.value.detailOf && mod.value.kind !== 'extension');
// The state machine tab sends the target state to focus; reset first so asking for the same state again re-triggers the highlight.
const flowsTarget = ref<number | null>(null);
// Only the state machine tab's button asks the flows tab to open the new-flow page for an empty target; an address's ?target= only highlights.
const flowsCreate = ref(false);
async function openFlows(toOptionId: number, create = false) {
  flowsTarget.value = null;
  flowsCreate.value = create;
  tab.value = 'approvalFlows';
  // Record the tab in the address so browser back from the new-flow page returns here, not to the default tab.
  if (create && route.query.tab !== 'approvalFlows') await router.replace({ query: { ...route.query, tab: 'approvalFlows' } });
  await nextTick();
  flowsTarget.value = toOptionId;
}
const tab = ref<'fields' | 'rules' | 'taskRules' | 'policies' | 'workflow' | 'approvalFlows' | 'events' | 'checks' | 'ledger' | 'print' | 'permissions' | 'preview'>('fields');
// 連動事件、跨記錄驗證、分錄都是設計器端點（DYN00000）：沒有設計器讀取權限就不放入口
const showEventsLedger = computed(() => !!useMeData.value?.designer.read);
const query = useModuleDetail(moduleKey);
const mod = computed(() => query.data.value);
// 複製記錄（s4p2 K-04）是積木包設定：只唯讀顯示，要改照匯出改檔再匯入
const copySettingText = computed(() => {
  const copy = mod.value?.copy;
  if (!copy?.enabled) return '';
  const fields = mod.value?.blocks.flatMap((b) => b.fields) ?? [];
  const names = copy.resetFieldIds.map((id) => resolveI18n(fields.find((f) => f.id === id)?.label, locale.value) || `#${id}`);
  return names.length ? t('designer.packageSettings.copyReset', { fields: joinList(names, locale.value) }) : t('designer.packageSettings.copy');
});
// 流程圖設計頁的返回鈕帶 ?tab=approvalFlows&target=<狀態選項代號>：切到「簽核流程」分頁並聚焦那個目標狀態
const flowsFocusFlow = computed(() => (route.query.tab === 'approvalFlows' && typeof route.query.flow === 'string' ? route.query.flow : null));
watch([() => route.query.tab, () => route.query.target, hasApprovalFlows], ([q, target, ok]) => {
  if (q !== 'approvalFlows' || !ok) return;
  const id = target ? Number(target) : NaN;
  if (Number.isFinite(id)) void openFlows(id);
  else tab.value = 'approvalFlows';
}, { immediate: true });
// 規則自動暫停的通知連結帶 ?tab=taskRules&rule=<規則代碼>：切到任務規則分頁並捲到那條規則（維運設計 §17.2.5）
const focusRule = computed(() => (route.query.tab === 'taskRules' && typeof route.query.rule === 'string' ? route.query.rule : null));
watch([() => route.query.tab, mod], ([q, m]) => {
  if (q === 'taskRules' && m && !m.detailOf) tab.value = 'taskRules';
}, { immediate: true });
const forbidden = computed(() => isForbidden(query.error.value));
const notFound = computed(() => (query.error.value as ApiError | null)?.status === 404);

let alive = true;
onBeforeUnmount(() => { alive = false; });
const exporting = ref(false);
async function exportTemplate() {
  exporting.value = true;
  const label = leftLabel();
  const trip = watchLeave(() => alive);
  try {
    const key = moduleKey.value;
    const { blob, fileName, warningCount } = await dynamicApi.exportTemplate(key);
    if (!sameSession()) return; // 上一次登入取得的檔案不下載（#623）；同一次登入內離開頁面照樣下載
    saveBlob(blob, fileName);
    if (warningCount > 0 && await trip.where() !== 'ended') await showNameFills(key, trip, label);
  } catch (e) {
    const place = await trip.where();
    if (place === 'left') trip.notifyLeft('negative', t('designer.leftExportFailed', label), leftoverMessages(e as ApiError, []));
    else if (place === 'here') fail(e);
  } finally {
    trip.stop();
    exporting.value = false;
  }
}

// 缺繁中而補值的名稱（#190）；其他範本警告照舊只寫在檔案裡。檔案已經下載：清單取不到只提示，不當成匯出失敗
const nameFills = ref<ExportNameFillGroup[]>([]);
async function showNameFills(key: string, trip: Trip, label: { name: string }) {
  try {
    const fills = (await dynamicApi.getTemplateExportWarnings(key)).nameFills;
    const place = await trip.where();
    if (place === 'here') nameFills.value = fills;
    else if (place === 'left' && fills.length) trip.notifyLeft('warning', t('apps.exportFill.title'), [label.name, ...fills.flatMap((f) => f.names)]);
  } catch (e) {
    const message = t('apps.exportFill.loadFailed', { message: (e as ApiError).message });
    const place = await trip.where();
    if (place === 'left') trip.notifyLeft('warning', message, [label.name]);
    else if (place === 'here') toast({ type: 'warning', message });
  }
}

const fail = (e: unknown, shown: string[] = []) => {
  if ((e as ApiError).code === 'timeout') return; // 只有模組設定存檔有逾時，另有「不確定是否已存好」的通知
  notifyApiError(toast, e as ApiError, shown, t('designer.saveFailed'));
};
const mutation = <V, R>(fn: (v: V) => Promise<R>) => useDesignerMutation(fn, () => moduleKey.value);
// ---- 送出途中離開（#612）：結果改用通知說是哪個模組，不動目前畫面的欄位、對話框與路由 ----
const { watchLeave, openResult } = useLeaveNotify(() => [['module', moduleKey.value]]);
const sameSession = useSameSession();
const notifyKept = useSessionNotify();
const leftLabel = () => ({ name: mod.value ? resolveI18n(mod.value.name, locale.value) : moduleKey.value });
const leftFailed = (trip: Trip, label: { name: string }, e: unknown) => trip.notifyLeft('negative', t('designer.leftFailed', label), leftoverMessages(e as ApiError, []));
async function submitChange(run: () => Promise<unknown>, onError: (e: unknown) => void, onSaved?: () => void, owns?: () => boolean) {
  const label = leftLabel();
  const trip = watchLeave(owns);
  try {
    await run();
    const place = await trip.where();
    if (place === 'left') trip.notifyLeft('positive', t('designer.leftSaved', label));
    else if (place === 'here') onSaved?.();
  } catch (e) {
    const place = await trip.where();
    if (place === 'left') leftFailed(trip, label, e);
    else if (place === 'here') onError(e);
  } finally {
    trip.stop();
  }
}

// ---- delete (module / block / field) ----
// 沒有對應的設計器權限（Add／Edit／Delete）就不顯示入口（後端仍會擋，這裡只是不放一個按了只會 403 的按鈕）
const canAdd = computed(() => !!useMeData.value?.designer.add);
const canDelete = computed(() => !!useMeData.value?.designer.delete);
const canEditDesign = computed(() => !!useMeData.value?.designer.edit);
const deleteDialog = ref(false);
const deleteTarget = ref<DeleteTargetRef | null>(null);
const deleteName = ref('');
function askDelete(target: DeleteTargetRef, name: string) {
  deleteTarget.value = target;
  deleteName.value = name;
  deleteDialog.value = true;
}
async function onDeleted() {
  const target = deleteTarget.value;
  if (!target) return;
  const label = { name: deleteName.value };
  const trip = watchLeave(undefined, { deletes: true });
  await refreshAfterDelete(qc, target);
  // 清單重抓期間自己走掉的，不再帶去模組清單
  if (target.kind === 'module' && await trip.where() === 'here') {
    await openResult(trip, '/system/dynamic-modules', t('designer.modules'), () => trip.notifyLeft('positive', t('designer.delete.leftDone', label)));
  }
  trip.stop();
}

// ---- blocks ----
const selectedBlockId = ref<number | null>(null);
watch(mod, (m) => {
  if (m && !m.blocks.some((b) => b.id === selectedBlockId.value)) selectedBlockId.value = m.blocks[0]?.id ?? null;
}, { immediate: true });
const block = computed(() => mod.value?.blocks.find((b) => b.id === selectedBlockId.value));

const blockDialog = ref(false);
const blockForm = ref<{ id?: number; label: I18nText; collapsed: boolean; columns: number }>({ label: {}, collapsed: false, columns: 4 });
const blockError = ref<ApiError | null>(null);
// 欄數選項到 max(上限 form.maxColumns, 開啟對話框時的欄數)：調低上限後既有區塊仍看得到原值、改小後儲存前還能改回；生效值未回來時只列到原值。
// 新增區塊不送欄數（後端依政策決定），columns 的 4 只是新增模式的佔位
const policies = useEffectivePolicies(moduleKey);
const openedColumns = ref(4);
const columnOptions = computed(() => {
  const max = policies.data.value?.values['form.maxColumns'] as number | undefined;
  const n = Math.max(max ?? 0, openedColumns.value);
  return Array.from({ length: n }, (_, i) => ({ label: String(i + 1), value: i + 1 }));
});
// 開啟區塊對話框時的標籤（獨立副本）：必填語系增加後，只改欄數或收合的既有區塊不要求補語系；新增區塊不傳
const originalBlockLabel = ref<I18nText | undefined>();
const blockInput = ref<{ validate(): Promise<boolean> } | null>(null);
const addBlock = mutation((v: { key: string; label: I18nText }) => dynamicApi.addBlock(v.key, v.label));
const updateBlock = mutation((v: { id: number; label: I18nText; collapsed: boolean; columns: number }) =>
  dynamicApi.updateBlock(v.id, { label: v.label, collapsed: v.collapsed, columns: v.columns }));

// 每開一次框是一個新的序號：上一個框的結果不能關掉或改到現在這個
const blockSeq = ref(0);
const sendingBlock = ref(0);
function openBlock(b?: DesignerBlock) {
  blockSeq.value++;
  blockForm.value = b ? { id: b.id, label: { ...b.label }, collapsed: b.collapsed, columns: b.columns } : { label: {}, collapsed: false, columns: 4 };
  originalBlockLabel.value = b ? { ...b.label } : undefined;
  openedColumns.value = blockForm.value.columns;
  blockError.value = null;
  blockDialog.value = true;
}
async function submitBlock() {
  const seq = blockSeq.value;
  const owns = () => blockDialog.value && seq === blockSeq.value;
  const key = moduleKey.value;
  // 同一個框送出中就不再送；檢查是非同步的，連按兩下會在檢查後才走到這裡
  if (!(await blockInput.value?.validate()) || !owns() || sendingBlock.value === seq) return;
  const { id, label, collapsed, columns } = blockForm.value;
  sendingBlock.value = seq;
  await submitChange(
    () => (id === undefined ? addBlock.mutateAsync({ key, label }) : updateBlock.mutateAsync({ id, label, collapsed, columns })),
    (e) => { blockError.value = e as ApiError; fail(e, ['Label']); },
    () => { blockDialog.value = false; },
    owns,
  );
  if (sendingBlock.value === seq) sendingBlock.value = 0;
}
// 對話框開著就換到另一個模組：收掉，不讓它存到、刪到別的模組上

// ---- fields ----
const typeLabel = (f: DesignerField) => t(`designer.types.${f.type}`);
const setStatus = mutation((v: { id: number; status: 'active' | 'inactive' }) => dynamicApi.setFieldStatus(v.id, v.status));
const reorder = mutation((v: { blockId: number; ids: number[] }) => dynamicApi.reorderFields(v.blockId, v.ids));
function move(index: number, delta: -1 | 1) {
  const b = block.value;
  if (!b) return;
  const ids = b.fields.map((f) => f.id);
  [ids[index], ids[index + delta]] = [ids[index + delta]!, ids[index]!];
  void submitChange(() => reorder.mutateAsync({ blockId: b.id, ids }), fail);
}
const changeStatus = (id: number, status: 'active' | 'inactive') => void submitChange(() => setStatus.mutateAsync({ id, status }), fail);
/** 手機寬度「⋮」選單的內容；一項都沒有時整顆不顯示。 */
function rowActions(f: DesignerField, i: number): RowAction[] {
  const actions: RowAction[] = [];
  if (canEditDesign.value) {
    actions.push(
      { label: t('designer.moveUp'), disable: i === 0, run: () => move(i, -1) },
      { label: t('designer.moveDown'), disable: i === block.value!.fields.length - 1, run: () => move(i, 1) },
      f.status === 'Active'
        ? { label: t('designer.deactivate'), negative: true, run: () => changeStatus(f.id, 'inactive') }
        : { label: t('designer.reactivate'), run: () => changeStatus(f.id, 'active') },
    );
  }
  if (canDelete.value && f.status === 'Inactive') {
    actions.push({ label: t('designer.delete.action'), negative: true, testid: `delete-field-${f.id}`, run: () => askDelete({ kind: 'field', id: f.id }, resolveI18n(f.label, locale.value)) });
  }
  return actions;
}

const fieldDialog = ref(false);
const editingFieldId = ref<number | null>(null);
// 換模組而元件沿用，或這個模組的設計被拒：上一個畫面開著的對話框都收掉（#634）
useDialogScope({ denied: () => forbidden.value, target: () => moduleKey.value }, () => {
  blockDialog.value = false;
  deleteDialog.value = false;
  deleteTarget.value = null;
  fieldDialog.value = false;
  editingFieldId.value = null;
  nameFills.value = [];
});
const editingField = computed(() => block.value?.fields.find((f) => f.id === editingFieldId.value));
function openField(f?: DesignerField) {
  editingFieldId.value = f?.id ?? null;
  fieldDialog.value = true;
}
function onCreated(f: DesignerField) {
  if (f.type === 'enum' || f.type === 'multienum') {
    editingFieldId.value = f.id; // R24b: stay open in edit mode so options can be added
    toast({ type: 'info', message: t('designer.optionsAfterCreate') });
  } else {
    fieldDialog.value = false;
  }
}

// ---- extension host ----
const isExtension = computed(() => mod.value?.kind === 'extension');
const entities = useEntities();
const hostName = computed(() => {
  const key = mod.value?.hostEntityKey;
  const e = entities.data.value?.find((x) => x.key === key);
  return e ? resolveI18n(e.name, locale.value) : (key ?? '');
});

// ---- title field ----
const titleOptions = computed(() =>
  (mod.value?.blocks ?? []).flatMap((b) => b.fields)
    .filter((f) => (f.type === 'text' || f.type === 'autonumber') && f.status === 'Active')
    .map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));
const titleSel = useSelectFilter(titleOptions);
const titleError = ref<ApiError | null>(null);
// ---- module settings: each save sends only what changed (PATCH); saves of one module go one at a time, across page visits ----
type ModuleSave = { key: string; patch: ModulePatch; userId: string; done: boolean };
const identity = useIdentityStore();
// 本頁排隊中、送出中，以及已成功但模組還沒重抓回來的存檔，依送出順序；只用來判斷「值有沒有變」，不拿來組請求
let saves: ModuleSave[] = [];
/** 疊上暫存值；清除（null）在模組資料裡就是沒有這個值。 */
const overlay = (base: ModuleDetail, list: ModuleSave[]): ModuleDetail => list.reduce(
  (m, s) => ({ ...m, ...Object.fromEntries(Object.entries(s.patch).map(([k, v]) => [k, v ?? undefined])) }), base);
const latest = () => overlay(mod.value!, saves.filter((s) => s.key === moduleKey.value));
/** 回 false：提交時的那次登入已經結束（同一個帳號重新登入也算，#623），不送（否則會用現在這個人的身分寫入）。 */
async function putModule(save: ModuleSave): Promise<boolean> {
  if (!sameSession() || identity.userId !== save.userId) {
    saves = saves.filter((s) => s !== save);
    return false;
  }
  try {
    await dynamicApi.patchModule(save.key, save.patch);
  } catch (e) {
    saves = saves.filter((s) => s !== save); // 沒存成功的值不算已知的值
    throw e;
  }
  save.done = true;
  return true;
}
/** 逾時不知道伺服器存了沒：不重送，重抓讓畫面以伺服器為準（名稱打過的字照失敗分支留在欄位上）。 */
async function reloadAfterTimeout(key: string, left: { name: string } | null, afterReload?: () => void) {
  const notice = {
    type: 'warning', message: t('designer.saveUncertain'), multiLine: true,
    attrs: { 'data-testid': 'module-save-uncertain' },
  };
  // 已經離開的那次：說是哪個模組，留到使用者按掉
  if (left) notifyKept({ ...notice, caption: left.name });
  else toast({ ...notice, timeout: 10000 });
  await qc.invalidateQueries({ queryKey: ['module', key] });
  if (alive && key === moduleKey.value) afterReload?.();
}
// The menu shows the icon, so module updates also refresh it.
const updateModule = useDesignerMutation((v: { key: string; sent: Promise<void> }) => v.sent, (v) => v.key, ['menu']);
// 成功與失敗接在存檔本身上，不用 mutate 的回呼：緊接著下一次存檔時它會被略過；mutation 只負責成功後的查詢失效
function saveModule(patch: ModulePatch, onError: (e: unknown) => void, onSaved?: () => void, afterTimeoutReload?: () => void) {
  const save: ModuleSave = { key: moduleKey.value, patch, userId: identity.userId, done: false };
  saves.push(save);
  // 離頁後排隊中的照樣送完
  const sent = enqueueModuleSave(qc, save.key, () => putModule(save));
  // 離頁後欄位已經不在，錯誤全部改用通知
  const label = leftLabel();
  const trip = watchLeave(() => alive);
  void sent.then((ok) => {
    // 離開欄位就自動存，成功不另外說，換了頁也一樣
    if (ok && sameSession()) onSaved?.();
  }).catch(async (e: unknown) => {
    const place = await trip.where();
    if (place === 'ended') return;
    const timeout = (e as ApiError).code === 'timeout';
    if (timeout) void reloadAfterTimeout(save.key, place === 'left' ? label : null, afterTimeoutReload);
    if (place === 'here') onError(e);
    else if (!timeout) leftFailed(trip, label, e);
  }).finally(trip.stop);
  // 沒送出的（登入已結束）不算成功，這次登入的查詢不用重抓
  const applied = sent.then((ok) => { if (!ok) throw new Error('not sent'); });
  updateModule.mutateAsync({ key: save.key, sent: applied }).catch(() => {});
}
/**
 * 有自己輸入草稿的設定（分區、標題樣板）。正在輸入、還沒離開欄位送出的草稿，重抓不蓋掉；其餘跟著伺服器值。
 * 伺服器值沒變時重抓不會帶動草稿，逾時後要用 `restoreUnlessEdited` 設回去。
 * 打字後又改回伺服器的值不算草稿：離開欄位不觸發 change，不這樣判斷會一直擋住之後的重抓（#162 複審）。
 */
function settingDraft<T>(server: () => unknown, copy: () => T, same: (a: T, b: T) => boolean = (a, b) => JSON.stringify(a) === JSON.stringify(b)) {
  const value = ref(copy()) as Ref<T>;
  let edits = 0; // 使用者改過幾次
  let submittedAt = 0; // 最後一次送出（或確定不用送）時的 edits；兩者不同＝正在輸入
  const restore = () => { value.value = copy(); submittedAt = edits; };
  watch([() => mod.value?.key, server], ([key], [oldKey]) => { if (key !== oldKey || edits === submittedAt) restore(); });
  return {
    value,
    edit(next: T) { edits += 1; value.value = next; if (same(next, copy())) submittedAt = edits; },
    /** 收下整理過的草稿準備送出；回傳這時的修改序號。 */
    submit(next: T) { value.value = next; submittedAt = edits; return edits; },
    /** 送出（序號 `since`）之後沒再改過，才設回伺服器值。 */
    restoreUnlessEdited(since: number) { if (edits === since) restore(); },
  };
}
// ---- name: saved on leaving the field; a duplicate only warns, it never blocks the save ----
const nameDraft = ref<I18nText>({});
const nameDirty = new Set<Locale>(); // 打過、還沒離開欄位送出的語系：重抓時不動
let draftKey = '';
function editName(next: I18nText) {
  for (const l of Object.keys({ ...nameDraft.value, ...next }) as Locale[]) if (next[l] !== nameDraft.value[l]) nameDirty.add(l);
  nameDraft.value = next;
}
watch([mod, () => query.dataUpdatedAt.value], () => {
  // 重抓回來後以伺服器為準，別處的修改不被這裡存過的舊值蓋掉
  saves = saves.filter((s) => !s.done);
  const m = mod.value;
  if (!m) return;
  if (draftKey !== m.key) { draftKey = m.key; nameDirty.clear(); nameDraft.value = {}; }
  const next = latest().name;
  const draft: I18nText = { ...nameDraft.value };
  for (const l of Object.keys({ ...draft, ...next }) as Locale[]) {
    if (nameDirty.has(l)) continue;
    if (next[l] === undefined) delete draft[l];
    else draft[l] = next[l];
  }
  nameDraft.value = draft;
}, { immediate: true });
const nameInput = ref<{ validate(): Promise<boolean> } | null>(null);
const nameError = ref<ApiError | null>(null);
let nameSeq = 0; // 只有最新一次名稱提交的結果能動欄位錯誤
async function warnIfDuplicate(seq: number, key: string, name: I18nText, lang: string) {
  // 名稱存好後直接向伺服器要清單（快取可能是舊的）；要不到只是少一則提醒
  const list = await dynamicApi.getModules().catch(() => []);
  if (seq !== nameSeq) return; // 之後又改了名，這次的名稱已不是現在的名稱
  const duplicate = duplicateModuleName(list.filter((m) => m.key !== key), name, lang);
  if (!duplicate) return;
  // 走登入綁定的通知：等清單的時候登出或換了人就不顯示
  notifyKept({
    type: 'warning', message: t('designer.duplicateName', { name: duplicate }), timeout: 10000, closeBtn: false, multiLine: true,
    attrs: { 'data-testid': 'module-name-duplicate-hint' },
  });
}
async function saveName() {
  nameError.value = null;
  await nextTick(); // 驗證讀的是輸入框畫面上的值，先等它更新
  if (!(await nameInput.value?.validate())) return;
  const submitted = [...nameDirty];
  nameDirty.clear();
  const name = compactI18n(nameDraft.value) ?? {};
  nameDraft.value = { ...name };
  if (sameI18n(name, latest().name)) return;
  const seq = ++nameSeq;
  const key = moduleKey.value;
  const lang = locale.value;
  saveModule({ name }, (e) => {
    if (seq === nameSeq) {
      nameError.value = e as ApiError;
      submitted.forEach((l) => nameDirty.add(l)); // 沒存進去，打過的字留在欄位上
    }
    fail(e, ['name']);
  }, () => {
    if (seq === nameSeq) nameError.value = null;
    void warnIfDuplicate(seq, key, name, lang);
  });
}
function setTitle(id: number) {
  titleError.value = null;
  saveModule({ titleFieldId: id }, (e) => { titleError.value = e as ApiError; fail(e, ['titleFieldId']); });
}
// ---- title template: field ids in braces, like formulas; the preview shows labels ----
const TEMPLATE_TYPES = new Set(['text', 'email', 'phone', 'url', 'autonumber', 'date', 'enum']);
const templateFields = computed(() => (mod.value?.blocks ?? []).flatMap((b) => b.fields).filter((f) => f.status === 'Active'));
const templateInsertOptions = computed(() => templateFields.value.filter((f) => TEMPLATE_TYPES.has(f.type))
  .map((f) => ({ value: f.id, label: resolveI18n(f.label, locale.value) })));
const templateInsertSel = useSelectFilter(templateInsertOptions);
const templateSetting = settingDraft(() => mod.value?.titleTemplate, () => mod.value?.titleTemplate ?? '');
const templateDraft = templateSetting.value;
const templateError = ref<ApiError | null>(null);
const templatePreview = computed(() => templateDraft.value.trim()
  && templateDraft.value.replace(/\{\s*(\d+)\s*\}/g, (all, id: string) => {
    const f = templateFields.value.find((x) => x.id === Number(id));
    return f ? resolveI18n(f.label, locale.value) : all;
  }).trim());
function saveTemplate() {
  const titleTemplate = templateDraft.value.trim() || null;
  const edit = templateSetting.submit(titleTemplate ?? '');
  if (titleTemplate === (latest().titleTemplate ?? null)) return;
  templateError.value = null;
  saveModule({ titleTemplate }, (e) => { templateError.value = e as ApiError; fail(e, ['titleTemplate']); },
    undefined, () => templateSetting.restoreUnlessEdited(edit));
}
function insertTemplateField(id: number | null) {
  if (id == null) return;
  const current = templateDraft.value.trim();
  templateSetting.edit(current ? `${current} {${id}}` : `{${id}}`);
  saveTemplate();
}

function setTasksEnabled(tasksEnabled: boolean) {
  saveModule({ tasksEnabled }, (e) => fail(e));
}
function setIcon(icon: string) {
  saveModule({ icon }, (e) => fail(e));
}
// 「模組設定」收起時標題列的摘要：目前圖示與選單分區
const settingsIcon = computed(() => mod.value?.icon || MODULE_ICONS[0]!);
const settingsSummary = computed(() => [
  MODULE_ICONS.includes(settingsIcon.value) ? t(`designer.icons.${settingsIcon.value}`) : null,
  resolveI18n(mod.value?.section, locale.value),
].filter(Boolean).join(' · '));
// Blank in every locale clears the section: PATCH clears a setting only when it is sent as null.
const sectionSetting = settingDraft<I18nText>(() => mod.value?.section, () => ({ ...mod.value?.section }),
  (a, b) => JSON.stringify(compactI18n(a)) === JSON.stringify(compactI18n(b)));
const sectionDraft = sectionSetting.value;
const sectionError = ref<ApiError | null>(null);
let sectionSeq = 0; // 只有最新一次分區提交的結果能動欄位錯誤
function saveSection() {
  sectionError.value = null; // 改回已存的值（不送出）也要清掉舊錯誤
  const next = compactI18n(sectionDraft.value);
  const edit = sectionSetting.submit({ ...next });
  if (JSON.stringify(next) === JSON.stringify(compactI18n(latest().section))) return;
  const seq = ++sectionSeq;
  saveModule({ section: next ?? null }, (e) => {
    if (seq === sectionSeq) sectionError.value = e as ApiError;
    fail(e, ['section']);
  }, undefined, () => sectionSetting.restoreUnlessEdited(edit));
}
</script>

<template>
  <q-page padding>
    <ForbiddenNotice v-if="forbidden" />
    <div v-else-if="notFound" class="text-negative">{{ t('designer.notFound') }}</div>
    <div v-else-if="query.isError.value" class="text-negative">{{ t('dynamic.loadFailed') }}</div>
    <div v-else-if="!mod" class="text-muted">{{ t('designer.loading') }}</div>
    <template v-else>
      <div class="row items-center q-gutter-sm q-mb-sm">
        <q-btn flat dense icon="arrow_back" to="/system/dynamic-modules" />
        <div class="text-h6">{{ resolveI18n(mod.name, locale) }} <span v-if="codes.show" class="text-caption code">({{ mod.key }})</span></div>
        <q-badge>{{ t(`designer.moduleStatus.${mod.status}`) }}</q-badge>
        <q-space />
        <ShowCodesToggle />
        <q-btn outline dense icon="download" :label="t('designer.template.export')" :loading="exporting" data-testid="export-template" @click="exportTemplate" />
        <q-btn
          v-if="canDelete && mod.status !== 'Active'" outline dense color="negative" icon="delete" :label="t('designer.delete.module')" data-testid="delete-module"
          @click="askDelete({ kind: 'module', key: mod.key }, resolveI18n(mod.name, locale))"
        />
      </div>
      <!-- 第一屏要留給正在改的分頁：模組設定每次進頁都收起 -->
      <q-expansion-item dense class="q-mb-sm module-settings" data-testid="module-settings">
        <template #header>
          <q-item-section>{{ t('designer.moduleSettings') }}</q-item-section>
          <q-item-section side class="module-settings__summary">
            <div class="row no-wrap items-center text-muted text-caption" data-testid="module-settings-summary">
              <q-icon :name="settingsIcon" size="sm" class="q-mr-xs" />
              <span class="ellipsis">{{ settingsSummary }}</span>
            </div>
          </q-item-section>
        </template>
        <div class="q-pa-sm">
          <div class="row items-start q-col-gutter-md">
            <div class="col-12 col-md-6">
              <I18nTextInput ref="nameInput" :model-value="nameDraft" :original="mod.name" :label="t('designer.name')" :error="errorFor(nameError, 'name')"
                :disable="!canEditDesign" data-testid="module-name" @update:model-value="editName" @change="saveName" />
            </div>
          </div>
          <div class="row items-center q-col-gutter-md q-mt-none">
            <div class="col-12 col-sm-auto">
              <IconSelect :model-value="mod.icon ?? ''" :label="t('designer.icon')" @update:model-value="setIcon" />
            </div>
            <div class="col-12 col-sm-6 col-md-4">
              <q-input
                v-if="isExtension" :model-value="hostName" :label="t('designer.extension.hostEntity')" readonly outlined dense
                data-testid="host-entity"
              />
              <q-select v-else :model-value="mod.titleFieldId ?? null" :options="titleSel.filtered.value" :label="t('designer.titleField')"
                :hint="t('designer.titleFieldHint')" emit-value map-options outlined dense
                data-testid="title-field" :error="!!errorFor(titleError, 'titleFieldId') || undefined"
                :error-message="errorFor(titleError, 'titleFieldId')" @update:model-value="setTitle" use-input input-debounce="0" fill-input hide-selected @filter="titleSel.onFilter" @popup-hide="titleSel.reset">
                <template #no-option><SelectNoOption /></template>
              </q-select>
            </div>
            <div v-if="!mod.detailOf" class="col-12 col-sm">
              <q-toggle :model-value="mod.tasksEnabled !== false" :label="t('designer.tasksEnabled')" data-testid="tasks-enabled"
                @update:model-value="setTasksEnabled" />
              <div class="text-caption text-muted">{{ t('designer.tasksEnabledHint') }}</div>
            </div>
          </div>
          <!-- 多語系輸入比一行高，展開「其他語系」會更高：自成一列靠上對齊，不撐高上面那列 -->
          <div class="row items-start q-col-gutter-md q-mt-none">
            <div class="col-12 col-md-6">
              <I18nTextInput :model-value="sectionDraft" :label="t('designer.section')" :hint="t('designer.sectionHint')" :maxlength="identity.nameLimits?.moduleSection" optional :error="errorFor(sectionError, 'section')"
                data-testid="module-section" @update:model-value="sectionSetting.edit" @change="saveSection" />
            </div>
          </div>
          <div v-if="!isExtension" class="row items-start q-col-gutter-md q-mt-none">
            <div class="col-12 col-md-6" data-testid="title-template-field">
              <q-input :model-value="templateDraft" :label="t('designer.titleTemplate')" outlined dense data-testid="title-template"
                :hint="templatePreview ? t('designer.titleTemplatePreview', { text: templatePreview }) : t('designer.titleTemplateHint')"
                :error="!!errorFor(templateError, 'titleTemplate') || undefined" :error-message="errorFor(templateError, 'titleTemplate')"
                @update:model-value="(v) => templateSetting.edit(String(v ?? ''))" @change="saveTemplate" />
            </div>
            <div class="col-12 col-sm-6 col-md-3">
              <q-select :model-value="null" :options="templateInsertSel.filtered.value" :label="t('designer.titleTemplateInsert')"
                emit-value map-options outlined dense data-testid="title-template-insert"
                use-input input-debounce="0" @filter="templateInsertSel.onFilter" @popup-hide="templateInsertSel.reset"
                @update:model-value="insertTemplateField">
                <template #no-option><SelectNoOption /></template>
              </q-select>
            </div>
          </div>
          <SubjectSettings
            v-if="!mod.detailOf" :key="mod.key" :module-key="mod.key" :blocks="mod.blocks" :person-field-id="mod.subjectPersonFieldId"
            :department-field-id="mod.subjectDepartmentFieldId" :can-edit="!!useMeData?.permissionAdmin"
          />
          <div v-if="mod.copy?.enabled" class="q-mt-md text-caption text-muted" style="overflow-wrap: anywhere" data-testid="module-copy-setting">
            <q-icon name="content_copy" class="q-mr-xs" />{{ copySettingText }}
          </div>
        </div>
      </q-expansion-item>

      <q-tabs v-model="tab" dense align="left" outside-arrows mobile-arrows data-testid="designer-tabs">
        <q-tab name="fields" :label="t('designer.fieldsTab')" />
        <q-tab name="rules" :label="t('designer.rules.tab')" data-testid="tab-rules" />
        <q-tab v-if="!mod?.detailOf" name="taskRules" :label="t('taskRules.tab')" data-testid="tab-task-rules" />
        <q-tab name="policies" :label="t('policies.moduleTab')" data-testid="tab-policies" />
        <q-tab name="workflow" :label="t('docflow.workflow.tab')" data-testid="tab-workflow" />
        <q-tab v-if="hasApprovalFlows" name="approvalFlows" :label="t('approval.designer.tab')" data-testid="tab-approval-flows" />
        <q-tab v-if="showEventsLedger" name="events" :label="t('events.tab')" data-testid="tab-events" />
        <q-tab v-if="showEventsLedger" name="checks" :label="t('checks.tab')" data-testid="tab-checks" />
        <q-tab v-if="showEventsLedger" name="ledger" :label="t('ledger.tab')" data-testid="tab-ledger" />
        <q-tab name="print" :label="t('print.tab')" data-testid="tab-print" />
        <q-tab name="permissions" :label="t('designer.permissions.tab')" data-testid="tab-permissions" />
        <q-tab name="preview" :label="t('designer.preview.tab')" data-testid="tab-preview" />
      </q-tabs>
      <div class="text-caption text-muted q-mt-xs q-mb-sm" data-testid="tab-purpose">{{ t(`designer.tabPurpose.${tab}`) }}</div>
      <q-tab-panels :key="moduleKey" v-model="tab" animated keep-alive>
        <q-tab-panel name="fields" class="q-pa-none">
        <div class="row q-col-gutter-md">
          <div class="col-12 col-md-4">
            <div class="row items-center q-mb-sm">
              <div class="text-subtitle1">{{ t('designer.blocks') }}</div>
              <q-space />
              <q-btn v-if="canAdd" dense color="primary" icon="add" :label="t('designer.addBlock')" data-testid="add-block" @click="openBlock()" />
            </div>
            <q-list bordered separator>
              <q-item v-if="!mod.blocks.length"><q-item-section class="text-muted">{{ t('designer.noBlocks') }}</q-item-section></q-item>
              <q-item v-for="b in mod.blocks" :key="b.id" clickable :active="b.id === selectedBlockId" @click="selectedBlockId = b.id">
                <q-item-section>{{ resolveI18n(b.label, locale) }}</q-item-section>
                <q-item-section side>
                  <div class="row no-wrap items-center">
                    <q-btn v-if="canEditDesign" flat dense round icon="edit" :title="t('designer.editBlock')" @click.stop="openBlock(b)" />
                    <q-btn
                      v-if="canDelete" flat dense round color="negative" icon="delete" :title="t('designer.delete.action')" :data-testid="`delete-block-${b.id}`"
                      @click.stop="askDelete({ kind: 'block', id: b.id }, resolveI18n(b.label, locale))"
                    />
                  </div>
                </q-item-section>
              </q-item>
            </q-list>
          </div>

          <div class="col-12 col-md-8">
            <div class="row items-center q-mb-sm">
              <div class="text-subtitle1">{{ t('designer.fields') }}</div>
              <q-space />
              <q-btn v-if="canAdd" dense color="primary" icon="add" :label="t('designer.addField')" :disable="!block" data-testid="add-field" @click="openField()" />
            </div>
            <div v-if="!block" class="text-muted">{{ t('designer.selectBlock') }}</div>
            <q-list v-else bordered separator>
              <q-item v-if="!block.fields.length"><q-item-section class="text-muted">{{ t('designer.noFields') }}</q-item-section></q-item>
              <q-item
                v-for="(f, i) in block.fields" :key="f.id" :clickable="canEditDesign" :class="{ 'text-muted': f.status === 'Inactive' }" :data-testid="`field-${f.id}`"
                @click="canEditDesign && openField(f)"
              >
                <q-item-section>
                  <q-item-label>
                    {{ resolveI18n(f.label, locale) }}
                    <q-badge v-if="f.status === 'Inactive'" color="muted" class="q-ml-sm">{{ t('designer.fieldInactive') }}</q-badge>
                  </q-item-label>
                  <q-item-label caption>{{ typeLabel(f) }}<template v-if="codes.show"> · <span class="code">{{ f.key }}</span></template></q-item-label>
                </q-item-section>
                <q-item-section side>
                  <template v-if="$q.screen.lt.sm">
                    <RowActionMenu v-if="rowActions(f, i).length" :testid="`field-more-${f.id}`" :actions="rowActions(f, i)" />
                  </template>
                  <div v-else class="row no-wrap items-center" @click.stop>
                    <template v-if="canEditDesign">
                      <q-btn flat dense round icon="arrow_upward" :title="t('designer.moveUp')" :disable="i === 0" @click="move(i, -1)" />
                      <q-btn flat dense round icon="arrow_downward" :title="t('designer.moveDown')" :disable="i === block.fields.length - 1" @click="move(i, 1)" />
                      <q-btn v-if="f.status === 'Active'" flat dense color="negative" :label="t('designer.deactivate')" @click="changeStatus(f.id, 'inactive')" />
                      <q-btn v-else flat dense color="primary" :label="t('designer.reactivate')" @click="changeStatus(f.id, 'active')" />
                    </template>
                    <q-btn
                      v-if="canDelete && f.status === 'Inactive'" flat dense round color="negative" icon="delete" :title="t('designer.delete.action')"
                      :data-testid="`delete-field-${f.id}`" @click="askDelete({ kind: 'field', id: f.id }, resolveI18n(f.label, locale))"
                    />
                  </div>
                </q-item-section>
              </q-item>
            </q-list>
          </div>
        </div>
        </q-tab-panel>
        <q-tab-panel name="rules" class="q-pa-none">
          <RulesTab :module="mod" />
        </q-tab-panel>
        <q-tab-panel v-if="!mod?.detailOf" name="taskRules" class="q-pa-none">
          <TaskRulesTab v-if="mod" :module="mod" :focus-rule="focusRule" />
        </q-tab-panel>
        <q-tab-panel name="policies" class="q-pa-none">
          <ModulePoliciesTab v-if="mod" :module="mod" />
        </q-tab-panel>
        <q-tab-panel name="workflow" class="q-pa-none">
          <WorkflowTab :module="mod" @open-flows="(id: number) => openFlows(id, true)" />
        </q-tab-panel>
        <q-tab-panel v-if="hasApprovalFlows" name="approvalFlows" class="q-pa-none">
          <ApprovalFlowsTab :module="mod" :focus-target="flowsTarget" :create-on-empty="flowsCreate" :focus-flow="flowsFocusFlow" />
        </q-tab-panel>
        <q-tab-panel name="events" class="q-pa-none">
          <EventsTab :module="mod" />
        </q-tab-panel>
        <q-tab-panel name="checks" class="q-pa-none">
          <ChecksTab :module="mod" />
        </q-tab-panel>
        <q-tab-panel name="ledger" class="q-pa-none">
          <LedgerTab :module="mod" />
        </q-tab-panel>
        <q-tab-panel name="print" class="q-pa-none">
          <PrintTab :module="mod" />
        </q-tab-panel>
        <q-tab-panel name="permissions" class="q-pa-none">
          <PermissionsTab :module-key="moduleKey" :fields="mod?.blocks.flatMap((b) => b.fields) ?? []" :title-field-id="mod?.titleFieldId" :detail-of="mod?.detailOf" />
        </q-tab-panel>
        <q-tab-panel name="preview" class="q-pa-none">
          <PreviewTab :module-key="moduleKey" :version="mod.version" />
        </q-tab-panel>
      </q-tab-panels>

      <q-dialog v-model="blockDialog" persistent>
        <q-card style="min-width: 420px; max-width: 90vw">
          <q-card-section class="text-h6">{{ blockForm.id === undefined ? t('designer.addBlock') : t('designer.editBlock') }}</q-card-section>
          <q-card-section class="q-gutter-md">
            <I18nTextInput ref="blockInput" v-model="blockForm.label" :original="originalBlockLabel" :label="t('designer.blockLabel')" :error="errorFor(blockError, 'Label')" />
            <q-toggle v-if="blockForm.id !== undefined" v-model="blockForm.collapsed" :label="t('designer.collapsed')" />
            <div v-if="blockForm.id !== undefined">
              <div class="text-caption text-muted">{{ t('designer.columns') }}</div>
              <q-btn-toggle
                v-model="blockForm.columns" data-testid="block-columns" no-caps unelevated toggle-color="primary"
                :options="columnOptions"
              />
            </div>
          </q-card-section>
          <q-card-actions align="right">
            <q-btn flat :label="t('designer.close')" @click="blockDialog = false" />
            <q-btn color="primary" :label="t('designer.save')" :loading="sendingBlock !== 0 && sendingBlock === blockSeq" data-testid="block-save" @click="submitBlock" />
          </q-card-actions>
        </q-card>
      </q-dialog>

      <DeleteDialog v-model="deleteDialog" :module="moduleKey" :target="deleteTarget" :name="deleteName" @deleted="onDeleted" />

      <ExportNameFillDialog :groups="nameFills" @close="nameFills = []" />

      <FieldEditorDialog
        v-if="block" v-model="fieldDialog" :module-key="moduleKey" :block-id="block.id" :field="editingField" :can-add="canAdd" :can-edit="canEditDesign" @created="onCreated"
      />
    </template>
  </q-page>
</template>

<style scoped>
.module-settings__summary { min-width: 0; max-width: 60%; }
</style>
