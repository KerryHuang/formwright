import type { ExpiryState, ModuleSchema } from 'src/domain/dynamic/types';
import type { Translate } from 'src/i18n/translate';
import { fieldTypeRegistry } from 'src/presentation/dynamic/field-type-registry';

/** 狀態章的內容：只有模組狀態流程的狀態欄有；沒有值就沒有章。顏色取自該值的選項設定。 */
export function statusChipOf(schema: ModuleSchema | undefined, values: Record<string, unknown>, locale: string) {
  const key = schema?.workflow?.statusFieldKey;
  const field = key ? schema!.blocks.flatMap((b) => b.fields).find((f) => f.key === key) : undefined;
  const value = field && values[field.key];
  if (!field || value === undefined || value === null || value === '') return undefined;
  return {
    label: fieldTypeRegistry[field.type].format(value, field, locale),
    color: field.options.find((o) => o.value === value)?.color,
  };
}

/** 快到期、已過期章（s2g5 §10.5）：只照伺服器回的 expiryState，沒有就沒有章，前端不自己算天數。 */
export function expiryChipOf(state: ExpiryState | null | undefined, t: Translate) {
  return state ? { label: t(`dynamic.expiry.${state}`), color: state === 'expired' ? 'negative' : 'warning' } : undefined;
}
