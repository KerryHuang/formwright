import type { AmendingFlag, SchemaWorkflow, Workflow } from './types';

// ---- runtime (from the schema; the backend enforces, this only narrows the UI) ----

/**
 * Status values the status field may offer; undefined means no restriction.
 * Create: only the initial state. Edit: the stored state plus what the current user may move to.
 */
export function selectableStates(
  workflow: SchemaWorkflow | undefined, mode: 'create' | 'edit', current: unknown,
): Set<string> | undefined {
  if (!workflow) return undefined;
  if (mode === 'create') return new Set([workflow.initialState]);
  if (typeof current !== 'string' || !current) return undefined;
  // A move that needs an approval is not a plain save: the server answers 400, so it is only offered via "submit approval".
  // Entering an amending state is its own action with a reason dialog (s2f §4.2), so the status field does not offer it either.
  const amending = new Set(amendTargets(workflow, current));
  return new Set([current, ...workflow.transitions.filter((t) => t.from === current && !t.approval && !amending.has(t.to)).map((t) => t.to)]);
}

export function isReadOnlyState(workflow: SchemaWorkflow | undefined, state: unknown): boolean {
  return !!workflow && workflow.states.some((s) => s.value === state && s.readOnly);
}

/** Whether the current user can move a record out of `state`. */
export function canAdvance(workflow: SchemaWorkflow | undefined, state: unknown): boolean {
  return !!workflow && workflow.transitions.some((t) => t.from === state && !t.approval);
}

/** Amending states (s2f §4) the user may enter from `state`; empty when `state` is itself amending. */
export function amendTargets(workflow: SchemaWorkflow | undefined, state: unknown): string[] {
  if (!workflow) return [];
  const amending = new Set(workflow.states.filter((s) => s.amending).map((s) => s.value));
  if (amending.has(state as string)) return [];
  return workflow.transitions.filter((t) => t.from === state && !t.approval && amending.has(t.to)).map((t) => t.to);
}

/** Target states reachable from `state` only by submitting an approval. */
export function approvalTargets(workflow: SchemaWorkflow | undefined, state: unknown): string[] {
  return workflow ? workflow.transitions.filter((t) => t.from === state && t.approval).map((t) => t.to) : [];
}

/** Intersection where undefined is "everything". */
export function intersectAllowed(a: Set<string> | undefined, b: Set<string> | undefined): Set<string> | undefined {
  if (!a) return b;
  if (!b) return a;
  return new Set([...a].filter((x) => b.has(x)));
}

// ---- designer draft ----

export interface WorkflowDraft {
  statusFieldId: number | null;
  initialOptionId: number | null;
  states: { optionId: number; readOnly: boolean; editable?: boolean; cancelled?: boolean; locksDownstream?: boolean; amending?: AmendingFlag; editGroupIds?: number[] }[];
  transitions: { from: number | null; to: number | null; groupIds: number[]; approval?: Workflow['transitions'][number]['approval']; auto?: Workflow['transitions'][number]['auto'] }[];
}

export const emptyWorkflowDraft = (): WorkflowDraft => ({ statusFieldId: null, initialOptionId: null, states: [], transitions: [] });

export function draftFromWorkflow(w: Workflow | null | undefined): WorkflowDraft {
  return w ? JSON.parse(JSON.stringify(w)) as WorkflowDraft : emptyWorkflowDraft();
}

/** Turning a state off drops the transitions that use it and the initial mark; turning it on adds it. */
export function setStateIncluded(d: WorkflowDraft, optionId: number, included: boolean): WorkflowDraft {
  if (included) {
    return d.states.some((s) => s.optionId === optionId) ? d : { ...d, states: [...d.states, { optionId, readOnly: false }] };
  }
  return {
    ...d,
    initialOptionId: d.initialOptionId === optionId ? null : d.initialOptionId,
    states: d.states.filter((s) => s.optionId !== optionId),
    transitions: d.transitions.filter((t) => t.from !== optionId && t.to !== optionId),
  };
}

export function setStateReadOnly(d: WorkflowDraft, optionId: number, readOnly: boolean): WorkflowDraft {
  const next = { ...d, states: d.states.map((s) => (s.optionId === optionId ? { ...s, readOnly } : s)) };
  // 唯讀狀態不能再設可修改的群組（gr1 §5.2）：勾唯讀就清空
  return readOnly ? setStateEditGroups(next, optionId, null) : setStateLocksDownstream(setStateCancelled(next, optionId, false), optionId, false);
}

/** 可修改的群組（gr1 K-01）：`null` 拿掉鍵（有修改權限的人都能改）；陣列＝只有這些群組（空陣列存檔時由後端擋下）。 */
export function setStateEditGroups(d: WorkflowDraft, optionId: number, groupIds: number[] | null): WorkflowDraft {
  return {
    ...d,
    states: d.states.map((s) => {
      if (s.optionId !== optionId) return s;
      const { editGroupIds: _drop, ...rest } = s;
      return groupIds ? { ...rest, editGroupIds: [...groupIds] } : rest;
    }),
  };
}

/** Off removes the key. Only a read-only, non-cancelled state may lock downstream documents (s2e §4.7 rule 1; the server checks the reopen path). */
export function setStateLocksDownstream(d: WorkflowDraft, optionId: number, locks: boolean): WorkflowDraft {
  return {
    ...d,
    states: d.states.map((s) => {
      if (s.optionId !== optionId) return s;
      const { locksDownstream: _drop, ...rest } = s;
      return locks ? { ...rest, locksDownstream: true } : rest;
    }),
  };
}

