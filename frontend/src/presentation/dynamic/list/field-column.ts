import type { QTableColumn } from 'quasar';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import type { DynamicRecord, FieldType, ModuleSchema, SchemaField } from 'src/domain/dynamic/types';
import { atRecordScale, fieldTypeRegistry } from 'src/presentation/dynamic/field-type-registry';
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
    field: (r) => (f.type === 'reference' && referenceView(r, f, t)?.text) || fieldTypeRegistry[f.type].format(r.values[f.key], atRecordScale(f, r), locale),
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

/** 系統身分：系統寫入（事件效果、排程）記成空字串，系統動作記成 `system`（後端 ApprovalEngine.SystemActor）。 */
const SYSTEM_IDENTITIES = new Set(['', 'system']);

/** 記錄修改者的顯示文字：外部資料來源顯示「資料自動更新」、系統身分顯示「系統」，其他身分原樣顯示（列表回應沒有使用者顯示名稱）。 */
export function modifierLabel(userId: string | null | undefined, t: (key: string) => string): string {
  if (userId == null) return '';
  if (userId.startsWith(FEED_IDENTITY_PREFIX)) return t('dynamic.modifiedByFeed');
  return SYSTEM_IDENTITIES.has(userId) ? t('dynamic.modifiedBySystem') : userId;
}

/** 修改者欄：只在有外部資料來源寫入的模組出現（schema 的 feedTarget），不看當頁資料，翻頁時欄位不會忽隱忽現。 */
export function modifierColumns(schema: Pick<ModuleSchema, 'feedTarget'> | undefined, t: (key: string) => string): QTableColumn<DynamicRecord>[] {
  if (!schema?.feedTarget) return [];
  return [{ name: 'modifiedBy', label: t('dynamic.modifiedBy'), align: 'left', field: (r) => modifierLabel(r.modifiedUserId, t) }];
}
