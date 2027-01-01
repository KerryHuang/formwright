<script setup lang="ts">
import { useQueryClient } from '@tanstack/vue-query';
import { useDialogScope, useSentFrom } from 'src/components/framework/useDialogScope';
import { useQuasar } from 'quasar';
import { computed, ref, watch, type Ref } from 'vue';
import { useI18n } from 'vue-i18n';
import { useRoute } from 'vue-router';
import { useRecordApproval } from 'src/application/dynamic/queries/approval-queries';
import { useRecordConversions } from 'src/application/dynamic/queries/conversions-queries';
import { useCatchUpRecord, useRunRecordAction } from 'src/application/dynamic/queries/ledger-queries';
import { dropDeletedRecord, recheckRecord, useCopyRecord, useDeleteRecord, useRecord, useSaveRecord } from 'src/application/dynamic/queries/records-queries';
import { useModuleSchema, useRecordScopedSchema } from 'src/application/dynamic/queries/schema-queries';
import { recordRecentRecord } from 'src/application/dynamic/recent-records';
import { hasApprovalActions } from 'src/presentation/dynamic/approval/approval-actions';
import ApprovalHistoryOnly from 'src/presentation/dynamic/approval/ApprovalHistoryOnly.vue';
import ApprovalPanel from 'src/presentation/dynamic/approval/ApprovalPanel.vue';
import ApprovalBadge from 'src/presentation/dynamic/approval/ApprovalBadge.vue';
import AmendReasonDialog from 'src/presentation/dynamic/amendments/AmendReasonDialog.vue';
import AmendmentBadge from 'src/presentation/dynamic/amendments/AmendmentBadge.vue';
import RecordAmendments from 'src/presentation/dynamic/amendments/RecordAmendments.vue';
import SubmitApprovalDialog from 'src/presentation/dynamic/approval/SubmitApprovalDialog.vue';
import PrintPreviewDialog from 'src/presentation/dynamic/print/PrintPreviewDialog.vue';
import { usePrintAction } from 'src/presentation/dynamic/print/use-print-action';
import ConvertDialog from 'src/presentation/dynamic/conversions/ConvertDialog.vue';
import RecordConversions from 'src/presentation/dynamic/conversions/RecordConversions.vue';
import RecordEffects from 'src/presentation/dynamic/events/RecordEffects.vue';
import RecordLedger from 'src/presentation/dynamic/ledger/RecordLedger.vue';
import RecordHeaderBar, { type HeaderAction } from 'src/presentation/dynamic/components/RecordHeaderBar.vue';
import DynamicDetail from 'src/presentation/dynamic/components/DynamicDetail.vue';
import DetailTables from 'src/presentation/dynamic/details/DetailTables.vue';
import RecordUnavailable from 'src/presentation/dynamic/components/RecordUnavailable.vue';
import StatusChip from 'src/presentation/dynamic/components/StatusChip.vue';
import { statusChipOf } from 'src/presentation/dynamic/status-chip';
import { ruleStateOf } from 'src/presentation/dynamic/rule-state';
import { unavailableView, type UnavailableKind } from 'src/presentation/dynamic/unavailable';
import { useSends } from 'src/presentation/dynamic/pending-sends';
import { useLateNotify } from 'src/components/framework/useLateNotify';
import { useLeaveNotify, type Trip } from 'src/presentation/dynamic/use-leave-notify';
import { useSessionToast } from 'src/stores/session-notices';
import DeleteBlockedDialog from 'src/presentation/dynamic/related/DeleteBlockedDialog.vue';
import RecordHistory from 'src/presentation/dynamic/history/RecordHistory.vue';
import PlanOutputLinks from 'src/presentation/dynamic/origin/PlanOutputLinks.vue';
import RecordOrigin from 'src/presentation/dynamic/origin/RecordOrigin.vue';
import RecordStructures from 'src/presentation/dynamic/structures/RecordStructures.vue';
import RecordTasks from 'src/presentation/dynamic/tasks/RecordTasks.vue';
import RelatedTabs from 'src/presentation/dynamic/related/RelatedTabs.vue';
import type { SubmitApprovalResult } from 'src/domain/dynamic/approval-types';
import type { DeleteBlocked, RecordConversion } from 'src/domain/dynamic/types';
import { joinList } from 'src/i18n/translate';
import { isCodeTitle } from 'src/domain/dynamic/code-title';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { amendTargets, canAdvance, isReadOnlyState } from 'src/domain/dynamic/workflow';
import { accessLocked, cancelledRecord, manualTraceRows, postedNoticeKey, viewOnly, writableAnnotations } from 'src/presentation/dynamic/annotation-access';
import { isStale } from 'src/presentation/dynamic/designer/api-error';
import { newIdempotencyKey } from 'src/services/api/idempotency';
import { isForbidden, type ApiError } from 'src/services/api/http';
import { useIdentityStore } from 'src/stores/use-identity-store';

