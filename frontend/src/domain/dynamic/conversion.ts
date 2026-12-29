import { completeMap } from './fill';
import type { Conversion, ConversionDefinition, ConversionGroupKey, ConversionLineStatus, ConversionLineWhere, ConvertBody, I18nText } from './types';

export type QuantityError = 'invalid' | 'negative' | 'exceeds';

/** Lines start at what is left (a negative remainder, from a source edited later, starts at 0). */
export function defaultQuantities(lines: ConversionLineStatus[]): Record<number, number> {
  return Object.fromEntries(lines.map((l) => [l.lineId, Math.max(0, l.remaining)]));
}

/**
 * null means fine; 0 is fine (the line is not converted). A blank or NaN input is invalid.
 * No maximum means the reader may not see the tolerance: the server checks the real limit.
 */
export function quantityError(quantity: unknown, maxQuantity: number | undefined): QuantityError | null {
  if (typeof quantity !== 'number' || !Number.isFinite(quantity)) return 'invalid';
  if (quantity < 0) return 'negative';
  return maxQuantity !== undefined && quantity > Math.max(0, maxQuantity) ? 'exceeds' : null;
}

export function quantityErrors(lines: ConversionLineStatus[], quantities: Record<number, unknown>): Map<number, QuantityError> {
  const out = new Map<number, QuantityError>();
  for (const l of lines) {
    const e = quantityError(quantities[l.lineId], l.maxQuantity);
    if (e) out.set(l.lineId, e);
  }
  return out;
}

/** At least one line above 0 and no line in error. */
export function canConvert(lines: ConversionLineStatus[], quantities: Record<number, unknown>): boolean {
  return quantityErrors(lines, quantities).size === 0 && lines.some((l) => (quantities[l.lineId] as number) > 0);
}

/** Request lines; the order is what the server's `lines[i]` error keys index into. */
export function convertLines(lines: ConversionLineStatus[], quantities: Record<number, number>): NonNullable<ConvertBody['lines']> {
  return lines.filter((l) => quantities[l.lineId]! > 0).map((l) => ({ sourceLineId: l.lineId, quantity: quantities[l.lineId]! }));
}

const LINE_KEY = /^(?:lines\[(\d+)\]\.quantity|details\.([^.[\]]+)\[(\d+)\]\.([^.]+))$/;

/**
 * A server error key that belongs to one row of the request: `lines[i].quantity`, or `details.<module>[i].<field>`
 * (the i-th target detail row, built from the i-th sent line).
 */
export function lineErrorKey(key: string): { index: number; module?: string; field?: string } | null {
  const m = LINE_KEY.exec(key);
  if (!m) return null;
  return m[1] !== undefined ? { index: Number(m[1]) } : { index: Number(m[3]), module: m[2]!, field: m[4]! };
}

/** Row errors back to the source line the i-th sent line came from; `describe` words the ones about a target column. */
export function serverLineErrors(
  errors: Record<string, string[]> | undefined, sent: NonNullable<ConvertBody['lines']>,
  describe: (module: string, field: string, messages: string[]) => string[] = (_module, _field, messages) => messages,
): Map<number, string[]> {
  const out = new Map<number, string[]>();
  for (const [key, messages] of Object.entries(errors ?? {})) {
    const at = lineErrorKey(key);
    const line = at ? sent[at.index] : undefined;
    if (!line) continue;
    const worded = at!.module ? describe(at!.module, at!.field!, messages) : messages;
    out.set(line.sourceLineId, [...(out.get(line.sourceLineId) ?? []), ...worded]);
  }
  return out;
}

/** 分組預覽的一組：分組值（伺服器給的顯示文字）與這次要轉的列數。 */
export interface GroupPreviewItem { key: string; label: string; lines: number }

/**
 * 分組拆單的預覽（s4p K-08）：只看這次數量大於 0 的列，依第一次出現的順序列出各組；`blanks` 是分組值空白的列（轉不了，整筆會被擋）。
 * 轉換沒有分組（列上沒有 group）時回 undefined。
 */
export function groupPreview(lines: ConversionLineStatus[], quantities: Record<number, unknown>):
  { groups: GroupPreviewItem[]; blanks: number[] } | undefined {
  if (!lines.some((l) => l.group)) return undefined;
  const groups = new Map<string, GroupPreviewItem>();
  const blanks: number[] = [];
  for (const l of lines) {
    if (!((quantities[l.lineId] as number) > 0)) continue;
    const key = l.group?.key;
    if (key === undefined) { blanks.push(l.lineId); continue; }
    const g = groups.get(key);
    if (g) g.lines += 1;
    else groups.set(key, { key, label: l.group!.label, lines: 1 });
  }
  return { groups: [...groups.values()], blanks };
}

// ---- designer draft ----

export interface MapRow { from: number | null; to: number | null }

