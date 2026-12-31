import { describe, expect, it } from 'vitest';
import type { ModuleCatalog, ReportDefinition } from 'src/domain/dynamic/report-types';
import {
  addMeasure, advanceBlocker, canAdvance, canSave, clearStaleLabels, emptyState, fromDefinition, hasContent, LAST_RANGE_KINDS, measureConditionKeys, operatorsOf, removeColumn, reportNeedsValue, reportOperatorsOf, removeGroup, removeMeasure, setChild, setPrimaryDate, setSource, toDefinition, unavailableRefs,
} from './designer-state';

const F = (id: number, label: string, o: Partial<ModuleCatalog['fields'][number]> = {}) => ({
  id, label, type: 'text', canGroup: true, canSum: false, canMinMax: false, isDate: false, options: null, ...o,
});
const CATALOG: ModuleCatalog = {
  fields: [F(1, '客戶', { type: 'reference' }), F(2, '金額', { type: 'currency', canGroup: false, canSum: true, canMinMax: true }), F(3, '訂單日', { type: 'date', isDate: true, canMinMax: true })],
  via: [{ fieldId: 1, label: '客戶', targetKey: 'customers', fields: [F(10, '地區')] }],
  children: [{ moduleKey: 'shipments', name: '出貨', linkFieldId: 20, linkLabel: '訂單', isDetail: false, fields: [F(21, '數量', { canSum: true })], via: [] }],
};
const MAIN = (id: number, via: number | null = null) => ({ source: 'main', fieldId: id, viaFieldId: via });
const DEF: ReportDefinition = {
  version: 1, mainModuleKey: 'orders', child: { moduleKey: 'shipments', linkFieldId: 20 },
  columns: [MAIN(3)], groups: [{ field: MAIN(10, 1), bucket: null }],
  measures: [{ id: 'm1', kind: 'sum', field: MAIN(2), condition: null }],
  filters: [{ field: MAIN(2), op: 'gt', value: 100 }], primaryDateField: MAIN(3), dateRange: { kind: 'thisMonth', n: null },
  sort: [{ key: 'm1', desc: true }], viz: 'bar',
};

describe('designer-state 報表分組的新鍵（s2g5 D-126）', () => {
  // 內建報表（批號餘額）的分組帶 blankLabel、dueSoonDays；設計器沒有編輯它們，另存或編輯存回去不能丟
  const marked: ReportDefinition = {
    ...DEF, groups: [{ field: MAIN(3), bucket: null, blankLabel: { 'zh-TW': '期初未分批', 'en-US': 'Opening' }, dueSoonDays: MAIN(2) }],
  };

  it('keeps blankLabel and dueSoonDays of a group through load and save', () => {
    const saved = toDefinition(fromDefinition(marked, { 'zh-TW': '批號餘額' }));
    expect(saved.groups).toEqual(marked.groups);
  });

  it('removing another group or the bucket edit does not touch them', () => {
    const state = fromDefinition({ ...marked, groups: [...marked.groups, { field: MAIN(10, 1), bucket: null }] });
    removeGroup(state, 1);
    state.groups[0]!.bucket = null;
    expect(toDefinition(state).groups).toEqual(marked.groups);
  });
});

