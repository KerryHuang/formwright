import { evaluateRules, type RuleState } from 'src/domain/dynamic/rule-engine';
import { compactI18n } from 'src/domain/dynamic/i18n-text';
import type { ConditionNode, ModuleSchema, SchemaRule } from 'src/domain/dynamic/types';
import { businessToday } from 'src/domain/dynamic/business-time';
import { normalizeForRules } from './field-type-registry';

/** Business-time-zone yyyy-MM-dd (policy locale.timeZone), same as the backend. */
export function todayBusiness(now = new Date()): string {
  return businessToday(now);
}

export const COMPUTED = new Set(['formula', 'autonumber', 'rollup']);

function referencedIds(node: ConditionNode, out: number[] = []): number[] {
  if ('all' in node) node.all.forEach((c) => referencedIds(c, out));
  else if ('any' in node) node.any.forEach((c) => referencedIds(c, out));
  else {
    out.push(node.field);
    const v = node.value;
    if (v !== null && typeof v === 'object' && !Array.isArray(v) && 'fieldRef' in v) out.push(Number((v as { fieldRef: unknown }).fieldRef));
  }
  return out;
}

/** Whether a rule is one `skipComputed` leaves out: its condition looks at a formula, autonumber or rollup field. */
function computedRuleTest(schema: ModuleSchema): (r: SchemaRule) => boolean {
  const computedIds = new Set(schema.blocks.flatMap((b) => b.fields).filter((f) => COMPUTED.has(f.type)).map((f) => f.id));
  return (r) => referencedIds(r.condition).some((id) => computedIds.has(id));
}

/**
 * Field ids whose required wording only the server can tell: a Required rule with a message targets them and `skipComputed`
 * leaves it out, so a client-side required error could show the generic text instead.
 */
export function serverWordedRequiredIds(schema: ModuleSchema): Set<number> {
  const skipped = computedRuleTest(schema);
  const targets = new Set(schema.rules.filter((r) => r.kind === 'required' && compactI18n(r.message) && skipped(r)).flatMap((r) => r.targets));
  return new Set(schema.blocks.flatMap((b) => b.fields).filter((f) => targets.has(`field:${f.id}`)).map((f) => f.id));
}

/**
 * Rule state for a form model or stored record; `stored` is undefined on create (ReadOnly never holds then).
 * With `skipComputed` (the form), rules whose condition references a formula, autonumber or rollup field are not evaluated:
 * the client never computes those values, so the server judges such rules on save.
 */
export function ruleStateOf(
  schema: ModuleSchema, current: Record<string, unknown>, stored: Record<string, unknown> | undefined,
  { skipComputed = false } = {},
): RuleState {
  const fields = schema.blocks.flatMap((b) => b.fields);
  const skipped = computedRuleTest(schema);
  const rules = skipComputed ? schema.rules.filter((r) => !skipped(r)) : schema.rules;
  const normalized = (values: Record<string, unknown>) =>
    Object.fromEntries(fields.map((f) => [f.key, normalizeForRules(values[f.key], f.type)]));
  return evaluateRules(
    rules, normalized(current), stored && normalized(stored), fields,
    schema.blocks.map((b) => ({ id: b.id, fieldIds: b.fields.map((f) => f.id) })), todayBusiness(),
  );
}

/** Field the user can type into; permission read-only is already folded into `config.readOnly` by the backend schema (GetModuleSchemaHandler). */
export function isWritable(f: { id: number; type: string; config: { readOnly: boolean } }, state: RuleState): boolean {
  return !state.readOnlyAll && !state.readOnly.has(f.id) && !f.config.readOnly && !COMPUTED.has(f.type);
}
