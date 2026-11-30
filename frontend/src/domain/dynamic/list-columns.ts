import type { ModuleSchema, SchemaField } from './types';

/**
 * 清單預設列出的欄位：勾了「列表顯示」的欄位，依區塊與欄位順序。
 * 呼叫端用 excludeKeys 扣掉另外呈現或每列都一樣的欄（標題欄位、反向關聯分頁指回目標的參照欄位）。
 */
export function listColumnFields(schema: ModuleSchema, excludeKeys: (string | null)[]): SchemaField[] {
  return schema.blocks.flatMap((b) => b.fields).filter((f) => f.config.showInList && !excludeKeys.includes(f.key));
}