describe('designer-state', () => {
  // kr3：量值名稱（內建報表另存的副本帶著）存回去不能丟；只保留、不提供編輯，條件改了就清掉（Q3）
  it('keeps measure labels on save, and drops a label once its condition changes', () => {
    const labeled: ReportDefinition = {
      ...DEF, measures: [
        { id: 'm1', kind: 'sum', field: MAIN(2), condition: null, label: { 'zh-TW': '金額合計', 'en-US': 'Amount' } },
        { id: 'm2', kind: 'countIf', field: null, condition: { field: MAIN(3), op: 'eq', value: '2026-11-01' }, label: { 'zh-TW': '當天筆數' } },
      ],
    };
    const s = fromDefinition(labeled);
    expect(toDefinition(s).measures.map((m) => m.label)).toEqual([{ 'zh-TW': '金額合計', 'en-US': 'Amount' }, { 'zh-TW': '當天筆數' }]);
    const before = measureConditionKeys(s);
    s.measures[1]!.condition!.value = '2026-11-02';
    clearStaleLabels(s, before);
    expect(toDefinition(s).measures.map((m) => m.label)).toEqual([{ 'zh-TW': '金額合計', 'en-US': 'Amount' }, undefined]);
    expect('label' in toDefinition(fromDefinition(DEF)).measures[0]!).toBe(false);
  });

  it('toDefinition/fromDefinition round trip', () => {
    expect(toDefinition(fromDefinition(DEF, { 'zh-TW': '月報' }))).toEqual(DEF);
  });

  it('cannot advance without main module', () => {
    const s = emptyState();
    expect(canAdvance(s, 0)).toBe(false);
    s.mainModuleKey = 'orders';
    expect(canAdvance(s, 0)).toBe(true);
  });

  it('changing main module clears dependent fields', () => {
    const s = fromDefinition(DEF, { 'zh-TW': 'x' });
    setSource(s, 'module', 'tickets');
    expect(s).toMatchObject({ mainModuleKey: 'tickets', child: null, columns: [], groups: [], measures: [], filters: [], primaryDateField: null, dateRange: null });
  });

  it('changing the child drops only child-sourced settings', () => {
    const s = fromDefinition({ ...DEF, columns: [MAIN(3), { source: 'child', fieldId: 21, viaFieldId: null }],
      measures: [...DEF.measures, { id: 'm2', kind: 'countChild', field: null, condition: null }] }, { 'zh-TW': 'x' });
    setChild(s, null);
    expect(s.columns).toEqual([MAIN(3)]);
    expect(s.measures.map((m) => m.id)).toEqual(['m1']);
  });

  it('operators follow the shared table, date formulas use date operators', () => {
    expect(operatorsOf(F(1, 'a', { type: 'boolean' }))).toEqual(['eq', 'ne', 'isEmpty', 'isNotEmpty']);
    expect(operatorsOf(F(1, 'a', { type: 'formula', isDate: true }))).toContain('withinNextDays');
    expect(operatorsOf(F(1, 'a', { type: 'formula' }))).not.toContain('withinNextDays');
    expect(operatorsOf(F(1, 'a', { type: 'formula', isDate: true }))).toContain('beforeToday');
    expect(operatorsOf(F(1, 'a', { type: 'formula' }))).not.toContain('beforeToday');
  });

  it('a reference to detail lines only offers operators that need no value', () => {
    const trace = F(1, 'a', { type: 'reference', refKind: 'module', refKey: 'lines', refIsDetail: true });
    expect(operatorsOf(trace)).toEqual(['isEmpty', 'isNotEmpty']);
    expect(reportOperatorsOf(trace)).toEqual(['isEmpty', 'isNotEmpty']);
    expect(operatorsOf({ ...trace, refIsDetail: false })).toContain('eq');
  });

  it('user fields add isMe and userActive in report filters only (operatorsOf stays the shared table)', () => {
    const user = F(1, 'a', { type: 'user' });
    expect(reportOperatorsOf(user)).toEqual([...operatorsOf(user), 'isMe', 'userActive']);
    expect(operatorsOf(user)).not.toContain('isMe');
    expect(reportOperatorsOf(F(1, 'a', { type: 'text' }))).not.toContain('isMe');
    expect(reportNeedsValue('isMe')).toBe('none');
    expect(reportNeedsValue('userActive')).toBe('single');
  });

  it('department reference fields add the report-only "in, including sub-departments" operator after in', () => {
    const dept = F(1, 'a', { type: 'reference', refKind: 'entity', refKey: 'department' });
    const ops = reportOperatorsOf(dept);
    expect(ops.slice(ops.indexOf('in'), ops.indexOf('in') + 2)).toEqual(['in', 'inTree']);
    expect(reportOperatorsOf(F(1, 'a', { type: 'reference', refKind: 'entity', refKey: 'workSchedule' }))).not.toContain('inTree');
    expect(reportOperatorsOf(F(1, 'a', { type: 'reference', refKind: 'module', refKey: 'department' }))).not.toContain('inTree');
    expect(reportNeedsValue('inTree')).toBe('list');
    expect(reportNeedsValue('eq')).toBe('single');
  });

  it('date range needs a primary date field and clearing the field clears the range', () => {
    const s = fromDefinition(DEF, { 'zh-TW': 'x' });
    s.primaryDateField = null;
    expect(canAdvance(s, 2)).toBe(false);
    const t = fromDefinition(DEF, { 'zh-TW': 'x' });
    setPrimaryDate(t, null);
    expect(t.dateRange).toBeNull();
    expect(canAdvance(t, 2)).toBe(true);
  });

  it('a condition without its value cannot advance, isEmpty needs none', () => {
    const s = fromDefinition({ ...DEF, filters: [{ field: MAIN(2), op: 'gt' }] }, { 'zh-TW': 'x' });
    expect(canAdvance(s, 2)).toBe(false);
    s.filters = [{ field: MAIN(2), op: 'isEmpty' }];
    expect(canAdvance(s, 2)).toBe(true);
  });

  it('references missing from the catalog are reported and block saving until removed', () => {
    const s = fromDefinition({ ...DEF, columns: [MAIN(3), MAIN(99)] }, { 'zh-TW': 'x' });
    expect(unavailableRefs(s, CATALOG)).toMatchObject({ columns: [1], any: true });
    expect(canSave(s, CATALOG)).toBe(false);
    s.columns.splice(1, 1);
    expect(unavailableRefs(s, CATALOG).any).toBe(false);
    expect(canSave(s, CATALOG)).toBe(true);
  });

  it('a missing child makes its fields unavailable', () => {
    const s = fromDefinition({ ...DEF, child: { moduleKey: 'gone', linkFieldId: 1 }, columns: [{ source: 'child', fieldId: 21, viaFieldId: null }] }, { 'zh-TW': 'x' });
    expect(unavailableRefs(s, CATALOG)).toMatchObject({ child: true, columns: [0], any: true });
  });

  it('a definition with masked conditions can never be saved', () => {
    const s = fromDefinition({ ...DEF, filters: [{ field: MAIN(2), op: 'gt', hidden: true }] }, { 'zh-TW': 'x' });
    expect(s.hasHidden).toBe(true);
    expect(canSave(s, CATALOG)).toBe(false);
    const m = fromDefinition({ ...DEF, measures: [{ id: 'm1', kind: 'ratio', field: null, condition: { field: MAIN(2), op: 'gt', hidden: true } }] }, { 'zh-TW': 'x' });
    expect(m.hasHidden).toBe(true);
  });

  it('only the last-N range kinds need N', () => {
    expect(LAST_RANGE_KINDS).toEqual(['lastDays', 'lastWeeks', 'lastMonths']);
    for (const kind of ['lastWeek', 'lastMonth', 'lastYear', 'thisMonth']) {
      expect(canAdvance(fromDefinition({ ...DEF, dateRange: { kind, n: null } }, { 'zh-TW': 'x' }), 2)).toBe(true);
    }
    expect(canAdvance(fromDefinition({ ...DEF, dateRange: { kind: 'lastDays', n: null } }, { 'zh-TW': 'x' }), 2)).toBe(false);
    expect(canAdvance(fromDefinition({ ...DEF, dateRange: { kind: 'lastDays', n: 7 } }, { 'zh-TW': 'x' }), 2)).toBe(true);
  });

  it('a ratio measure needs a complete condition', () => {
    const s = fromDefinition({ ...DEF, measures: [] }, { 'zh-TW': 'x' });
    addMeasure(s, 'ratio', null, { field: MAIN(2), op: 'gt', value: undefined });
    expect(s.measures[0]).toMatchObject({ kind: 'ratio', condition: { op: 'gt' } });
    expect(canAdvance(s, 3)).toBe(false);
    s.measures[0]!.condition!.value = 5;
    expect(canAdvance(s, 3)).toBe(true);
    s.measures[0]!.condition = null;
    expect(canAdvance(s, 3)).toBe(false);
  });

  it('unavailableRefs covers sort keys that point at missing fields but ignores measure ids', () => {
    const s = fromDefinition({ ...DEF, sort: [{ key: 'm1', desc: true }, { key: 'main:99:', desc: false }, { key: 'main:3:', desc: false }, { key: 'junk', desc: false }] }, { 'zh-TW': 'x' });
    expect(unavailableRefs(s, CATALOG)).toMatchObject({ sort: [1], any: true });
    expect(canSave(s, CATALOG)).toBe(false);
  });

  it('removing a column, group or measure drops the sort entries pointing at it', () => {
    const s = fromDefinition({ ...DEF, sort: [{ key: 'm1', desc: true }, { key: 'main:3:', desc: false }, { key: 'main:10:1', desc: false }] }, { 'zh-TW': 'x' });
    removeColumn(s, 0);
    expect(s.sort.map((x) => x.key)).toEqual(['m1', 'main:10:1']);
    removeGroup(s, 0);
    expect(s.sort.map((x) => x.key)).toEqual(['m1']);
    removeMeasure(s, 0);
    expect(s.sort).toEqual([]);
  });

  it('a column still used by a group keeps its sort entry', () => {
    const s = fromDefinition({ ...DEF, columns: [MAIN(10, 1)], sort: [{ key: 'main:10:1', desc: false }] }, { 'zh-TW': 'x' });
    removeColumn(s, 0);
    expect(s.sort).toHaveLength(1);
    const t = fromDefinition({ ...DEF, columns: [MAIN(10, 1)], sort: [{ key: 'main:10:1', desc: false }] }, { 'zh-TW': 'x' });
    removeGroup(t, 0);
    expect(t.sort).toHaveLength(1);
    removeColumn(t, 0);
    expect(t.sort).toEqual([]);
  });

  it('a new measure id never reuses an id that sort still names', () => {
    const s = fromDefinition({ ...DEF, sort: [{ key: 'm2', desc: true }] }, { 'zh-TW': 'x' });
    addMeasure(s, 'countMain', null);
    expect(s.measures.map((m) => m.id)).toEqual(['m1', 'm3']);
  });

  it('choosing the same child again keeps child settings, hasContent reports settings', () => {
    const s = fromDefinition({ ...DEF, columns: [MAIN(3), { source: 'child', fieldId: 21, viaFieldId: null }] }, { 'zh-TW': 'x' });
    setChild(s, { moduleKey: 'shipments', linkFieldId: 20 });
    expect(s.columns).toHaveLength(2);
    expect(hasContent(s)).toBe(true);
    expect(hasContent(emptyState())).toBe(false);
  });

  describe('任務資料來源（dataset）', () => {
    const TASK_DEF: ReportDefinition = {
      version: 1, dataset: 'tasks', mainModuleKey: '', child: null, columns: [], groups: [{ field: MAIN(-3), bucket: null }],
      measures: [{ id: 'm1', kind: 'countMain', field: null, condition: null }], filters: [], primaryDateField: MAIN(-6), dateRange: null, sort: [], viz: 'bar',
    };

    it('round trips dataset with an empty main module, and module definitions stay without dataset', () => {
      const s = fromDefinition(TASK_DEF, { 'zh-TW': '任務' });
      expect(s).toMatchObject({ dataset: 'tasks', mainModuleKey: '' });
      expect(toDefinition(s)).toEqual(TASK_DEF);
      expect(fromDefinition(DEF).dataset).toBe('module');
      expect('dataset' in JSON.parse(JSON.stringify(toDefinition(fromDefinition(DEF))))).toBe(false);
    });

    it('a system dataset needs no module key, a module report still does', () => {
      const s = emptyState();
      expect(canAdvance(s, 0)).toBe(false);
      setSource(s, 'tasks', null);
      expect(canAdvance(s, 0)).toBe(true);
      expect(toDefinition(s)).toMatchObject({ dataset: 'tasks', mainModuleKey: '' });
    });

    it('switching the source clears settings and the child, keeping name and viz', () => {
      const s = fromDefinition(DEF, { 'zh-TW': '月報' });
      setSource(s, 'taskEvents', null);
      expect(s).toMatchObject({ dataset: 'taskEvents', mainModuleKey: null, child: null, columns: [], groups: [], measures: [], name: { 'zh-TW': '月報' }, viz: 'bar' });
      setSource(s, 'module', 'orders');
      expect(s).toMatchObject({ dataset: 'module', mainModuleKey: 'orders' });
    });

    it('choosing the same source again keeps the settings', () => {
      const s = fromDefinition(TASK_DEF, { 'zh-TW': 'x' });
      setSource(s, 'tasks', null);
      expect(s.groups).toHaveLength(1);
    });

    it('negative field ids: a sort key for a missing task field is reported, a known one is not', () => {
      const catalog: ModuleCatalog = { fields: [F(-3, '負責人', { type: 'user' })], via: [], children: [] };
      const s = fromDefinition({ ...TASK_DEF, sort: [{ key: 'main:-3:', desc: false }, { key: 'main:-9:', desc: false }, { key: 'm1', desc: true }] }, { 'zh-TW': 'x' });
      expect(unavailableRefs(s, catalog).sort).toEqual([1]);
    });
  });

  describe('量值：countIf、median、帶條件', () => {
    const base = () => fromDefinition({ ...DEF, child: null, measures: [], groups: [], columns: [MAIN(3)], filters: [], primaryDateField: null, dateRange: null, sort: [] }, { 'zh-TW': 'x' });
    const cond = (value?: unknown) => ({ field: MAIN(1), op: 'eq', value });

    it('countIf needs a complete condition', () => {
      const s = base();
      addMeasure(s, 'countIf', null, cond());
      expect(canAdvance(s, 3)).toBe(false);
      s.measures[0]!.condition = cond('x');
      expect(canAdvance(s, 3)).toBe(true);
    });

    it('median needs a field like sum', () => {
      const s = base();
      addMeasure(s, 'median', null);
      expect(canAdvance(s, 3)).toBe(false);
      s.measures[0]!.field = MAIN(2);
      expect(canAdvance(s, 3)).toBe(true);
    });

    it('sum, avg and median may carry an optional condition, which must then be complete', () => {
      for (const kind of ['sum', 'avg', 'median']) {
        const s = base();
        addMeasure(s, kind, MAIN(2), cond());
        expect(canAdvance(s, 3)).toBe(false);
        s.measures[0]!.condition = cond('x');
        expect(canAdvance(s, 3)).toBe(true);
        s.measures[0]!.condition = null;
        expect(canAdvance(s, 3)).toBe(true);
      }
    });

    it('min and max never keep a condition when saved', () => {
      const s = base();
      addMeasure(s, 'max', MAIN(2), cond('x'));
      expect(toDefinition(s).measures[0]!.condition).toBeFalsy();
    });

    it('a condition on a missing field marks the measure unavailable', () => {
      const s = base();
      addMeasure(s, 'countIf', null, { field: MAIN(99), op: 'eq', value: 'x' });
      expect(unavailableRefs(s, CATALOG).measures).toEqual([0]);
    });
  });
});

