import listOperators from '../../../../shared/list-filter-operators.json';
import type { FilterOperator } from './types';

const TABLE = listOperators as Record<string, FilterOperator[]>;

/** 只在清單、檢視、報表篩選可用的運算子（依欄位型別；shared/list-filter-operators.json）。規則、檢查、事件條件走 shared/filter-operators.json，不含這些。 */
export const listOnlyOperators = (type: string): FilterOperator[] => TABLE[type] ?? [];

/** 「是我」「帳號啟用中」這類依讀者或帳號當下狀態才有答案的運算子。 */
export const isViewerOperator = (op: string): boolean => Object.values(TABLE).some((ops) => ops.includes(op as FilterOperator));
