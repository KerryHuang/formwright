import { pruneCondition } from './condition';
import { formulaFieldIds } from './formula-refs';
import { missingRequired } from './i18n-text';
import type { EffectKind, EventDefinition, EventEffect, EventSetItem, EventTriggerOn, ModuleEvent, OnShort } from './events-ledger';
import type { ConditionNode, I18nText, ModulePermissions } from './types';

/** One row of an effect's mapping: target field ← source field, constant or formula. */
export interface SetDraft {
  to: number | null;
  source: 'from' | 'const' | 'formula';
  side: 'header' | 'line';
  fieldId: number | null;
  expr: string;
  value: unknown;
  allowHiddenSource: boolean;
  /** 積木包定義的 from 附加鍵（row、viaFieldId）：編輯器不改，送出時原樣帶回。 */
  fromExtra?: { row?: boolean; viaFieldId?: number; as?: string };
  /** 積木包定義的查表或取值鏈（s3c K-02）：編輯器不改，沒填常數時送出原樣帶回。 */
  packageSource?: Pick<EventSetItem, 'lookup' | 'chain'>;
}

export interface EffectDraft {
  code: string;
  kind: EffectKind;
  targetModuleKey: string | null;
  each: string | null;
  via: number | null;
  set: SetDraft[];
  ofEvent: string | null;
  ofEffect: string | null;
  /** A custom effect is only viewed here and sent back exactly as stored. */
  custom?: EventEffect;
  /** Came from the saved event: its code is fixed (effects can only be added or removed). */
  saved?: boolean;
  /** 積木包定義的效果鍵（eachWhere、ofRecordFieldId、match／as、明細樣板 lines，以及 claim／release 的 key 系列）：編輯器不改，送出時原樣帶回。 */
  packageKeys?: Pick<EventEffect, PackageKey>;
  /** claim：可用量不足時的處理（s2g4 C-06）。 */
  onShort?: OnShort;
}

const PACKAGE_KEYS = ['eachWhere', 'ofRecordFieldId', 'keyFieldId', 'keyFrom', 'amount', 'altRatio', 'match', 'as', 'lines', 'locksSource', 'inUseHint'] as const;
type PackageKey = typeof PACKAGE_KEYS[number];

/** 佔用類效果（claim／release）：結構由積木包定義，編輯器只顯示、改 onShort。 */
export const isAllocationKind = (kind: EffectKind) => kind === 'claim' || kind === 'release';

export interface EventDraft {
  key: string;
  name: I18nText;
  active: boolean;
  on: EventTriggerOn;
  fromStates: number[];
  toState: number | null;
  watch: number[];
  when?: ConditionNode;
  effects: EffectDraft[];
  /** 積木包定義的補連動設定：編輯器不改，送出時原樣帶回。 */
  catchUp?: EventDefinition['catchUp'];
  /** schedule 的每天執行時間（HH:mm）。 */
  at?: string;
  /** schedule 的處理順序：積木包定義，原樣送回。 */
  orderBy?: number[];
  /** 變更調和模式（只顯示；不送回，後端保留）。 */
  amendMode?: 'resync' | 'ignore';
}

/** 由積木包定義、設計器不能切換的觸發種類。 */
export const isManualTrigger = (on: EventTriggerOn) => on === 'action' || on === 'schedule';
export const SCHEDULE_AT = /^([01]\d|2[0-3]):[0-5]\d$/;

export const emptySet = (): SetDraft => ({
  to: null, source: 'from', side: 'header', fieldId: null, expr: '', value: null, allowHiddenSource: false,
});

export const emptyEffect = (code: string): EffectDraft => ({
  code, kind: 'create', targetModuleKey: null, each: null, via: null, set: [], ofEvent: null, ofEffect: null,
});

export const emptyEventDraft = (): EventDraft => ({
  key: '', name: {}, active: true, on: 'create', fromStates: [], toState: null, watch: [], effects: [],
  catchUp: undefined, at: undefined, orderBy: undefined, amendMode: undefined,
});

/** `effect-1`, `effect-2`, … the first number not taken (a code must stay unique within the event). */
export function nextEffectCode(effects: { code: string }[]): string {
  const taken = new Set(effects.map((e) => e.code));
  let n = 1;
  while (taken.has(`effect-${n}`)) n++;
  return `effect-${n}`;
}

const clone = <T>(v: T): T => JSON.parse(JSON.stringify(v));