describe('advanceBlocker', () => {
  const base = () => fromDefinition(DEF, { 'zh-TW': 'x' });
  const count = { id: 'm1', kind: 'countMain', field: null, condition: null };

  it('source step: a module report needs its main module, system sources do not', () => {
    expect(advanceBlocker(emptyState(), 0)).toBe('noModule');
    expect(advanceBlocker({ ...emptyState(), dataset: 'tasks' }, 0)).toBeNull();
    expect(advanceBlocker(base(), 0)).toBeNull();
  });

  it('fields step never blocks', () => {
    expect(advanceBlocker(emptyState(), 1)).toBeNull();
  });

  it('filters step: unfinished condition, date range without a date field, last-N without N', () => {
    const s = base();
    s.dateRange = null;
    s.filters = [{ field: MAIN(2), op: 'gt' }];
    expect(advanceBlocker(s, 2)).toBe('filterIncomplete');
    s.filters = [];
    s.dateRange = { kind: 'thisMonth', n: null };
    s.primaryDateField = null;
    expect(advanceBlocker(s, 2)).toBe('dateNoField');
    s.primaryDateField = MAIN(3);
    expect(advanceBlocker(s, 2)).toBeNull();
    s.dateRange = { kind: 'lastDays', n: null };
    expect(advanceBlocker(s, 2)).toBe('filterIncomplete');
  });

  it('groups step: nothing chosen, grouped without measure, unfinished measure', () => {
    const s = { ...emptyState(), mainModuleKey: 'orders' };
    expect(advanceBlocker(s, 3)).toBe('noContent');
    s.columns = [MAIN(1)];
    expect(advanceBlocker(s, 3)).toBeNull();
    s.groups = [{ field: MAIN(1) }];
    expect(advanceBlocker(s, 3)).toBe('groupNoMeasure');
    s.measures = [{ ...count, kind: 'sum' }];
    expect(advanceBlocker(s, 3)).toBe('measureIncomplete');
    s.measures = [count];
    expect(advanceBlocker(s, 3)).toBeNull();
  });

  it('canAdvance follows it on every step; there is nothing after the preview', () => {
    for (const s of [emptyState(), base()]) {
      for (const step of [0, 1, 2, 3, 4] as const) expect(canAdvance(s, step)).toBe(advanceBlocker(s, step) === null);
    }
    expect(canAdvance(base(), 4)).toBe(false);
  });
});


