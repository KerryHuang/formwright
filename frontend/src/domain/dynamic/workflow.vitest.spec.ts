import { describe, expect, it } from 'vitest';
import type { SchemaWorkflow } from './types';
import {
  approvalTargets, buildWorkflow, canAdvance, draftFromWorkflow, emptyWorkflowDraft, intersectAllowed, isReadOnlyState, selectableStates,
  draftTargets, isDraftDirty, setStateEditable, setStateIncluded, setStateReadOnly, setTransitionApproval, withStatusField,
  amendTargets, setStateAmending, setStateEditGroups,
} from './workflow';

const wf: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: true }, { value: 'opt_13', readOnly: true }],
  transitions: [{ from: 'opt_11', to: 'opt_12' }, { from: 'opt_12', to: 'opt_13' }],
};

describe('selectableStates', () => {
  it('has no restriction without a workflow', () => {
    expect(selectableStates(undefined, 'edit', 'opt_11')).toBeUndefined();
  });
  it('offers only the initial state on create', () => {
    expect([...selectableStates(wf, 'create', null)!]).toEqual(['opt_11']);
  });
  it('offers the current state plus the reachable ones on edit', () => {
    expect([...selectableStates(wf, 'edit', 'opt_11')!].sort()).toEqual(['opt_11', 'opt_12']);
    expect([...selectableStates(wf, 'edit', 'opt_12')!].sort()).toEqual(['opt_12', 'opt_13']);
  });
  it('offers only the current state when the user may not advance it', () => {
    expect([...selectableStates(wf, 'edit', 'opt_13')!]).toEqual(['opt_13']);
  });
  it('has no restriction on edit when the stored state is empty', () => {
    expect(selectableStates(wf, 'edit', null)).toBeUndefined();
  });
});

const approvalWf: SchemaWorkflow = {
  statusFieldKey: 'f_5', initialState: 'opt_11',
  states: [{ value: 'opt_11', readOnly: false }, { value: 'opt_12', readOnly: true }, { value: 'opt_13', readOnly: false }],
  transitions: [{ from: 'opt_11', to: 'opt_12', approval: true }, { from: 'opt_11', to: 'opt_13' }],
};

describe('approval transitions', () => {
  it('selectableStates excludes approval targets', () => {
    expect([...selectableStates(approvalWf, 'edit', 'opt_11')!].sort()).toEqual(['opt_11', 'opt_13']);
  });
  it('canAdvance ignores approval transitions', () => {
    expect(canAdvance({ ...approvalWf, transitions: [{ from: 'opt_11', to: 'opt_12', approval: true }] }, 'opt_11')).toBe(false);
    expect(canAdvance(approvalWf, 'opt_11')).toBe(true);
  });
  it('approvalTargets lists only approval transitions from the state', () => {
    expect(approvalTargets(approvalWf, 'opt_11')).toEqual(['opt_12']);
    expect(approvalTargets(approvalWf, 'opt_13')).toEqual([]);
    expect(approvalTargets(undefined, 'opt_11')).toEqual([]);
  });
});

describe('state helpers', () => {
  it('reads readOnly and advance per state', () => {
    expect(isReadOnlyState(wf, 'opt_11')).toBe(false);
    expect(isReadOnlyState(wf, 'opt_12')).toBe(true);
    expect(isReadOnlyState(undefined, 'opt_12')).toBe(false);
    expect(canAdvance(wf, 'opt_12')).toBe(true);
    expect(canAdvance(wf, 'opt_13')).toBe(false);
    expect(canAdvance(undefined, 'opt_11')).toBe(false);
  });
  it('intersects allowed sets with undefined meaning everything', () => {
    expect(intersectAllowed(undefined, undefined)).toBeUndefined();
    expect([...intersectAllowed(new Set(['a', 'b']), undefined)!]).toEqual(['a', 'b']);
    expect([...intersectAllowed(undefined, new Set(['a']))!]).toEqual(['a']);
    expect([...intersectAllowed(new Set(['a', 'b']), new Set(['b', 'c']))!]).toEqual(['b']);
  });
});

