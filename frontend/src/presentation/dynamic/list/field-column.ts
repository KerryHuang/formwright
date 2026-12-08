import type { QTableColumn } from 'quasar';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { DynamicRecord, FieldType, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { fieldTypeRegistry } from 'src/presentation/dynamic/field-type-registry';
import { isNumericField } from 'src/presentation/dynamic/numeric-field';
import { referenceView } from 'src/presentation/dynamic/reference-display';

/** 單號欄掛 code（各風格都用等寬字）；數值欄掛 cell-code：指令台風格用等寬字對齊，其他風格不受影響。 */
const CODE_TYPES = new Set<FieldType>(['integer', 'decimal', 'currency', 'percent', 'rollup', 'formula']);
export const cellClass = (type: FieldType) => (type === 'autonumber' ? 'code' : CODE_TYPES.has(type) ? 'cell-code' : undefined);

/** 一個欄位的表格欄（列表頁與反向關聯分頁共用）；參照欄顯示目標的文字。 */
export function fieldColumn(f: SchemaField, t: (key: string) => string, locale: string): QTableColumn<DynamicRecord> {
  return {
    name: f.key, label: resolveI18n(f.label, locale), align: isNumericField(f) ? 'right' : 'left', sortable: f.config.isSortable,
    classes: cellClass(f.type),
    field: (r) => (f.type === 'reference' && referenceView(r, f, t)?.text) || fieldTypeRegistry[f.type].format(r.values[f.key], f, locale),
  };
}

/** q-table 交給卡片版的一欄。 */
export type CardColumn = { name: string; label: string; value: unknown; classes?: unknown };

/** 手機卡片：標題與流程狀態放在標題列，其餘欄以欄名／值排在下面（空值不顯示）。 */
export function cardColumnsOf(cols: CardColumn[], schema: ModuleSchema | undefined): CardColumn[] {
  const inHeader = new Set(['title', schema?.titleFieldKey, schema?.workflow?.statusFieldKey]);
  return cols.filter((c) => !inHeader.has(c.name) && c.value !== '');
}

/** 系統自動寫入的來源身分前綴：外部資料來源（匯率自動更新等）以 `feed:<App.Id>.<code>` 寫入記錄；對應成通用文字，不寫死模組。 */
const FEED_IDENTITY_PREFIX = 'feed:';

/** 記錄修改者的顯示文字：外部資料來源顯示「資料自動更新」，其他身分原樣顯示。 */
export function modifierLabel(userId: string | null | undefined, t: (key: string) => string): string {
  if (!userId) return '';
  return userId.startsWith(FEED_IDENTITY_PREFIX) ? t('dynamic.modifiedByFeed') : userId;
}

/** 修改者欄：只在目前這頁有記錄是外部資料來源寫入時才出現（一般列表不多一欄）。 */
export function modifierColumns(rows: readonly DynamicRecord[], t: (key: string) => string): QTableColumn<DynamicRecord>[] {
  if (!rows.some((r) => r.modifiedUserId?.startsWith(FEED_IDENTITY_PREFIX))) return [];
  return [{ name: 'modifiedBy', label: t('dynamic.modifiedBy'), align: 'left', field: (r) => modifierLabel(r.modifiedUserId, t) }];
}