const { t, locale } = useI18n();
const $q = useQuasar();
const route = useRoute();
const moduleKey = computed(() => String(route.params.moduleKey));
const recordId = computed(() => Number(route.params.id));

// Opened from the approval center (?via=approval): the user may hold only the temporary read right, so ask for the record-scoped schema
// right away instead of sending a plain request that would be refused. Without the hint (notification links etc.) the plain schema
// goes out in parallel with the record, and only a refusal falls back to the record-scoped one.
const viaApproval = computed(() => route.query.via === 'approval');
const schemaQuery = useModuleSchema(moduleKey, computed(() => !viaApproval.value));
const viaGrant = computed(() => viaApproval.value || schemaQuery.forbidden.value);
const recordQuery = useRecord(recordId);
// An approver who can read the module anyway may see more rollups on this one record than the plain schema lists (approvalRollups).
const rollupScoped = computed(() => !!recordQuery.data.value?.approvalRollups);
const grantSchemaQuery = useRecordScopedSchema(moduleKey, recordId, computed(() => viaGrant.value || rollupScoped.value));
const schema = computed(() => (rollupScoped.value ? grantSchemaQuery.data.value : undefined)
  ?? (viaGrant.value ? undefined : schemaQuery.data.value) ?? grantSchemaQuery.data.value);
const moduleName = computed(() => resolveI18n(schema.value?.name, locale.value));
// While the plain schema is refused (or skipped), the record-scoped request decides what went wrong.
const schemaError = computed(() => (viaGrant.value ? grantSchemaQuery.error.value : schemaQuery.error.value));
const del = useDeleteRecord();
const identity = useIdentityStore();
const confirming = ref(false);
const blocked = ref<DeleteBlocked | null>(null);
// 複製、刪除、修訂送出後可以離開，或換到另一筆而元件沿用（#622）：冪等鍵與結果都跟著送出的那一筆。
const qc = useQueryClient();
// 臨時讀取權的使用者讀不到整個模組的設定，所以來源只看這一筆
const sources = () => [['record', recordId.value]];
const { watchLeave, openResult } = useLeaveNotify(sources);
const late = useLateNotify(sources);
const toast = useSessionToast();
const { sending, begin } = useSends();
/** 框關掉或重開，就不再屬於上一次送出。回傳的函式在送出時呼叫。`except`：這時候關的不算。 */
function boxOf(open: Ref<unknown>, except: () => boolean = () => false) {
  let seq = 0;
  watch(open, () => { if (!except()) seq++; }, { flush: 'sync' });
  return () => { const mine = seq; return () => seq === mine; };
}
const deleteBox = boxOf(confirming);
// 刪除成功時，那一筆先讀到 404 而收掉的框不算離開；使用者自己關的才算
const deletedBox = boxOf(confirming, () => problem.value === 'recordMissing');
const sourceName = () => recordQuery.data.value?.title || `#${recordId.value}`;
/** 離開後才失敗：說原因；那一筆的狀態可能變了，下次看到要是新的。 */
function leftFailed(trip: Trip, id: number, message: string, err: ApiError) {
  if ([403, 404, 409].includes(err.status)) void recheckRecord(qc, id);
  trip.notifyLeft('negative', message, [isStale(err) ? t('dynamic.stale') : joinList(Object.values(err.errors ?? {}).flat()) || err.message || t('common.serverError')]);
}

const status = (e: unknown) => (e as ApiError | null)?.status;
const schemaMissing = computed(() => status(schemaError.value) === 404);
const recordMissing = computed(() => status(recordQuery.error.value) === 404
  || (!!recordQuery.data.value && recordQuery.data.value.moduleKey !== moduleKey.value));
// The record is out of reach (the temporary right ended with the task, or it never was there): the approval history may still be.
const recordGone = computed(() => [403, 404].includes(status(recordQuery.error.value) ?? 0));
// A failed refetch keeps the last good data: only a successful answer may be shown as history (else the stale timeline outlives the task).
const historyOnly = computed(() => recordGone.value && approvalQuery.isSuccess.value
  && !!(approvalQuery.data.value?.current || approvalQuery.data.value?.previous.length));
const historyPending = computed(() => recordGone.value && approvalQuery.isPending.value);
const forbidden = computed(() => isForbidden(schemaError.value) || isForbidden(recordQuery.error.value));
const failed = computed(() => !forbidden.value && !schemaMissing.value && !recordMissing.value
  && (!!schemaError.value || !!recordQuery.error.value));

// Why the page cannot show the record (the order below is the display priority); undefined = nothing is wrong.
const problem = computed<UnavailableKind | undefined>(() => {
  if (forbidden.value) return 'forbidden';
  if (schemaMissing.value) return 'moduleMissing';
  if (recordMissing.value) return 'recordMissing';
  return failed.value ? 'failed' : undefined;
});
// Without the module name (schema pending or failed) the view uses generic wording and goes home; it follows the schema when it answers.
const unavailable = computed(() => problem.value
  && unavailableView(problem.value, { t, moduleKey: moduleKey.value, moduleName: moduleName.value, schemaRead: !!schema.value?.permissions }));