describe('workflow draft', () => {
  const draft = draftFromWorkflow({
    statusFieldId: 5, initialOptionId: 11,
    states: [{ optionId: 11, readOnly: false }, { optionId: 12, readOnly: true }],
    transitions: [{ from: 11, to: 12, groupIds: [3] }],
  });

  it('starts empty without a saved workflow', () => {
    expect(draftFromWorkflow(null)).toEqual(emptyWorkflowDraft());
  });
  it('turning a state off drops its transitions and the initial mark', () => {
    const next = setStateIncluded(draft, 11, false);
    expect(next.states.map((s) => s.optionId)).toEqual([12]);
    expect(next.initialOptionId).toBeNull();
    expect(next.transitions).toEqual([]);
    expect(draft.transitions).toHaveLength(1); // the input is not mutated
  });
  it('turning a state on adds it once, not read-only', () => {
    const next = setStateIncluded(draft, 13, true);
    expect(next.states.at(-1)).toEqual({ optionId: 13, readOnly: false });
    expect(setStateIncluded(next, 13, true)).toBe(next);
  });
  it('sets readOnly on one state', () => {
    expect(setStateReadOnly(draft, 11, true).states.map((s) => s.readOnly)).toEqual([true, true]);
  });
  it('resets everything when the status field changes', () => {
    expect(withStatusField(draft, 5)).toBe(draft);
    expect(withStatusField(draft, 6)).toEqual({ ...emptyWorkflowDraft(), statusFieldId: 6 });
  });
  it('builds the body and drops half-filled transition rows', () => {
    const withHalf = { ...draft, transitions: [...draft.transitions, { from: 12, to: null, groupIds: [] }] };
    expect(buildWorkflow(withHalf)).toEqual({
      statusFieldId: 5, initialOptionId: 11,
      states: [{ optionId: 11, readOnly: false }, { optionId: 12, readOnly: true }],
      transitions: [{ from: 11, to: 12, groupIds: [3] }],
    });
  });
  it('buildWorkflow keeps approval and editable', () => {
    const saved = {
      statusFieldId: 5, initialOptionId: 11,
      states: [{ optionId: 11, readOnly: false }, { optionId: 12, readOnly: true, editable: true }],
      transitions: [{ from: 11, to: 12, groupIds: [3], approval: { required: true, noMatch: 'direct' as const } }],
    };
    expect(buildWorkflow(draftFromWorkflow(saved))).toEqual(saved);
  });
  it('buildWorkflow leaves the keys out when the draft has none', () => {
    const body = buildWorkflow(draft)!;
    expect(Object.keys(body.states[0]!)).toEqual(['optionId', 'readOnly']);
    expect(Object.keys(body.transitions[0]!)).toEqual(['from', 'to', 'groupIds']);
  });
  it('builds nothing without a status field or an initial state', () => {
    expect(buildWorkflow(emptyWorkflowDraft())).toBeUndefined();
    expect(buildWorkflow({ ...draft, initialOptionId: null })).toBeUndefined();
  });
});

describe('approval and editable edits', () => {
  const saved = {
    statusFieldId: 5, initialOptionId: 11,
    states: [{ optionId: 11, readOnly: false }, { optionId: 12, readOnly: true }],
    transitions: [{ from: 11, to: 12, groupIds: [3] }, { from: 12, to: 11, groupIds: [] }],
  };
  const draft = draftFromWorkflow(saved);

  it('setTransitionApproval on sets required with block', () => {
    const next = setTransitionApproval(draft, 0, { required: true, noMatch: 'block' });
    expect(next.transitions[0]!.approval).toEqual({ required: true, noMatch: 'block' });
    expect(next.transitions[1]!.approval).toBeUndefined();
  });
  it('off removes approval', () => {
    const on = setTransitionApproval(draft, 0, { required: true, noMatch: 'direct' });
    const off = setTransitionApproval(on, 0, null);
    expect('approval' in off.transitions[0]!).toBe(false);
    expect(buildWorkflow(off)!.transitions[0]).toEqual({ from: 11, to: 12, groupIds: [3] });
  });
  it('draftTargets lists approval targets only', () => {
    expect(draftTargets(draft)).toEqual([]);
    expect(draftTargets(setTransitionApproval(draft, 1, { required: true, noMatch: 'block' }))).toEqual([11]);
  });
  it('isDraftDirty false right after draftFromWorkflow, true after a toggle', () => {
    expect(isDraftDirty(draft, saved)).toBe(false);
    expect(isDraftDirty(setTransitionApproval(draft, 0, { required: true, noMatch: 'block' }), saved)).toBe(true);
  });
  it('isDraftDirty ignores server extras and editable false versus absent', () => {
    const server = { ...saved, id: 1, lockedStates: [12], editableStates: [], lockedFieldIds: [] };
    expect(isDraftDirty(draftFromWorkflow(server), server)).toBe(false);
    const toggled = setStateEditable(setStateEditable(draft, 11, true), 11, false);
    expect(isDraftDirty(toggled, saved)).toBe(false);
  });
  it('isDraftDirty counts edit groups: null and empty differ, order does not matter (gr1 P2-03)', () => {
    const limited = { ...saved, states: saved.states.map((s) => (s.optionId === 11 ? { ...s, editGroupIds: [3, 4] } : s)) };
    expect(isDraftDirty(setStateEditGroups(draft, 11, [3]), saved)).toBe(true);
    expect(isDraftDirty(setStateEditGroups(draft, 11, []), saved)).toBe(true);
    expect(isDraftDirty(setStateEditGroups(draftFromWorkflow(limited), 11, [4, 3]), limited)).toBe(false);
    expect(isDraftDirty(setStateEditGroups(draftFromWorkflow(limited), 11, [3]), limited)).toBe(true);
  });
  it('setStateEditable puts editable in the body and removes it when off', () => {
    const on = setStateEditable(draft, 12, true);
    expect(buildWorkflow(on)!.states[1]).toEqual({ optionId: 12, readOnly: true, editable: true });
    expect(Object.keys(buildWorkflow(setStateEditable(on, 12, false))!.states[1]!)).toEqual(['optionId', 'readOnly']);
  });
});