function setDraft(s: EventSetItem): SetDraft {
  const base = { ...emptySet(), to: s.to, allowHiddenSource: s.allowHiddenSource };
  if (s.from) {
    const { row, viaFieldId, as } = s.from;
    const extra = { ...(row && { row }), ...(viaFieldId != null && { viaFieldId }), ...(as && { as }) };
    return { ...base, source: 'from', side: s.from.side, fieldId: s.from.fieldId, ...(Object.keys(extra).length && { fromExtra: extra }) };
  }
  if (s.formula) return { ...base, source: 'formula', side: s.formula.side, expr: s.formula.expr };
  if (s.lookup || s.chain) {
    const packageSource: Pick<EventSetItem, 'lookup' | 'chain'> = {};
    if (s.lookup) packageSource.lookup = clone(s.lookup);
    if (s.chain) packageSource.chain = clone(s.chain);
    return { ...base, source: 'const', value: null, packageSource };
  }
  return { ...base, source: 'const', value: s.const ?? null };
}

function packageKeysOf(e: EventEffect): { packageKeys?: Pick<EventEffect, PackageKey> } {
  const keys = Object.fromEntries(PACKAGE_KEYS.filter((k) => e[k] != null).map((k) => [k, clone(e[k])]));
  return Object.keys(keys).length ? { packageKeys: keys as Pick<EventEffect, PackageKey> } : {};
}

function effectDraft(e: EventEffect): EffectDraft {
  if (e.kind === 'custom') return { ...emptyEffect(e.code), kind: 'custom', custom: clone(e), saved: true };
  return {
    saved: true, code: e.code, kind: e.kind, targetModuleKey: e.targetModuleKey ?? null, each: e.each ?? null, via: e.via ?? null,
    set: (e.set ?? []).map(setDraft), ofEvent: e.ofEvent ?? null, ofEffect: e.ofEffect ?? null,
    ...packageKeysOf(e),
    ...(e.onShort && { onShort: e.onShort }),
  };
}

export function draftFromEvent(e: ModuleEvent): EventDraft {
  const t = e.definition.trigger;
  return {
    key: e.key, name: { ...e.name }, active: e.active, on: t.on, fromStates: [...(t.fromStates ?? [])], toState: t.toState ?? null,
    watch: [...(t.watch ?? [])], ...(e.definition.when && { when: clone(e.definition.when) }), effects: e.definition.effects.map(effectDraft),
    catchUp: e.definition.catchUp ? clone(e.definition.catchUp) : undefined,
    at: t.at, orderBy: t.orderBy ? [...t.orderBy] : undefined, amendMode: e.definition.amend?.mode,
  };
}

const filled = (v: unknown) => v !== undefined && v !== null && v !== '';

export function setIsComplete(s: SetDraft): boolean {
  if (s.to == null) return false;
  if (s.source === 'from') return s.fieldId != null || !!s.fromExtra?.row;
  if (s.source === 'formula') return !!s.expr.trim();
  return filled(s.value) || !!s.packageSource;
}

function buildSet(s: SetDraft, header: boolean): EventSetItem {
  // An update effect has no detail rows to read from.
  const side = header ? 'header' : s.side;
  if (s.source === 'from') {
    return { to: s.to!, from: { side, fieldId: s.fieldId ?? 0, ...s.fromExtra }, allowHiddenSource: s.allowHiddenSource };
  }
  if (s.source === 'formula') return { to: s.to!, formula: { side, expr: s.expr.trim() }, allowHiddenSource: s.allowHiddenSource };
  if (s.packageSource && !filled(s.value)) return { to: s.to!, ...clone(s.packageSource), allowHiddenSource: s.allowHiddenSource };
  return { to: s.to!, const: s.value, allowHiddenSource: false };
}


/** The effect to send, or undefined while a required pick is missing. */
function buildEffect(e: EffectDraft): EventEffect | undefined {
  if (e.custom) return clone(e.custom);
  if (!e.code.trim() || !e.targetModuleKey) return undefined;
  const base = { code: e.code.trim(), kind: e.kind, targetModuleKey: e.targetModuleKey, ...(e.packageKeys && clone(e.packageKeys)) };
  if (e.kind === 'reverse') {
    return e.ofEvent && e.ofEffect ? { ...base, ofEvent: e.ofEvent, ofEffect: e.ofEffect } : undefined;
  }
  if (!e.set.every(setIsComplete)) return undefined;
  if (e.kind === 'update') {
    return e.via == null ? undefined : { ...base, via: e.via, set: e.set.map((s) => buildSet(s, true)) };
  }
  const onShort = e.kind === 'claim' && e.onShort ? { onShort: e.onShort } : {};
  return { ...base, ...(e.each && { each: e.each }), ...onShort, set: e.set.map((s) => buildSet(s, false)) };
}