function retry() {
  if (schemaError.value) void (viaGrant.value ? grantSchemaQuery : schemaQuery).refetch();
  if (recordQuery.error.value) void recordQuery.refetch();
}

// A read-only workflow state locks the record: no delete, and edit only while the user can still move the status.
// A record an event has already posted is locked the same way (only the status may change: that is the cancel flow).
const workflow = computed(() => schema.value?.workflow);
const currentState = computed(() => (workflow.value ? recordQuery.data.value?.values[workflow.value.statusFieldKey] : undefined));
const frozen = computed(() => !!recordQuery.data.value?.frozenByEffects);
// 狀態設了可修改的群組、你的群組不在裡面（gr1 K-01）：同唯讀狀態，不能刪、只能改狀態。
// 後端的編輯等級鎖住一般內容（fl1 I-17）也一樣：狀態欄位看不到時前端推不出唯讀狀態，靠它（期間鎖定另有自己的判斷，審查 R6）
const stateLocked = computed(() => isReadOnlyState(workflow.value, currentState.value) || frozen.value || !!recordQuery.data.value?.stateEditLocked
  || (accessLocked(recordQuery.data.value) && !periodLock.value));
// 從列表開單的頁也說明為什麼不能改（S-01）；唯讀狀態、已記帳有自己的說明。狀態欄位看不到時不帶原因（P1-05）：
// 編輯等級鎖住時只說「只能檢視」或「只能補可補欄位」，不說是唯讀狀態還是取消（R5、R6）
const stateEditHint = computed(() => {
  if (!!recordQuery.data.value?.stateEditLocked && !frozen.value && !isReadOnlyState(workflow.value, currentState.value))
    return t(workflow.value ? 'docflow.stateLockedForYou' : 'docflow.recordLockedForYou');
  if (!workflow.value && accessLocked(recordQuery.data.value) && !frozen.value && !periodLock.value)
    return t(annotationOpen.value ? 'docflow.recordAnnotationOnly' : 'docflow.recordLockedForYou');
  return undefined;
});
// While an approval is running the record is read-only (the server answers 409 to PUT and DELETE); withdraw first.
const approval = computed(() => recordQuery.data.value?.approval ?? null);
const approvalPending = computed(() => approval.value?.status === 'pending');
const grant = computed(() => !!recordQuery.data.value?.approvalGrant);
// 所屬期間已鎖定（s3b §12.1）：改狀態、附件、刪除都不提供，橫幅說明原因；轉換照常。有你能寫的入帳後仍可補欄位時，「編輯」照開、只能補那些欄位（fl1 Q1）
const periodLock = computed(() => recordQuery.data.value?.periodLock ?? null);
// 所屬期間已鎖定時編輯、刪除照樣顯示但停用，說明鎖定原因（s3b §12.2）；其他原因不能做的照舊不顯示
// 有你實際能寫的入帳後仍可補欄位（fl1 F-01）：已記帳、唯讀但不是取消類的狀態（I-07 B'）、所屬期間已鎖定時，沿用一般「編輯」補註記；
// 取消類狀態與不在可修改群組時照鎖（D-05）。和表單同一份判斷（annotation-access：權限、規則、參照鎖、簽核鎖、帶值與推得鎖，審查 P1-07、N7）
const annotationOpen = computed(() => !!schema.value && writableAnnotations(schema.value, recordQuery.data.value).length > 0);
const cancelled = computed(() => !!schema.value && cancelledRecord(schema.value, recordQuery.data.value));
// 已記帳、狀態不唯讀時明細還有可手記的履約格子（s2e §4.13）：和表單的 manualTraceOpen 同一組條件，「編輯」照開（第四次複審 M6）
const manualTraceOpen = computed(() => frozen.value && !periodLock.value && !isReadOnlyState(workflow.value, currentState.value)
  && !recordQuery.data.value?.approvalLock?.detailRowsLocked && manualTraceRows(recordQuery.data.value));
// 後端的編輯等級是 none（沒有任何可執行的編輯）就不開「編輯」（I-17）
const editRight = computed(() => !grant.value && !!schema.value?.permissions.edit && !approvalPending.value && recordQuery.data.value?.editAccess !== 'none'
  && (!stateLocked.value || canAdvance(workflow.value, currentState.value) || annotationOpen.value || manualTraceOpen.value));
const deleteRight = computed(() => !grant.value && !!schema.value?.permissions.delete && !stateLocked.value && !approvalPending.value);
const canEdit = computed(() => editRight.value && (!periodLock.value || annotationOpen.value));
const canDelete = computed(() => deleteRight.value && !periodLock.value);
// 期間鎖定的說明：還能補註記時改說「只能補可補欄位」，不說「只能檢視」
const periodLockText = computed(() => periodLock.value
  ? t(`periodLocks.${periodLock.value.header ? 'headerBanner' : 'recordBanner'}${annotationOpen.value ? 'Annotation' : ''}`,
    { name: resolveI18n(periodLock.value.name, locale.value), date: periodLock.value.lockedThrough })
  : undefined);