describe('amending states (s2f §4)', () => {
  const amendWf: SchemaWorkflow = {
    statusFieldKey: 'f_5', initialState: 'opt_1',
    states: [
      { value: 'opt_1', readOnly: false }, { value: 'opt_2', readOnly: false },
      { value: 'opt_3', readOnly: false, amending: true, amendReasonRequired: true }, { value: 'opt_4', readOnly: true },
    ],
    transitions: [
      { from: 'opt_1', to: 'opt_2' }, { from: 'opt_2', to: 'opt_3' }, { from: 'opt_2', to: 'opt_4' },
      { from: 'opt_3', to: 'opt_2' }, { from: 'opt_3', to: 'opt_4' },
    ],
  };

  it('selectableStates_ExcludesAmendingTargets: entering an amending state goes through the reason dialog, not the status field', () => {
    expect([...selectableStates(amendWf, 'edit', 'opt_2')!]).toEqual(['opt_2', 'opt_4']);
  });
  it('selectableStates keeps the moves out of an amending state', () => {
    expect([...selectableStates(amendWf, 'edit', 'opt_3')!]).toEqual(['opt_3', 'opt_2', 'opt_4']);
  });
  it('amendTargets_ListsAmendingFromCurrent', () => {
    expect(amendTargets(amendWf, 'opt_2')).toEqual(['opt_3']);
    expect(amendTargets(amendWf, 'opt_3')).toEqual([]);
    expect(amendTargets(undefined, 'opt_2')).toEqual([]);
  });

  const draft = () => draftFromWorkflow({
    statusFieldId: 5, initialOptionId: 1,
    states: [{ optionId: 1, readOnly: false }, { optionId: 3, readOnly: false }],
    transitions: [{ from: 1, to: 3, groupIds: [] }],
  });

  it('setStateAmending_SetsEditable', () => {
    const d = setStateAmending(draft(), 3, { reasonRequired: true });
    expect(d.states[1]).toEqual({ optionId: 3, readOnly: false, editable: true, amending: { reasonRequired: true } });
    expect(setStateAmending(d, 3, null).states[1]).toEqual({ optionId: 3, readOnly: false, editable: true });
  });
  it('clearEditable_ClearsAmending', () => {
    const d = setStateEditable(setStateAmending(draft(), 3, { reasonRequired: false }), 3, false);
    expect(d.states[1]).toEqual({ optionId: 3, readOnly: false });
  });
  it('buildWorkflow_KeepsAmendingObject', () => {
    const built = buildWorkflow(setStateAmending(draft(), 3, { reasonRequired: true }))!;
    expect(built.states[1]).toEqual({ optionId: 3, readOnly: false, editable: true, amending: { reasonRequired: true } });
  });
  it('isDraftDirty notices the amending flag', () => {
    const saved = buildWorkflow(draft());
    expect(isDraftDirty(setStateAmending(draft(), 3, { reasonRequired: false }), saved)).toBe(true);
  });
});
