import type { InjectionKey } from 'vue';

/**
 * Provided by the record form in edit mode. An upload is saved on its own and bumps the record's rowVersion,
 * so the form must send the new one on its next save or it would hit a false 409.
 */
export interface AttachmentContext {
  recordId: number | null;
  /** 記錄所屬模組：附件大小上限可逐模組設定（#592）。 */
  moduleKey?: string;
  onUploaded(rowVersion: string): void;
}

export const attachmentContextKey: InjectionKey<AttachmentContext> = Symbol('attachment-context');