describe('小計與前 N 名的整理（s3b3）', () => {
  it('drops subtotals below two groups and re-points or clears topN when the measure goes away', async () => {
    const { emptyState, normalizeStructure, defaultTopN, toDefinition } = await import('./designer-state');
    const s = emptyState();
    const f = { source: 'main' as const, fieldId: 1, viaFieldId: null };
    s.groups.push({ field: f, bucket: null }, { field: { ...f, fieldId: 2 }, bucket: null });
    s.measures.push({ id: 'm1', kind: 'countMain' }, { id: 'm2', kind: 'countMain' });
    s.subtotals = true;
    s.topN = { ...defaultTopN(s), scope: 'perParent', by: 'm2' };
    s.measures.pop();
    normalizeStructure(s);
    expect(s.topN!.by).toBe('m1');
    s.groups.pop();
    normalizeStructure(s);
    expect(s.subtotals).toBe(false);
    expect(s.topN!.scope).toBe('all');
    s.measures.pop();
    normalizeStructure(s);
    expect(s.topN).toBeNull();
    expect(JSON.stringify(toDefinition(s))).not.toMatch(/subtotals|topN/);
  });

  it('layout on clears groups and structure, adds lines with unique ids, round-trips through toDefinition (s3b4)', async () => {
    const { emptyState, setLayoutOn, addLine, moveLine, layoutColumnConflict, toDefinition, fromDefinition } = await import('./designer-state');
    const s = emptyState();
    const f = { source: 'main' as const, fieldId: 1, viaFieldId: null };
    s.groups.push({ field: f, bucket: null });
    s.measures.push({ id: 'm1', kind: 'sum', field: f, window: { from: 'beginning', to: 'rangeEnd' } });
    s.subtotals = true;
    setLayoutOn(s, true);
    expect(s.groups).toEqual([]);
    expect(s.subtotals).toBe(false);
    addLine(s, 'data', { 'zh-TW': 'A' });
    addLine(s, 'formula', { 'zh-TW': 'B' });
    s.layout!.lines.splice(0, 1);
    addLine(s, 'heading', { 'zh-TW': 'C' });
    expect(new Set(s.layout!.lines.map((l) => l.id)).size).toBe(2);
    moveLine(s, 0, 1);
    expect(s.layout!.lines[1]!.label['zh-TW']).toBe('B');
    s.layout!.columnGroup = { field: f, bucket: 'month' };
    expect(layoutColumnConflict(s)).toBe('window');
    const def = toDefinition(s);
    expect(def.layout!.lines).toHaveLength(2);
    expect(def.measures[0]!.window).toEqual({ from: 'beginning', to: 'rangeEnd' });
    expect(fromDefinition(def).layout).toEqual(s.layout);
    setLayoutOn(s, false);
    expect(JSON.stringify(toDefinition(s))).not.toMatch(/layout/);
  });
});
