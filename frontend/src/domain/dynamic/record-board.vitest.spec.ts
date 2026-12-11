import { describe, expect, it } from 'vitest';
import {
  appendPage, columnOf, configSignature, defaultBoardConfig, dropTarget, groupableFields, landedIn, moveValue, needsForm,
  type RecordBoardCard, type RecordBoardColumn,
} from './record-board';
import type { ModuleSchema, SchemaField } from './types';

const f = (id: number, type: SchemaField['type'], config: Partial<SchemaField['config']> = {}, extra: Partial<SchemaField> = {}): SchemaField => ({
  id, key: `f${id}`, type, label: { 'zh-TW': `欄${id}` }, options: [],
  config: { required: false, readOnly: false, showInList: true, isFilterable: false, isSortable: false, ...config }, ...extra,
});
const schemaOf = (fields: SchemaField[], workflow?: ModuleSchema['workflow']): ModuleSchema => ({
  key: 'm', programCode: 'DYN_M', name: { 'zh-TW': '模組' }, titleFieldKey: 'f1', version: 1, rules: [],
  permissions: { read: true, add: true, edit: true, delete: true, printExport: true, pricing: true },
  blocks: [{ id: 1, label: { 'zh-TW': '區' }, collapsed: false, columns: 2, fields }], workflow,
});
const card = (id: number, canMove = true): RecordBoardCard => ({
  canMove,
  record: { id, moduleKey: 'm', title: `卡${id}`, values: {}, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'v', references: {}, hostKey: null },
});
const col = (key: string, p: Partial<RecordBoardColumn> = {}): RecordBoardColumn => ({
  key, kind: 'value', inactive: false, total: 0, cards: [], droppable: true, value: key, ...p,
});