const periodLockHint = computed(() => (periodLock.value ? t(periodLock.value.header ? 'periodLocks.headerBanner' : 'periodLocks.recordBanner',
  { name: resolveI18n(periodLock.value.name, locale.value), date: periodLock.value.lockedThrough }) : undefined));

// No summary = the module has no approval for this record: no badge, no request.
const canSubmit = computed(() => !grant.value && !!approval.value?.canSubmit && !schema.value?.readOnly);
// The block shows whenever the record has an approval summary (also after the last stage); the submit buttons need canSubmit.
const approvalQuery = useRecordApproval(recordId, () => !!approval.value || recordGone.value);
const statusField = computed(() => schema.value?.blocks.flatMap((b) => b.fields).find((f) => f.key === workflow.value?.statusFieldKey));
const stateLabel = (optionId: number) => resolveI18n(statusField.value?.options.find((o) => o.value === `opt_${optionId}`)?.label, locale.value);
// The status chip next to the title, so the state stays in sight while scrolling; a rule-hidden status field shows none.
const statusChip = computed(() => {
  const s = schema.value;
  const values = recordQuery.data.value?.values;
  const field = statusField.value;
  if (!s || !values || !field || ruleStateOf(s, values, values).hidden.has(field.id)) return undefined;
  return statusChipOf(s, values, locale.value);
});
const submitTo = ref<number | null>(null);
function onSubmitted(outcome: SubmitApprovalResult['outcome']) {
  const state = submitTo.value === null ? '' : stateLabel(submitTo.value);
  toast({ type: 'positive', message: t(`approval.submit.outcome.${outcome}`, { state }) });
}
// On a phone the approval action bar is fixed to the bottom: leave room so the last block is not covered.
// Then the record's own actions do not open a second bottom bar; they go to a More menu in the top bar instead.
const phone = computed(() => $q.screen.lt.sm);
const approvalBar = computed(() => phone.value && !schema.value?.readOnly && hasApprovalActions(approvalQuery.data.value?.current ?? null, identity.userId));
const submitTargets = computed(() => (canSubmit.value ? approvalQuery.data.value?.submitTargets ?? [] : []).filter((to) => stateLabel(to)));

// The convert and print buttons only trigger: their dialogs live here, outside the (phone) menu that unmounts when it closes.
// Asked for only where the content below is shown (same conditions as the template chain), and never for a temporary-read grant.
const contentShown = computed(() => !historyPending.value && !historyOnly.value && !forbidden.value && !schemaMissing.value && !recordMissing.value && !failed.value
  && !!schema.value && !!recordQuery.data.value);
// 首頁的「最近開過的單據」：單據內容顯示出來才記（刪掉、沒權限、模組對不上的不記）
watch(() => (contentShown.value ? recordQuery.data.value?.id : undefined), (id) => {
  if (id !== undefined) recordRecentRecord(identity.userId, moduleKey.value, id);
}, { immediate: true });
const conversionsQuery = useRecordConversions(recordId, computed(() => contentShown.value && !grant.value));
const convertKey = ref<string | null>(null);
// 換到另一張單據、或讀取權限被收回就收掉：框由這裡的鍵決定開關，那張的轉換清單晚到時不能再把它打開
// 讀取失敗（failed）只是一時的，不收；看不到這一筆（403、404）才收
useDialogScope({ denied: () => problem.value !== undefined && problem.value !== 'failed', target: () => `${moduleKey.value}/${recordId.value}` }, () => {
  convertKey.value = null;
  submitTo.value = null;
  amendTo.value = null;
  catchUpEvent.value = null;
  blocked.value = null;
  confirming.value = false;
  print.close();
});
// 轉換清單、簽核狀態各自被拒：只收靠它打開的那個框，單據其他操作照常
useDialogScope({ denied: () => conversionsQuery.losses.value }, () => { convertKey.value = null; });
useDialogScope({ denied: () => approvalQuery.losses.value }, () => { submitTo.value = null; });
const convertOpen = computed(() => (conversionsQuery.data.value ?? []).find((c) => c.key === convertKey.value));
const convertTargetName = (c: RecordConversion) => resolveI18n(c.targetName, locale.value);
const print = usePrintAction(moduleKey, recordId);
const catchUp = useCatchUpRecord();
const catchUpEvent = ref<{ event: string; name: Record<string, string | undefined> } | null>(null);
// 一次補連動操作同一把 Idempotency-Key：網路失敗重試沿用（後端回放成功結果），成功、422（鍵用在別的內容）或換記錄、換事件才換。
// 依「記錄 Id＋事件」保存：頁面在記錄間重用，A 單回應遺失後到 B 單執行同一事件不能沿用 A 的鍵
let catchUpKey = { scope: '', key: newIdempotencyKey() };
const sentCatchUp = useSentFrom(() => catchUpEvent.value);
async function onCatchUp() {
  const c = catchUpEvent.value;
  if (!c) return;
  const here = sentCatchUp();
  const notifyLate = late();
  const id = recordId.value;
  const scope = `${id}:${c.event}`;
  if (catchUpKey.scope !== scope) catchUpKey = { scope, key: newIdempotencyKey() };
  try {
    await catchUp.mutateAsync({ id, event: c.event, idempotencyKey: catchUpKey.key });
    catchUpKey = { scope: '', key: newIdempotencyKey() };
    (here() ? toast : notifyLate)({ type: 'positive', message: t('dynamic.catchUp.done', { name: resolveI18n(c.name, locale.value) }) });
    if (here()) catchUpEvent.value = null;
  } catch (e) {
    const err = e as ApiError;
    if (err.status === 422) catchUpKey = { scope: '', key: newIdempotencyKey() };
    // 伺服器明確拒絕（前提不成立、沒權限、輸入錯）：關閉確認框；網路失敗留著讓使用者用同一把鍵重試
    (here() ? toast : notifyLate)({ type: err.status === 409 || err.status === 400 ? 'warning' : 'negative', message: err.message ?? String(err.status) });
    if (err.status && err.status >= 400 && err.status < 500 && here()) catchUpEvent.value = null;
  }
}

