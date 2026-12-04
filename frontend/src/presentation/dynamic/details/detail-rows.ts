import { isAutoValue } from 'src/domain/dynamic/default-chain';
import { lockedFillKeys } from 'src/domain/dynamic/fill';
import { resolveI18n } from 'src/domain/dynamic/i18n-text';
import { clearChildren } from 'src/domain/dynamic/parent-filter';
import type { RuleState } from 'src/domain/dynamic/rule-engine';
import type { DetailRowPayload, DynamicRecord, ModuleSchema, ReferenceInfo, SchemaDetail, SchemaField } from 'src/domain/dynamic/types';
import { currentLocale, joinList, type Translate } from 'src/i18n/translate';
import { buildZodSchema } from '../build-zod-schema';
import { defaultValueOf } from '../field-type-registry';
import { isWritable, ruleStateOf } from '../rule-state';

/** One detail row in the form; kept outside vee-validate (DynamicField binds top-level field keys). */
export type DetailRowState = {
  uid: string;
  id?: number;
  rowVersion?: string;
  values: Record<string, unknown>;
  /** Stored values of an existing row: the change-detection baseline and what ReadOnly rules look at. */
  original?: Record<string, unknown>;
  deleted: boolean;
  /** Reference titles of an existing row, for PopupSelect. */
  references?: Record<string, ReferenceInfo>;
  /** Fulfillment fields the server says this row may take a manual value for (they are read-only otherwise). */
  manualTraceFields?: string[];
  /** 帶值鏈上次自動帶入的值（s2f §8.1，只在畫面記憶體、不存）：值還等於它的欄位不算手改，存檔不送、交後端重新求值。 */
  chained?: Record<string, unknown>;
  /** 使用者在畫面上動過的欄位：列預覽的結果不覆蓋它們。 */
  touched?: string[];
};

let seq = 0;
const nextUid = () => `row${++seq}`;

export function toRowStates(rows: DynamicRecord[] | undefined): DetailRowState[] {
  return (rows ?? []).map((r) => ({
    uid: nextUid(), id: r.id, rowVersion: r.rowVersion, values: { ...r.values }, original: r.values, deleted: false, references: r.references,
    ...(r.manualTraceFields?.length && { manualTraceFields: r.manualTraceFields }),
  }));
}

/** `headerValues` (by field key) and `headerFields` resolve a field's parentDefaultFieldId to the header's current value. */
export function newRowState(detail: SchemaDetail, headerValues?: Record<string, unknown>, headerFields?: SchemaField[]): DetailRowState {
  const fromHeader = (f: SchemaField) => {
    const id = f.config.parentDefaultFieldId;
    const key = id == null ? undefined : headerFields?.find((h) => h.id === id)?.key;
    return key ? headerValues?.[key] : undefined;
  };
  return {
    uid: nextUid(), deleted: false,
    values: Object.fromEntries(detail.fields.map((f) => [f.key, fromHeader(f) ?? defaultValueOf(f) ?? null])),
  };
}

// undefined and null are the same "no value", like the header form.
const same = (a: unknown, b: unknown) => JSON.stringify(a ?? null) === JSON.stringify(b ?? null);
const changedKeys = (r: DetailRowState) =>
  [...new Set([...Object.keys(r.values), ...Object.keys(r.original ?? {})])].filter((k) => !same(r.values[k], r.original?.[k]));
/** Rows the server will see: new ones and changed existing ones (deleted rows are not validated). */
const isSent = (r: DetailRowState) => !r.deleted && (r.id === undefined || changedKeys(r).length > 0);

export function buildDetailPayload(rows: DetailRowState[]): { items: DetailRowPayload[]; uidAt: string[] } {
  const items: DetailRowPayload[] = [];
  const uidAt: string[] = [];
  for (const r of rows) {
    let item: DetailRowPayload | undefined;
    const manual = (k: string) => !isAutoValue(k, r.values, r.chained);
    if (r.id === undefined) item = r.deleted ? undefined : { values: Object.fromEntries(Object.entries(r.values).filter(([k]) => manual(k))) };
    else if (r.deleted) item = { id: r.id, rowVersion: r.rowVersion!, _delete: true };
    else {
      const changed = changedKeys(r).filter(manual);
      if (changed.length) {
        // 手改回原值（例：換成打之後把單價打回原本的箱價）也要送，否則伺服器照單位重算
        const reverted = (r.touched ?? []).filter((k) => !changed.includes(k) && manual(k) && (r.values[k] ?? '') !== '' && same(r.values[k], r.original?.[k]));
        item = {
          id: r.id, rowVersion: r.rowVersion!, values: Object.fromEntries([...new Set([...changed, ...reverted])].map((k) => [k, r.values[k] ?? null])),
          ...(reverted.length && { manualKeys: [...new Set(reverted)] }),
        };
      }
    }
    if (item) {
      items.push(item);
      uidAt.push(r.uid);
    }
  }
  return { items, uidAt };
}