/** Off removes the key (the server reads absent as false). A cancelled state is read-only and not the initial one. */
export function setStateCancelled(d: WorkflowDraft, optionId: number, cancelled: boolean): WorkflowDraft {
  return {
    ...d,
    states: d.states.map((s) => {
      if (s.optionId !== optionId) return s;
      const { cancelled: _drop, ...rest } = s;
      if (!cancelled) return rest;
      const { locksDownstream: _lock, ...unlocked } = rest;
      return { ...unlocked, cancelled: true };
    }),
  };
}

export const setInitialState = (d: WorkflowDraft, optionId: number): WorkflowDraft =>
  ({ ...setStateCancelled(d, optionId, false), initialOptionId: optionId });

/** Another status field has other options, so nothing of the old setup carries over. */
export const withStatusField = (d: WorkflowDraft, statusFieldId: number | null): WorkflowDraft =>
  (d.statusFieldId === statusFieldId ? d : { ...emptyWorkflowDraft(), statusFieldId });

/** Request body, or undefined while the draft lacks a status field or an initial state; half-filled transition rows are dropped. */
export function buildWorkflow(d: WorkflowDraft): Workflow | undefined {
  if (d.statusFieldId == null || d.initialOptionId == null) return undefined;
  return {
    statusFieldId: d.statusFieldId,
    initialOptionId: d.initialOptionId,
    // approval / editable are edited elsewhere (approval designer); a save must hand them back untouched.
    states: d.states.map((s) => ({
      optionId: s.optionId, readOnly: s.readOnly,
      ...(s.editable !== undefined && { editable: s.editable }), ...(s.cancelled !== undefined && { cancelled: s.cancelled }),
      ...(s.locksDownstream !== undefined && { locksDownstream: s.locksDownstream }),
      ...(s.amending !== undefined && { amending: s.amending }),
      ...(s.editGroupIds !== undefined && { editGroupIds: [...s.editGroupIds] }),
    })),
    transitions: d.transitions.flatMap((t) => (t.from == null || t.to == null ? []
      // auto 由積木包定義（s2e §4.9）：原樣帶回，後端比對沒變才放行
      : [{ from: t.from, to: t.to, groupIds: [...t.groupIds], ...(t.approval !== undefined && { approval: t.approval }), ...(t.auto && { auto: t.auto }) }])),
  };
}

type DraftTransition = WorkflowDraft['transitions'][number];

/** `null` removes the approval key, so a save sends the transition as a plain one. */
export function setTransitionApproval(d: WorkflowDraft, index: number, approval: DraftTransition['approval'] | null): WorkflowDraft {
  return {
    ...d,
    transitions: d.transitions.map((t, i) => {
      if (i !== index) return t;
      const { approval: _drop, ...rest } = t;
      return approval ? { ...rest, approval } : rest;
    }),
  };
}

/** Off removes the key (the server reads absent as false); an amending state must stay editable, so turning editable off also drops amending. */
export function setStateEditable(d: WorkflowDraft, optionId: number, editable: boolean): WorkflowDraft {
  return {
    ...d,
    states: d.states.map((s) => {
      if (s.optionId !== optionId) return s;
      const { editable: _drop, ...rest } = s;
      if (editable) return { ...rest, editable: true };
      const { amending: _amending, ...plain } = rest;
      return plain;
    }),
  };
}

/** Marks an amending state (s2f §4.1); `null` removes the flag. Marking also makes the state editable. */
export function setStateAmending(d: WorkflowDraft, optionId: number, amending: { reasonRequired: boolean } | null): WorkflowDraft {
  return {
    ...d,
    states: d.states.map((s) => {
      if (s.optionId !== optionId) return s;
      const { amending: _drop, ...rest } = s;
      return amending ? { ...rest, editable: true, amending: { reasonRequired: amending.reasonRequired } } : rest;
    }),
  };
}

/** Whether a draft state is amending, and whether its reason is required. */
export const amendingOf = (s: { amending?: AmendingFlag }): { reasonRequired: boolean } | null =>
  s.amending === undefined ? null : s.amending === true ? { reasonRequired: false } : s.amending;

/** Option ids that some transition in the draft reaches through an approval. */
export const draftTargets = (d: WorkflowDraft): number[] =>
  [...new Set(d.transitions.filter((t) => t.approval?.required && t.to != null).map((t) => t.to as number))];

const comparable = (d: WorkflowDraft) => JSON.stringify({
  s: d.statusFieldId, i: d.initialOptionId,
  // editGroupIds：沒有（不限）和空清單不同；群組順序不算差異（gr1 P2-03）
  st: d.states.map((s) => [s.optionId, s.readOnly, !!s.editable, !!s.cancelled, !!s.locksDownstream, JSON.stringify(amendingOf(s)),
    s.editGroupIds === undefined ? null : [...s.editGroupIds].sort((a, b) => a - b)]),
  tr: d.transitions.map((t) => [t.from, t.to, t.groupIds, t.approval?.required ? t.approval.noMatch : null]),
});

/** Whether the draft differs from the saved server response (server extras such as locked states do not count). */
export const isDraftDirty = (d: WorkflowDraft, saved: Workflow | null | undefined): boolean =>
  comparable(d) !== comparable(draftFromWorkflow(saved));