// 手動動作（s2g4 C-09）：伺服器只列狀態符合、呼叫者有修改權的動作；重跑不重複佔用，直接執行不另開確認框
const recordAction = useRunRecordAction();
const sentRecord = useDialogScope({ denied: () => recordQuery.losses.value, target: () => recordId.value }, () => undefined).mark;
async function onRecordAction(c: { event: string; name: Record<string, string | undefined> }) {
  const here = sentRecord();
  const notifyLate = late();
  try {
    await recordAction.mutateAsync({ id: recordId.value, event: c.event });
    (here() ? toast : notifyLate)({ type: 'positive', message: t('dynamic.recordAction.done', { name: resolveI18n(c.name, locale.value) }) });
  } catch (e) {
    const err = e as ApiError;
    (here() ? toast : notifyLate)({ type: err.status === 409 || err.status === 400 ? 'warning' : 'negative', message: err.message ?? String(err.status) });
  }
}

// 進入變更狀態（s2f §4.2）：獨立的動作，先填原因再只送狀態與 amendReason；狀態欄位本身不提供這個目標。
// 已有下游事實（frozenByEffects）的單照樣顯示——那正是變更要處理的情境；能不能進由後端判斷（未宣告 amend 的事實回 409）。
const amendment = computed(() => recordQuery.data.value?.amendment ?? null);
const amendmentCount = computed(() => recordQuery.data.value?.amendmentCount ?? 0);
const amendTo = ref<string | null>(null);
const amendOptions = computed(() => (!grant.value && !!schema.value?.permissions.edit && !schema.value.readOnly && !approvalPending.value
  ? amendTargets(workflow.value, currentState.value) : []));
const amendReasonRequired = computed(() => !!workflow.value?.states.find((s) => s.value === amendTo.value)?.amendReasonRequired);
const optionLabel = (value: string) => resolveI18n(statusField.value?.options.find((o) => o.value === value)?.label, locale.value);
const save = useSaveRecord();
const amendBox = boxOf(amendTo);
async function onAmend(reason: string) {
  const to = amendTo.value;
  const rec = recordQuery.data.value;
  if (!to || !rec || !workflow.value) return;
  const body = { moduleKey: moduleKey.value, id: rec.id, values: { [workflow.value.statusFieldKey]: to }, rowVersion: rec.rowVersion, amendReason: reason };
  const send = begin(`amend:${rec.id}`, body);
  if (!send) return;
  const label = { source: sourceName(), state: optionLabel(to) };
  const trip = watchLeave(amendBox());
  try {
    await save.mutateAsync({ ...body, idempotencyKey: send.key });
    send.succeeded();
    const place = await trip.where();
    if (place === 'left') trip.notifyLeft('positive', t('dynamic.left.amended', label));
    if (place === 'here') amendTo.value = null;
  } catch (e) {
    const err = e as ApiError;
    send.rejected(err.status);
    const place = await trip.where();
    if (place === 'left') leftFailed(trip, rec.id, t('dynamic.left.amendFailed', label), err);
    if (place !== 'here') return;
    if (err.status && err.status >= 400 && err.status < 500) amendTo.value = null;
    toast({ type: err.status === 409 || err.status === 400 ? 'warning' : 'negative', message: err.message ?? String(err.status) });
  } finally {
    trip.stop();
    send.end();
  }
}

