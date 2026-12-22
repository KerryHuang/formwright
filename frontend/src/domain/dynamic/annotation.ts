import type { SchemaField, SchemaWorkflow } from './types';

/**
 * 入帳後仍可補的註記欄位（fl1 F-01）的基本判斷，和後端 EventFactLock.AnnotationKeysOf、Workflow.IsCancelled 同一份規則。
 * 詳細頁與表單「開不開、哪幾欄能寫」共用 presentation/dynamic/annotation-access（審查 P1-07、N7）。後端才是守門的。
 */
export function isCancelledState(workflow: SchemaWorkflow | undefined, state: unknown): boolean {
  return !!workflow && workflow.states.some((s) => s.value === state && !!s.cancelled);
}

/** 標了入帳後仍可補的欄位（狀態欄位不算）。 */
export function isAnnotationField(f: SchemaField, workflow: SchemaWorkflow | undefined): boolean {
  return !!f.config.editableAfterBooking && f.key !== workflow?.statusFieldKey;
}