describe('record-board', () => {
  it('groupableFields: references always, enum and user only when filterable or sortable (same as backend CanGroupBy)', () => {
    const fields = [
      f(1, 'text', { isFilterable: true }), f(2, 'enum'), f(3, 'enum', { isFilterable: true }), f(4, 'user', { isSortable: true }), f(5, 'user'),
      f(6, 'reference', {}, { reference: { targetKey: 'x' } as unknown as SchemaField['reference'] }), f(7, 'reference'),
    ];
    expect(groupableFields(schemaOf(fields)).map((x) => x.id)).toEqual([3, 4, 6]);
  });

  it('defaultBoardConfig prefers the workflow status field, else the first groupable field, else none', () => {
    const status = f(3, 'enum', { isFilterable: true });
    const other = f(2, 'enum', { isSortable: true });
    expect(defaultBoardConfig(schemaOf([other, status], { statusFieldKey: 'f3' } as ModuleSchema['workflow']))?.groupBy).toBe(3);
    expect(defaultBoardConfig(schemaOf([other, status]))?.groupBy).toBe(2);
    expect(defaultBoardConfig(schemaOf([f(1, 'text')]))).toBeUndefined();
  });

  it('dropTarget follows the backend result: current, card locked, column blocked, transitions', () => {
    const transitions = [
      { from: 'a', to: 'b', droppable: true }, { from: 'a', to: 'c', droppable: false, reason: 'needsApproval' as const, message: '要簽核' },
    ];
    expect(dropTarget(card(1), 'a', col('a'), transitions)).toMatchObject({ current: true, droppable: false, reason: null });
    expect(dropTarget(card(1, false), 'a', col('b'), transitions)).toMatchObject({ droppable: false, reason: 'cardLocked' });
    expect(dropTarget(card(1), 'a', col('b', { droppable: false, blockedReason: 'inactive' }), transitions)).toMatchObject({ droppable: false, reason: 'inactive' });
    // 欄被擋卻沒給原因：保守當成只能查看
    expect(dropTarget(card(1), 'a', col('b', { droppable: false }), transitions)).toMatchObject({ droppable: false, reason: 'readOnly' });
    expect(dropTarget(card(1), 'a', col('b'), transitions)).toMatchObject({ droppable: true });
    expect(dropTarget(card(1), 'a', col('c'), transitions)).toMatchObject({ droppable: false, reason: 'needsApproval', message: '要簽核' });
    expect(dropTarget(card(1), 'a', col('d'), transitions)).toMatchObject({ droppable: false, reason: 'noTransition' });
    // 沒有轉移表（非狀態分欄）時只看欄；未指定欄不查轉移表
    expect(dropTarget(card(1), 'a', col('d'), null)).toMatchObject({ droppable: true });
    expect(dropTarget(card(1), 'a', col('none', { kind: 'none' }), transitions)).toMatchObject({ droppable: true });
  });

  it('moveValue clears for the none column; columnOf finds the card', () => {
    expect(moveValue(col('none', { kind: 'none', value: 'x' }))).toBeNull();
    expect(moveValue(col('opt_2', { value: 2 }))).toBe(2);
    expect(columnOf({ columns: [col('a'), col('b', { cards: [card(7)] })] }, 7)).toBe('b');
    expect(columnOf({ columns: [col('a')] }, 7)).toBeNull();
  });

  it('appendPage adds the next page without duplicating cards', () => {
    const next = appendPage(col('a', { cards: [card(1), card(2)], total: 3, next: '2.3f9a1c0b7e2d4a65' }), { key: 'a', total: 4, cards: [card(2), card(3)] });
    expect(next.cards.map((c) => c.record.id)).toEqual([1, 2, 3]);
    expect(next).toMatchObject({ total: 4, next: null });
  });

  it('appendPage: a reset page (the column changed since the first page) replaces the column', () => {
    const next = appendPage(col('a', { cards: [card(1), card(2)], total: 3, next: '2.aa' }), { key: 'a', total: 2, cards: [card(2), card(3)], next: '2.bb', reset: true });
    expect(next.cards.map((c) => c.record.id)).toEqual([2, 3]);
    expect(next).toMatchObject({ total: 2, next: '2.bb' });
  });

  it('landedIn: the saved group-by value must equal the target (reference ids are numbers, empties are all the same)', () => {
    const saved = (v: unknown) => ({ values: { g: v } });
    expect(landedIn(saved('opt_2'), 'g', 'opt_2')).toBe(true);
    expect(landedIn(saved('opt_1'), 'g', 'opt_2')).toBe(false);
    expect(landedIn(saved(12), 'g', 12)).toBe(true);
    expect(landedIn(saved(12), 'g', '12')).toBe(true);
    expect(landedIn(saved(null), 'g', null)).toBe(true);
    expect(landedIn({ values: {} }, 'g', null)).toBe(true);
    expect(landedIn(saved(''), 'g', null)).toBe(true);
    expect(landedIn(saved('u1'), 'g', null)).toBe(false);
    expect(landedIn(undefined, 'g', 'opt_2')).toBe(false);
  });

  it('needsForm: errors only on the group-by field roll back; errors on other fields open the form', () => {
    expect(needsForm({ status: ['不能移到這一步'] }, 'status')).toBe(false);
    expect(needsForm({ status: ['x'], lostReason: ['必填'] }, 'status')).toBe(true);
    expect(needsForm({ _record: ['規則'] }, 'status')).toBe(true);
    expect(needsForm({ lostReason: [] }, 'status')).toBe(false);
    expect(needsForm(undefined, 'status')).toBe(false);
  });

  it('configSignature treats omitted values like their defaults', () => {
    expect(configSignature({ version: 1, groupBy: 3 })).toBe(configSignature({ version: 1, groupBy: 3, cardFields: [], colorBy: null, hideEmptyColumns: false, columnOrder: 'count' }));
    expect(configSignature({ version: 1, groupBy: 3 })).not.toBe(configSignature({ version: 1, groupBy: 3, cardFields: [4] }));
    expect(configSignature(undefined)).toBe('');
  });
});