// 複製（s4p2 K-04）：伺服器在 schema 標 canCopy（模組開了複製、有讀取與新增權）；建成新草稿後打開它。
const copy = useCopyRecord();
async function onCopy() {
  const id = recordId.value;
  const send = begin(`copy:${id}`, { id });
  if (!send) return;
  const label = { source: sourceName() };
  const trip = watchLeave(() => problem.value === undefined || problem.value === 'failed');
  try {
    const rec = await copy.mutateAsync({ id, idempotencyKey: send.key });
    send.succeeded();
    const title = rec.title || `#${rec.id}`;
    const left = () => trip.notifyLeft('positive', t('dynamic.left.copied', label), [title]);
    const place = await trip.where();
    if (place === 'left') left();
    if (place !== 'here') return;
    toast({ type: 'positive', message: t('dynamic.copy.done') });
    await openResult(trip, `/dynamic/${rec.moduleKey}/${rec.id}`, title, left);
  } catch (e) {
    const err = e as ApiError;
    send.rejected(err.status);
    const place = await trip.where();
    if (place === 'left') leftFailed(trip, id, t('dynamic.left.copyFailed', label), err);
    if (place !== 'here') return;
    toast({ type: err.status === 409 || err.status === 400 ? 'warning' : 'negative', message: err.message ?? String(err.status) });
  } finally {
    trip.stop();
    send.end();
  }
}

const headerActions = computed<HeaderAction[]>(() => {
  const list: HeaderAction[] = submitTargets.value.map((to) => ({
    key: `submit-${to}`, label: t('approval.submitTo', { state: stateLabel(to) }), icon: 'rule', color: 'primary',
    testid: `submit-approval-${to}`, run: () => { submitTo.value = to; },
  }));
  for (const to of amendOptions.value.filter((x) => optionLabel(x))) {
    list.push({
      key: `amend-${to}`, label: t('dynamic.amend.action', { state: optionLabel(to) }), icon: 'edit_note', outline: true, color: 'primary',
      loading: sending(`amend:${recordId.value}`), testid: `amend-${to}`, run: () => { amendTo.value = to; },
    });
  }
  if (!grant.value) {
    const allowed = (conversionsQuery.data.value ?? []).filter((x) => x.allowed);
    for (const c of allowed) {
      // 兩顆按鈕的「轉成{目標}」寫出來一樣時（同一目標，或不同目標模組同名）使用者分不出來，改用轉換自己的名稱（#590，名稱由設計者在轉換設定裡改）
      const shared = allowed.some((o) => o.key !== c.key && convertTargetName(o) === convertTargetName(c));
      list.push({
        key: `convert-${c.key}`, label: shared ? resolveI18n(c.name, locale.value) : t('docflow.convert.button', { name: convertTargetName(c) }),
        icon: 'swap_horiz', outline: true, color: 'primary',
        testid: `convert-open-${c.key}`, run: () => { convertKey.value = c.key; },
      });
    }
  }
  // 補連動（s2e §4.14）：伺服器只列這筆記錄現在可補、而且呼叫者有權補的事件
  if (!grant.value) {
    for (const c of recordQuery.data.value?.catchUp ?? []) {
      list.push({
        key: `catch-up-${c.event}`, label: t('dynamic.catchUp.button', { name: resolveI18n(c.name, locale.value) }), icon: 'sync', outline: true, color: 'primary',
        testid: `catch-up-${c.event}`, run: () => { catchUpEvent.value = c; },
      });
    }
  }
  if (!grant.value) {
    for (const c of recordQuery.data.value?.actions ?? []) {
      list.push({
        key: `action-${c.event}`, label: resolveI18n(c.name, locale.value), icon: 'play_arrow', outline: true, color: 'primary',
        loading: recordAction.isPending.value && recordAction.variables.value?.event === c.event,
        testid: `record-action-${c.event}`, run: () => void onRecordAction(c),
      });
    }
  }
  if (!grant.value && schema.value?.canCopy && !schema.value.readOnly) {
    list.push({
      key: 'copy', label: t('dynamic.copy.button'), icon: 'content_copy', outline: true, color: 'primary', loading: sending(`copy:${recordId.value}`),
      testid: 'record-copy', run: () => void onCopy(),
    });
  }
  if (print.items.value.length) {
    list.push({
      key: 'print', label: t('print.print'), icon: 'print', loading: print.busy.value, testid: 'print-menu',
      children: print.items.value.map((o) => ({
        key: o.key, label: o.name, menuLabel: t('print.printNamed', { name: o.name }), testid: `print-${o.key}`, disable: print.busy.value, run: () => void print.show(o.key, o.name),
      })),
    });
  }
  if (editRight.value) {
    list.push({
      key: 'edit', label: t('dynamic.edit'), color: 'primary', to: `/dynamic/${moduleKey.value}/${recordId.value}/edit`, bottom: true,
      disable: !canEdit.value, hint: canEdit.value ? undefined : periodLockHint.value, testid: 'record-edit',
    });
  }
  if (deleteRight.value) {
    list.push({
      key: 'delete', label: t('dynamic.delete'), color: 'negative', outline: true, negative: true, run: () => { confirming.value = true; },
      disable: !canDelete.value, hint: periodLockHint.value, loading: sending(`delete:${recordId.value}`), testid: 'record-delete',
    });
  }
  // Phone: one main button on the bottom bar: Edit, else the first submit target.
  const main = list.find((a) => a.key === 'edit') ?? list.find((a) => a.key.startsWith('submit-'));
  if (main) main.bottom = true;
  return list;
});
const bottomBar = computed(() => phone.value && !approvalBar.value && headerActions.value.length > 0);
const barPad = computed(() => approvalBar.value || bottomBar.value);