/**
 * Request body, or undefined while a required pick is missing (the server validates the rest and its messages are shown as they come).
 * `originalName`: the loaded name when editing (a copy); required locales are only enforced when the name is new or changed.
 */
export function buildEvent(d: EventDraft, sourceModuleKey: string, originalName?: I18nText): ModuleEvent | undefined {
  if (!d.key.trim() || missingRequired(d.name, originalName).length) return undefined;
  if (d.on === 'transition' && d.toState == null) return undefined;
  if (d.on === 'schedule' && !SCHEDULE_AT.test(d.at ?? '')) return undefined;
  const effects = d.effects.map(buildEffect);
  if (effects.some((e) => !e)) return undefined;
  const from = d.fromStates.length ? { fromStates: [...d.fromStates] } : {};
  const trigger = d.on === 'transition'
    ? { on: d.on, ...from, toState: d.toState! }
    : d.on === 'update' ? { on: d.on, ...(d.watch.length && { watch: [...d.watch] }) }
    : d.on === 'action' ? { on: d.on, ...from }
    : d.on === 'schedule' ? { on: d.on, ...from, at: d.at!, ...(d.orderBy?.length && { orderBy: [...d.orderBy] }) }
    : { on: d.on };
  const when = pruneCondition(d.when);
  return {
    key: d.key.trim(), name: d.name, sourceModuleKey, active: d.active,
    definition: { trigger, ...(when && { when }), effects: effects as EventEffect[], ...(d.catchUp && { catchUp: clone(d.catchUp) }) },
  };
}

/**
 * 實際要送出的 payload（buildEvent 的結果）有任一對應帶「允許複製被隱藏的值」（含原樣送回的自訂效果）：存檔要「權限設定」。
 * 看 payload 不看草稿：常值對應的旗標、沖銷效果附帶的 set 送出時都不帶旗標，不該擋。
 */
export const usesAllowHiddenSource = (body: ModuleEvent | undefined): boolean =>
  !!body?.definition.effects.some((e) => (e.set ?? []).some((s) => s.allowHiddenSource));

// ---- hidden source fields ----

/** Fields hidden for at least one group: copying them elsewhere needs the designer's explicit consent. */
export function hiddenFieldIds(p: ModulePermissions | undefined): Set<number> {
  return new Set((p?.fields ?? []).filter((f) => f.access === 'hidden').map((f) => f.fieldId));
}

export { formulaFieldIds };

/** True when the mapping reads a field of `hidden` (pass the set of the side the row reads from). */
export function usesHiddenSource(s: SetDraft, hidden: Set<number>): boolean {
  if (s.source === 'from') return s.fieldId != null && hidden.has(s.fieldId);
  if (s.source === 'formula') return formulaFieldIds(s.expr).some((id) => hidden.has(id));
  return false;
}

// ---- server errors ----

export interface EffectErrors { own: string[]; set: Map<number, string[]> }
export interface EventErrors {
  key: string[];
  name: string[];
  trigger: string[];
  when: string[];
  effects: Map<number, EffectErrors>;
  /** Everything else, e.g. a cycle through several events or a limit. */
  general: string[];
}

/** Sorts 400 `errors` (keys like `definition.effects[0].set[1].to`) by the input they belong to. */
export function groupEventErrors(errors: Record<string, string[]> | undefined): EventErrors {
  const out: EventErrors = { key: [], name: [], trigger: [], when: [], effects: new Map(), general: [] };
  const effect = (i: number) => {
    if (!out.effects.has(i)) out.effects.set(i, { own: [], set: new Map() });
    return out.effects.get(i)!;
  };
  for (const [k, messages] of Object.entries(errors ?? {})) {
    const set = /^definition\.effects\[(\d+)\]\.set\[(\d+)\]/i.exec(k);
    const eff = /^definition\.effects\[(\d+)\]/i.exec(k);
    if (set) {
      const rows = effect(Number(set[1])).set;
      rows.set(Number(set[2]), [...(rows.get(Number(set[2])) ?? []), ...messages]);
    } else if (eff) effect(Number(eff[1])).own.push(...messages);
    else if (/^definition\.trigger/i.test(k)) out.trigger.push(...messages);
    else if (/^definition\.when/i.test(k)) out.when.push(...messages);
    else if (/^key/i.test(k)) out.key.push(...messages);
    else if (/^name/i.test(k)) out.name.push(...messages);
    else out.general.push(...messages);
  }
  return out;
}