const KEY = /^details\.([^[\]]+)\[(\d+)\]\.(.+)$/;

/** `details.{childKey}[{i}].{fieldKey}` split up; undefined for any other key (e.g. `details.{childKey}` alone). */
export function parseDetailKey(key: string): { childKey: string; index: number; fieldKey: string } | undefined {
  const m = KEY.exec(key);
  return m ? { childKey: m[1]!, index: Number(m[2]), fieldKey: m[3]! } : undefined;
}

/** Server errors of one detail module as row uid -> field key (`_record` for the row) -> message. */
export function rowErrors(errors: Record<string, string[]> | undefined, childKey: string, uidAt: string[]): Map<string, Record<string, string>> {
  const out = new Map<string, Record<string, string>>();
  for (const [key, messages] of Object.entries(errors ?? {})) {
    const p = parseDetailKey(key);
    const uid = p && p.childKey === childKey ? uidAt[p.index] : undefined;
    if (!uid) continue;
    out.set(uid, { ...out.get(uid), [p!.fieldKey]: messages.join('；') });
  }
  return out;
}

/** The detail as a one-block module schema, for the shared rule and zod helpers. */
function asSchema(detail: SchemaDetail): ModuleSchema {
  return {
    key: detail.moduleKey, programCode: '', name: detail.name, titleFieldKey: detail.titleFieldKey, version: 0,
    permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
    blocks: [{ id: 0, label: {}, collapsed: false, columns: 1, fields: detail.fields }], rules: detail.rules,
  };
}

/** Rule state of one row; ReadOnly rules look at the row's stored values only, like the header form. */
export function rowRuleState(detail: SchemaDetail, row: DetailRowState): RuleState {
  return ruleStateOf(asSchema(detail), row.values, row.original, { skipComputed: true });
}

/** 欄位小數位換成這一列實際的位數。 */
export function withScales(detail: SchemaDetail, scales?: Record<string, number>): SchemaDetail {
  if (!scales) return detail;
  return { ...detail, fields: detail.fields.map((f) => (scales[f.key] === undefined ? f : { ...f, config: { ...f.config, scale: scales[f.key]! } })) };
}

/** Client checks of the rows that will be sent; row uid -> field key (`_record` for the row) -> first message. */
export function validateRows(
  detail: SchemaDetail, rows: DetailRowState[], locale = currentLocale(), t?: Translate,
  /** 列預覽回的逐列小數位（列 uid → 欄位 key → 位數）。 */
  scales?: Map<string, Record<string, number>>,
): Map<string, Record<string, string>> {
  const out = new Map<string, Record<string, string>>();
  for (const r of rows.filter(isSent)) {
    const existing = r.original && ({ values: r.original } as DynamicRecord);
    const storedRuleState = r.original && ruleStateOf(asSchema(detail), r.original, r.original, { skipComputed: true });
    const schema = asSchema(withScales(detail, scales?.get(r.uid)));
    const result = buildZodSchema(schema, existing ? 'edit' : 'create', existing, rowRuleState(detail, r), { storedRuleState, locale, t })
      .safeParse(r.values);
    if (result.success) continue;
    const errs: Record<string, string> = {};
    for (const issue of result.error.issues) {
      const key = String(issue.path[0] ?? '_record');
      errs[key] ??= issue.message;
    }
    out.set(r.uid, errs);
  }
  return out;
}

/** Parent filter in one row: empties the children of `changed` row fields and of `headerChanged` header fields; locked cells stay. */
export function clearRowChildren(detail: SchemaDetail, row: DetailRowState, changed: string[], headerChanged?: Set<string>) {
  const state = rowRuleState(detail, row);
  const locked = lockedFillKeys(detail.fields);
  const result = row.deleted || state.readOnlyAll ? { patch: {}, cleared: [] }
    : clearChildren(detail.fields, row.values, changed, (f) => isWritable(f, state) && !locked.has(f.key), { headerChanged, baseline: row.original });
  return { ...result, row: result.cleared.length ? { ...row, values: { ...row.values, ...result.patch } } : row };
}

/** One message for everything a parent change emptied: "{children} cleared because {parent} changed". */
export function notifyParentCleared(
  notify: (o: { type: string; message: string }) => unknown, cleared: SchemaField[], locale: string, t: Translate,
) {
  const parent = cleared[0]?.reference?.parent;
  if (!parent) return;
  const names = [...new Set(cleared.map((f) => resolveI18n(f.label, locale)))];
  notify({ type: 'info', message: t('dynamic.reference.parentCleared', { fields: joinList(names, locale), parent: resolveI18n(parent.label, locale) }) });
}
