import type { LineOptionColumn, SchemaField } from 'src/domain/dynamic/types';
import { fieldTypeRegistry } from '../field-type-registry';

/**
 * 挑選清單的一格（s3c6 走查 r2）：伺服器給格式設定的金額、計算欄位，用記錄清單與詳情同一個格式化（千分位、有位數來源時不補零，I-69）；
 * 其他欄位與空值照伺服器給的文字。
 */
export function lineOptionCell(text: string | undefined, column: LineOptionColumn, locale: string): string {
  const format = column.format;
  if (!format || text === undefined || text === '') return text ?? '';
  const value = Number(text);
  if (!Number.isFinite(value)) return text;
  // 格式化只看型別與位數設定；位數來源只用來判斷「不補零」，實際來源欄位不需要
  const field = {
    type: format.type,
    config: { scale: format.scale ?? undefined, resultType: format.resultType ?? undefined, scaleFrom: format.scaleFrom ? { fieldId: 0 } : undefined },
  } as unknown as SchemaField;
  return fieldTypeRegistry[format.type].format(value, field, locale);
}