async function onDelete() {
  const id = recordId.value;
  const { rowVersion } = recordQuery.data.value!;
  const send = begin(`delete:${id}`, { id, rowVersion });
  if (!send) return;
  const label = { name: sourceName() };
  const module = { key: moduleKey.value, name: moduleName.value };
  const mine = deleteBox();
  const kept = deletedBox();
  const trip = watchLeave(mine, { deletes: true });
  try {
    await del.mutateAsync({ moduleKey: module.key, id, rowVersion, idempotencyKey: send.key });
    send.succeeded();
    const left = () => trip.notifyLeft('positive', t('designer.delete.leftDone', label));
    const away = await trip.away();
    const place = away === 'here' && !kept() ? 'left' : away;
    if (place === 'left') left();
    if (place === 'here') await openResult(trip, `/dynamic/${module.key}`, module.name, left);
    if (place !== 'ended') void dropDeletedRecord(qc, id);
  } catch (e) {
    const err = e as ApiError;
    send.rejected(err.status);
    const place = await trip.where();
    if (place === 'left') leftFailed(trip, id, t('designer.delete.leftFailed', label), err);
    if (place !== 'here') return;
    if (err.status === 409 && err.references) {
      blocked.value = { message: err.message ?? '', references: err.references, total: err.total ?? err.references.length };
    } else if (err.status === 409 && err.message && !isStale(err)) {
      toast({ type: 'warning', message: err.message });
    } else if (err.status === 409) {
      toast({
        type: 'warning', message: t('dynamic.stale'),
        actions: [{ label: t('dynamic.reload'), color: 'white', handler: () => void recheckRecord(qc, id) }],
      });
    } else toast({ type: 'negative', message: err.message ?? String(err.status) });
  } finally {
    trip.stop();
    send.end();
    if (mine()) confirming.value = false; // 已經換到另一筆、另外開的確認框不動
  }
}
</script>

