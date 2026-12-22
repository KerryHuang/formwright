import type { SchemaField, SchemaWorkflow } from './types';

/**
 * 入帳後仍可補的註記欄位（fl1 F-01）什麼時候開放：詳細頁的「編輯」與表單共用這一份判斷（審查 P1-07），和後端
 * EventFactLock.AnnotationKeysOf、RecordValueProcessor.IsWorkflowLocked、PeriodLockGuard 同一份規則。
 * 已記帳、唯讀狀態（不是取消類，I-07 B'）、所屬期間已鎖定時，只開註記欄位；取消類狀態與不在可修改群組時照鎖（D-05）。
 * 後端才是守門的，這裡只決定畫面上開不開。
 */
export interface AnnotationContext {
  workflow: SchemaWorkflow | undefined;
  state: unknown;
  stateEditLocked: boolean;
}

export function isCancelledState(workflow: SchemaWorkflow | undefined, state: unknown): boolean {
  return !!workflow && workflow.states.some((s) => s.value === state && !!s.cancelled);
}

/** 標了入帳後仍可補的欄位（狀態欄位不算）。 */
export function isAnnotationField(f: SchemaField, workflow: SchemaWorkflow | undefined): boolean {
  return !!f.config.editableAfterBooking && f.key !== workflow?.statusFieldKey;
}

/** 這筆單鎖住時，註記欄位還開不開（不看有沒有鎖；有沒有可寫的欄位另看 hasWritableAnnotation）。 */
export function annotationOpen(ctx: AnnotationContext): boolean {
  return !ctx.stateEditLocked && !isCancelledState(ctx.workflow, ctx.state);
}

/** 使用者確實能寫的註記欄位：看得到（在 schema 裡）、沒有因權限或貢獻凍結而唯讀。 */
export function hasWritableAnnotation(fields: SchemaField[], workflow: SchemaWorkflow | undefined): boolean {
  return fields.some((f) => isAnnotationField(f, workflow) && !f.config.readOnly && !f.lockedBy);
}