export interface ConversionDraft {
  key: string;
  name: I18nText;
  sourceModuleKey: string | null;
  targetModuleKey: string | null;
  active: boolean;
  sourceStates: number[];
  headerSourceFieldId: number | null;
  headerCopy: MapRow[];
  withLines: boolean;
  linesSourceModuleKey: string | null;
  linesTargetModuleKey: string | null;
  sourceLineFieldId: number | null;
  quantityFrom: number | null;
  quantityTo: number | null;
  linesCopy: MapRow[];
  tolerancePercent: number | null;
  /** 轉出後改數量也要檢查上限（K-09）：true＝always（預設）；false＝onConvert。 */
  limitOnSave: boolean;
  /** undefined: the conversion has no line condition; null: the user cleared it. */
  where?: WhereDraft | null;
  /** 依欄位分組：undefined 是沒設定過；null 或空陣列是使用者清掉。未選完的項目 fieldId／to 是 null，送出時伺服器會指出缺什麼。 */
  groupBy?: ConversionGroupKey[] | null;
}

/** A line condition being edited; `fieldId` is null until a dropdown is picked. */
export type WhereDraft = Omit<ConversionLineWhere, 'fieldId'> & { fieldId: number | null };

export const emptyConversionDraft = (): ConversionDraft => ({
  key: '', name: {}, sourceModuleKey: null, targetModuleKey: null, active: true, sourceStates: [],
  headerSourceFieldId: null, headerCopy: [], withLines: false, linesSourceModuleKey: null, linesTargetModuleKey: null,
  sourceLineFieldId: null, quantityFrom: null, quantityTo: null, linesCopy: [], tolerancePercent: null, limitOnSave: true,
});

export function draftFromConversion(c: Conversion): ConversionDraft {
  const d = c.definition;
  const l = d.lines;
  return {
    key: c.key, name: { ...c.name }, sourceModuleKey: c.sourceModuleKey, targetModuleKey: c.targetModuleKey, active: c.active,
    sourceStates: [...d.sourceStates], headerSourceFieldId: d.header.sourceFieldId, headerCopy: d.header.copy.map((m) => ({ ...m })),
    withLines: !!l, linesSourceModuleKey: l?.sourceModuleKey ?? null, linesTargetModuleKey: l?.targetModuleKey ?? null,
    sourceLineFieldId: l?.sourceLineFieldId ?? null, quantityFrom: l?.quantity.from ?? null, quantityTo: l?.quantity.to ?? null,
    linesCopy: l ? l.copy.map((m) => ({ ...m })) : [], tolerancePercent: l?.tolerancePercent ?? null,
    limitOnSave: l?.limit !== 'onConvert',
    ...(l?.where && { where: { ...l.where, optionIds: [...l.where.optionIds] } }),
    ...(l?.groupBy && { groupBy: l.groupBy.map((g) => ({ ...g })) }),
  };
}

/** Request body, or undefined while a required pick is missing (the server validates the rest and its messages are shown as they come). */
export function buildConversion(d: ConversionDraft): Conversion | undefined {
  if (!d.key.trim() || !d.sourceModuleKey || !d.targetModuleKey || d.headerSourceFieldId == null) return undefined;
  let lines: ConversionDefinition['lines'];
  if (d.withLines) {
    if (!d.linesSourceModuleKey || !d.linesTargetModuleKey || d.sourceLineFieldId == null || d.quantityFrom == null || d.quantityTo == null) return undefined;
    lines = {
      sourceModuleKey: d.linesSourceModuleKey, targetModuleKey: d.linesTargetModuleKey, sourceLineFieldId: d.sourceLineFieldId,
      quantity: { from: d.quantityFrom, to: d.quantityTo }, copy: completeMap(d.linesCopy),
      // 0 and blank both mean no tolerance; anything else goes as typed and the server checks the range.
      tolerancePercent: d.tolerancePercent || null,
      // 預設 always 不送（伺服器沒寫就當 always）；關掉檢查才送 onConvert
      ...(!d.limitOnSave && { limit: 'onConvert' as const }),
      // Saving without the condition clears it, so a loaded one always goes back. A half-filled one is sent as is (field 0)
      // so the server says what is missing.
      ...(d.where !== undefined && { where: d.where && { ...d.where, fieldId: d.where.fieldId ?? 0 } }),
      // 載入的分組一定要帶回去（不帶＝清掉）；清空時送 null。表頭彙總（headerFromLines）不帶，後端保留原值。
      ...(d.groupBy !== undefined && { groupBy: d.groupBy?.length ? d.groupBy.map((g) => ({ ...g })) : null }),
    };
  }
  return {
    key: d.key.trim(), name: d.name, sourceModuleKey: d.sourceModuleKey, targetModuleKey: d.targetModuleKey, active: d.active,
    definition: {
      sourceStates: [...d.sourceStates],
      header: { sourceFieldId: d.headerSourceFieldId, copy: completeMap(d.headerCopy) },
      ...(lines && { lines }),
    },
  };
}
