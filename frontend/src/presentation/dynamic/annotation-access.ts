import { isAnnotationField, isCancelledState } from 'src/domain/dynamic/annotation';
import { derivedLocks, fromUserLocks, lockedFillKeys } from 'src/domain/dynamic/fill';
import { canAdvance } from 'src/domain/dynamic/workflow';
import type { RuleState } from 'src/domain/dynamic/rule-engine';
import type { DynamicRecord, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { isWritable, ruleStateOf } from './rule-state';

/**
 * 入帳後仍可補的註記欄位（fl1 F-01）能不能寫：詳細頁的「編輯」與表單共用這一份（審查 P1-07、N7）。
 * 先看這筆開不開（不在可修改群組、取消類狀態照鎖，D-05、I-07 B'；後端的編輯等級是 none 時一律不開，I-17），
 * 再逐欄看使用者實際能不能寫：看得到、權限與規則沒設唯讀、沒被關閉的應用程式凍結、沒被參照鎖、簽核鎖、帶值鎖、推得鎖住。
 * 後端才是守門的，這裡只決定畫面上開不開。
 */
export function annotationsOpen(schema: ModuleSchema, record: DynamicRecord | undefined): boolean {
  if (!record || record.stateEditLocked || record.editAccess === 'none') return false;
  const wf = schema.workflow;
  return !isCancelledState(wf, wf ? record.values[wf.statusFieldKey] : undefined);
}

/** 單一註記欄位這次能不能寫；<paramref>values</paramref> 是表單目前的值（詳細頁用保存值），<paramref>state</paramref> 是同一份值算的規則狀態。 */
export function annotationWritable(
  f: SchemaField, schema: ModuleSchema, record: DynamicRecord | undefined, values: Record<string, unknown>, state: RuleState,
): boolean {
  if (!isAnnotationField(f, schema.workflow) || !annotationsOpen(schema, record)) return false;
  const fields = schema.blocks.flatMap((b) => b.fields);
  if (state.hidden.has(f.id) || !isWritable(f, state)) return false;
  if (f.lockedBy || record?.lockedBy?.[f.key]) return false;
  if (record?.lockedByReference?.includes(f.key) || record?.approvalLock?.fieldKeys?.includes(f.key)) return false;
  if (lockedFillKeys(fields).has(f.key)) return false;
  return !derivedLocks(fields, values).has(f.key) && !fromUserLocks(fields, values).has(f.key);
}

/** 使用者這次實際能寫的註記欄位；空的就不開「編輯」、不給存。 */
export function writableAnnotations(
  schema: ModuleSchema, record: DynamicRecord | undefined, values?: Record<string, unknown>, state?: RuleState,
): SchemaField[] {
  if (!record) return [];
  const current = values ?? record.values;
  const rules = state ?? ruleStateOf(schema, current, record.values, { skipComputed: true });
  return schema.blocks.flatMap((b) => b.fields).filter((f) => annotationWritable(f, schema, record, current, rules));
}

/** 這筆處於取消類狀態；只在狀態欄位看得到（schema 帶狀態機）時判斷，看不到時一律 false，不推原因（審查 R5）。 */
export function cancelledRecord(schema: ModuleSchema, record: DynamicRecord | undefined): boolean {
  const wf = schema.workflow;
  return !!record && isCancelledState(wf, wf ? record.values[wf.statusFieldKey] : undefined);
}

/**
 * 後端的編輯等級把一般內容鎖住（limited、none，fl1 I-17）：狀態欄位看不到時前端推不出唯讀狀態，詳細頁與表單靠它把整單當成鎖住，
 * 只開實際能寫的註記（審查 R6）。
 */
export function accessLocked(record: DynamicRecord | undefined): boolean {
  return record?.editAccess === 'limited' || record?.editAccess === 'none';
}

/** 後端說這筆沒有任何可執行的編輯（I-17 none）：提示改說「只能檢視」，優先於「已記帳：只能變更狀態」（第四次複審 M3）。 */
export function viewOnly(record: DynamicRecord | undefined): boolean {
  return record?.editAccess === 'none';
}

/**
 * 已記帳、沒有可補欄位的橫幅（#564）：明細還有履約手記可改（<paramref>manualTraceOpen</paramref>）時寫實，不說「只能變更狀態」。
 * 看不到狀態欄位（schema 不帶狀態機）時照舊用一般提示（fl1 I-15、I-17）。
 */
export function postedNoticeKey(schema: ModuleSchema, state: unknown, manualTraceOpen: boolean): string {
  if (!schema.workflow || !manualTraceOpen) return 'ledger.frozenStatusOnly';
  return canAdvance(schema.workflow, state) ? 'ledger.frozenStatusOrTrace' : 'ledger.frozenTraceOnly';
}

/**
 * 已記帳的單明細（含子表）還有可手記的履約格子（s2e §4.13）：後端把它算進 limited（第四次複審 M6），詳細頁的「編輯」照開；
 * 期間鎖定、唯讀狀態、簽核鎖住明細時由呼叫端另外排除（同表單的 manualTraceOpen）。
 */
export function manualTraceRows(record: DynamicRecord | undefined): boolean {
  const rows = Object.values(record?.details ?? {}).flat();
  return rows.some((r) => !!r.manualTraceFields?.length || Object.values(r.details ?? {}).flat().some((s) => !!s.manualTraceFields?.length));
}
