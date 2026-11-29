import type { ModuleSchema } from './types';

/** 記錄標題本身就是單號（標題欄是自動編號、沒有標題範本）：畫面上用等寬字（.code）。 */
export function isCodeTitle(schema: ModuleSchema): boolean {
  if (schema.hasTitleTemplate) return false;
  return schema.blocks.some((b) => b.fields.some((f) => f.key === schema.titleFieldKey && f.type === 'autonumber'));
}