<template>
  <q-page padding :style="barPad ? 'padding-bottom: calc(88px + env(safe-area-inset-bottom))' : undefined">
    <template v-if="historyPending" />
    <ApprovalHistoryOnly v-else-if="historyOnly" :approval="approvalQuery.data.value!" :record-id="recordId" :module-key="moduleKey" />
    <RecordUnavailable v-else-if="unavailable" v-bind="unavailable" :retry="problem === 'failed' ? retry : undefined" />
    <template v-else-if="schema && recordQuery.data.value">
      <RecordHeaderBar
        :back-label="moduleName" :back-to="`/dynamic/${moduleKey}`" :back-aria-label="t('dynamic.backTo', { module: moduleName })" back-testid="module-title"
        :title="schema.titleFieldKey || schema.kind === 'extension' ? recordQuery.data.value.title : undefined" :title-code="isCodeTitle(schema)"
        :actions="headerActions" :menu-only="approvalBar"
      >
        <template #badge>
          <ApprovalBadge v-if="approval" :summary="approval" />
          <AmendmentBadge :amendment="amendment" :count="amendmentCount" />
          <StatusChip v-if="statusChip" v-bind="statusChip" />
        </template>
      </RecordHeaderBar>
      <RecordOrigin :origin="recordQuery.data.value.origin" />
      <PlanOutputLinks :outputs="recordQuery.data.value.planOutputs" />
      <div v-if="grant" class="row items-center no-wrap q-mb-sm text-muted" data-testid="approval-grant-banner">
        <q-icon name="visibility" class="q-mr-sm" />
        <span>{{ t('approval.grantBanner') }}</span>
      </div>
      <div v-if="schema.readOnly" class="row items-center no-wrap q-mb-sm text-muted" data-testid="closed-banner">
        <q-icon name="lock" class="q-mr-sm" />
        <span>{{ t('dynamic.closedBanner') }}</span>
      </div>
      <div v-if="approvalPending" class="row items-center no-wrap q-mb-sm text-muted" data-testid="approval-pending-readonly">
        <q-icon name="lock" class="q-mr-sm" />
        <span>{{ t('approval.pendingReadOnly') }}</span>
      </div>
      <div v-if="amendment?.reason" class="row items-center no-wrap q-mb-sm text-muted" style="overflow-wrap: anywhere" data-testid="amend-reason-banner">
        <q-icon name="edit_note" class="q-mr-sm" />
        <span>{{ t('dynamic.amend.reasonBanner', { reason: amendment.reason }) }}</span>
      </div>
      <div v-if="periodLock" class="row items-center no-wrap q-mb-sm text-muted" style="overflow-wrap: anywhere" data-testid="period-lock-banner">
        <q-icon name="event_busy" class="q-mr-sm" />
        <span>{{ periodLockText }}</span>
      </div>
      <div v-if="stateEditHint" class="row items-center no-wrap q-mb-sm text-muted" style="overflow-wrap: anywhere" data-testid="state-edit-locked-banner">
        <q-icon name="lock" class="q-mr-sm" />
        <span>{{ stateEditHint }}</span>
      </div>
      <div v-if="frozen" class="row items-center no-wrap q-mb-sm text-muted" data-testid="frozen-notice">
        <q-icon name="lock" class="q-mr-sm" />
        <!-- 編輯等級 none 時說「只能檢視」，不說「只能變更狀態」（第四次複審 M3） -->
        <span>{{ t(cancelled ? 'docflow.cancelledReadOnly' : annotationOpen ? 'ledger.frozen' : viewOnly(recordQuery.data.value) ? 'docflow.recordLockedForYou' : postedNoticeKey(schema, currentState, manualTraceOpen)) }}</span>
      </div>
      <RecordLedger v-if="schema.ledger && !grant" :record-id="recordId" :module-key="moduleKey" :period-locked="!!periodLock" />
      <RecordConversions v-if="!grant" :record-id="recordId" :closed="schema.readOnly" />
      <ApprovalPanel
        v-if="approval && approvalQuery.data.value" :key="recordId" :approval="approvalQuery.data.value" :schema="schema" :record="recordQuery.data.value" :record-id="recordId" :module-key="moduleKey"
        :readonly="!!schema.readOnly"
      />
      <DynamicDetail :schema="schema" :record="recordQuery.data.value" />
      <DetailTables v-if="schema.details?.length" class="q-mt-md" :details="schema.details" :rows="recordQuery.data.value.details ?? {}" :primary-keys="schema.plan?.primaryKeys" />
      <RecordStructures v-if="schema.structures?.length && !grant" :record-id="recordId" :module-key="moduleKey" :structures="schema.structures" />
      <RecordTasks v-if="schema.tasksEnabled !== false && !grant" :key="recordId" :record-id="recordId" :closed="!!schema.readOnly" />
      <template v-if="!grant">
        <RecordEffects :record-id="recordId" />
        <RelatedTabs :record-id="recordId" />
        <RecordAmendments v-if="amendment || amendmentCount > 0" id="amendments" :record-id="recordId" />
        <RecordHistory :record-id="recordId" />
      </template>
      <SubmitApprovalDialog
        v-if="submitTo !== null" :model-value="true" :record-id="recordId" :module-key="moduleKey" :to="submitTo" :to-label="stateLabel(submitTo)"
        :record-row-version="recordQuery.data.value.rowVersion" @update:model-value="submitTo = null" @submitted="onSubmitted"
      />
      <ConvertDialog
        v-if="convertOpen" :model-value="true" :record-id="recordId" :row-version="recordQuery.data.value.rowVersion" :conversion="convertOpen"
        @update:model-value="convertKey = null"
      />
      <AmendReasonDialog
        v-if="amendTo !== null" :model-value="true" :state-label="optionLabel(amendTo)" :reason-required="amendReasonRequired" :loading="sending(`amend:${recordId}`)"
        @update:model-value="amendTo = null" @confirm="onAmend"
      />
      <PrintPreviewDialog v-if="print.items.value.length" v-model="print.open.value" :html="print.html.value" :title="print.title.value" />
      <DeleteBlockedDialog v-if="blocked" :model-value="true" :blocked="blocked" @update:model-value="blocked = null" />
      <q-dialog :model-value="!!catchUpEvent" @update:model-value="(v: boolean) => { if (!v) catchUpEvent = null; }">
        <q-card v-if="catchUpEvent" data-testid="catch-up-confirm">
          <q-card-section class="text-subtitle1">{{ t('dynamic.catchUp.button', { name: resolveI18n(catchUpEvent.name, locale) }) }}</q-card-section>
          <q-card-section class="q-pt-none">{{ t('dynamic.catchUp.confirm') }}</q-card-section>
          <q-card-actions align="right">
            <q-btn flat :label="t('dynamic.cancel')" v-close-popup />
            <q-btn color="primary" :label="t('dynamic.catchUp.run')" :loading="catchUp.isPending.value" data-testid="catch-up-run" @click="onCatchUp" />
          </q-card-actions>
        </q-card>
      </q-dialog>
      <q-dialog v-model="confirming">
        <q-card>
          <q-card-section>{{ t('dynamic.confirmDelete') }}</q-card-section>
          <q-card-actions align="right">
            <q-btn flat :label="t('dynamic.cancel')" v-close-popup />
            <q-btn color="negative" :label="t('dynamic.delete')" :loading="sending(`delete:${recordId}`)" @click="onDelete" />
          </q-card-actions>
        </q-card>
      </q-dialog>
    </template>
  </q-page>
</template>
