import { describe, expect, it } from 'vitest';
import { reactive } from 'vue';
import cases from '../../../../shared/approval-graph-cases.json';
import type { ApprovalEdgeDef, ApprovalNodeDef, GraphDefinition } from './approval-flow-types';
import {
  addNode, canConnect, conditionOutEdges, connect, insertOnEdge, moveNode, allocator, relayout, removeEdge, removeNode, renameCode,
  reorderConditionEdge, setEdge, setNode, topoOrder, type EditOptions, type GraphState,
} from './approval-graph-edit';
import { createHistory, push, undo } from './approval-graph-history';
import { COL_GAP, NODE_H, NODE_W, layoutLeftToRight } from './approval-graph-layout';

const names: EditOptions['names'] = { approval: (n) => ({ 'zh-TW': `簽核 ${n}` }), conditionLabel: (n) => ({ 'zh-TW': `條件 ${n}` }) };
const opts: EditOptions = { names };

const node = (id: string, kind: ApprovalNodeDef['kind'], extra: Partial<ApprovalNodeDef> = {}): ApprovalNodeDef => ({ id, kind, ...extra });
const edge = (id: string, from: string, to: string, extra: Partial<ApprovalEdgeDef> = {}): ApprovalEdgeDef => ({ id, from, to, ...extra });
const mk = (nodes: ApprovalNodeDef[], edges: ApprovalEdgeDef[]): GraphState => {
  const definition: GraphDefinition = { shape: 'graph', stages: [], nodes, edges };
  const positions: GraphState['positions'] = {};
  nodes.forEach((x, i) => { positions[x.id] = { x: i * 224, y: 0 }; });
  return { definition, positions };
};
const appr = (id: string) => node(id, 'approval', { name: { 'zh-TW': id }, approvers: { source: 'manager', level: 1 }, mode: 'any', editableFields: [], onEmpty: 'fallback' });
const ids = (s: GraphState) => s.definition.nodes.map((x) => x.id);
const pairs = (s: GraphState) => s.definition.edges.map((x) => `${x.from}>${x.to}`).sort();
const nodeOf = (s: GraphState, id: string) => s.definition.nodes.find((x) => x.id === id)!;
const edgeOf = (s: GraphState, from: string, to: string) => s.definition.edges.find((x) => x.from === from && x.to === to)!;

/** 直線：start → mgr → fin → ceo → end */
const line = () => mk(
  [node('start', 'start'), appr('mgr'), appr('fin'), appr('ceo'), node('end', 'end')],
  [edge('e1', 'start', 'mgr'), edge('e2', 'mgr', 'fin'), edge('e3', 'fin', 'ceo'), edge('e4', 'ceo', 'end')],
);
/** 條件 c：預設線直通 b，條件 1 經 x 到 b。 */
const cond = () => mk(
  [node('start', 'start'), node('c', 'condition'), appr('x'), appr('b'), node('end', 'end')],
  [edge('e1', 'start', 'c'), edge('e2', 'c', 'b', { default: true }), edge('e3', 'c', 'x', { order: 1, when: { all: [{ field: 1, op: 'gte', value: 1 }] }, label: { 'zh-TW': '十萬以上' } }), edge('e4', 'x', 'b'), edge('e5', 'b', 'end')],
);

/** 本地不變式：線代號唯一、同一對節點一條線、每個分支恰一個匯合指向它、條件恰一條預設線、簽核節點一條出線。 */
function localInvariants(s: GraphState): string[] {
  const bad: string[] = [];
  const { nodes, edges } = s.definition;
  const eid = new Set<string>();
  const pr = new Set<string>();
  const nid = new Set<string>();
  for (const n of nodes) { if (nid.has(n.id)) bad.push(`dup node ${n.id}`); nid.add(n.id); }
  for (const e of edges) {
    if (eid.has(e.id)) bad.push(`dup edge id ${e.id}`);
    eid.add(e.id);
    const p = `${e.from}>${e.to}`;
    if (pr.has(p)) bad.push(`dup pair ${p}`);
    pr.add(p);
    if (!nid.has(e.from) || !nid.has(e.to)) bad.push(`dangling ${e.id}`);
  }
  for (const n of nodes) {
    const out = edges.filter((e) => e.from === n.id);
    if (n.kind === 'fork' && nodes.filter((j) => j.kind === 'join' && j.forkId === n.id).length !== 1) bad.push(`fork ${n.id} without exactly one join`);
    if (n.kind === 'join' && !nodes.some((f) => f.kind === 'fork' && f.id === n.forkId)) bad.push(`join ${n.id} without fork`);
    if (n.kind === 'condition' && out.filter((e) => e.default).length !== 1) bad.push(`condition ${n.id} default count`);
    if (n.kind === 'approval' && out.length !== 1) bad.push(`approval ${n.id} out count ${out.length}`);
    if (!s.positions[n.id]) bad.push(`no position ${n.id}`);
  }
  return bad;
}

describe('allocator', () => {
  it('new codes take the smallest free number and skip codes of the published version', () => {
    const s = line();
    expect(allocator(s.definition).node('approval').id).toBe('approval-1');
    const s2 = mk([...s.definition.nodes, appr('approval-1'), appr('approval-3')], s.definition.edges);
    expect(allocator(s2.definition).node('approval').id).toBe('approval-2');
    expect(allocator(s2.definition, ['approval-2']).node('approval').id).toBe('approval-4');
    expect(allocator(s.definition).node('condition').id).toBe('cond-1');
    expect(allocator(s.definition).node('fork').id).toBe('fork-1');
    expect(allocator(s.definition).node('join').id).toBe('join-1');
    expect(allocator(s.definition).node('end').id).toBe('end-1');
  });

  it('a fork code still named by a leftover join (fork removed alone) is not reused, so the new fork does not pair with the old join', () => {
    const s = mk([node('start', 'start'), node('fork-1', 'fork'), node('join-1', 'join', { forkId: 'fork-1', mode: 'all' }), node('end', 'end')], [edge('e1', 'start', 'fork-1')]);
    const gone = removeNode(s, 'fork-1', { withJoin: false });
    expect(allocator(gone.definition).node('fork').id).toBe('fork-2');
    const added = addNode(gone, 'fork', { x: 0, y: 300 }, opts);
    const forks = added.definition.nodes.filter((n) => n.kind === 'fork').map((n) => n.id);
    expect(forks).toEqual(['fork-2']);
    expect(added.definition.nodes.filter((n) => n.kind === 'join' && n.forkId === 'fork-2')).toHaveLength(1);
  });
});

describe('insertOnEdge', () => {
  it('inserting an approval on an edge keeps the edge and its attributes on the first half', () => {
    const s = insertOnEdge(cond(), 'e3', 'approval', opts);
    const n = ids(s).find((i) => i.startsWith('approval-'))!;
    expect(edgeOf(s, 'c', n)).toMatchObject({ id: 'e3', order: 1, label: { 'zh-TW': '十萬以上' } });
    expect(pairs(s)).toContain(`${n}>x`);
    expect(localInvariants(s)).toEqual([]);
  });

  it('inserting a fork on an edge adds a paired join with two branches of one approval node each', () => {
    const s = insertOnEdge(line(), 'e2', 'fork', opts);
    const f = ids(s).find((i) => i.startsWith('fork-'))!;
    const j = s.definition.nodes.find((x) => x.kind === 'join')!;
    expect(j).toMatchObject({ id: expect.stringMatching(/^join-/), forkId: f, mode: 'all' });
    const branches = s.definition.edges.filter((e) => e.from === f).map((e) => e.to);
    expect(branches).toHaveLength(2);
    for (const b of branches) {
      expect(nodeOf(s, b).kind).toBe('approval');
      expect(s.definition.edges.filter((e) => e.from === b).map((e) => e.to)).toEqual([j.id]);
    }
    expect(pairs(s)).toContain(`mgr>${f}`);
    expect(pairs(s)).toContain(`${j.id}>fin`);
    expect(pairs(s)).not.toContain('mgr>fin');
    expect(localInvariants(s)).toEqual([]);
  });

  it('inserting a condition on an edge adds a default edge to the old target and one conditional edge through a new approval node', () => {
    const s = insertOnEdge(line(), 'e2', 'condition', opts);
    const c = ids(s).find((i) => i.startsWith('cond-'))!;
    const outs = conditionOutEdges(s.definition, c);
    expect(outs).toHaveLength(2);
    expect(outs[0]).toMatchObject({ order: 1, label: { 'zh-TW': '條件 1' } });
    expect(outs[0].when).toBeUndefined();
    expect(outs[1]).toMatchObject({ default: true, to: 'fin' });
    const x = outs[0].to;
    expect(nodeOf(s, x).kind).toBe('approval');
    expect(s.definition.edges.filter((e) => e.from === x).map((e) => e.to)).toEqual(['fin']);
    expect(pairs(s)).toContain(`mgr>${c}`);
    expect(localInvariants(s)).toEqual([]);
  });

  it('new approval nodes get the default name and the first-level manager source', () => {
    const s = insertOnEdge(line(), 'e2', 'approval', opts);
    const n = s.definition.nodes.find((x) => x.id.startsWith('approval-'))!;
    expect(n).toMatchObject({ kind: 'approval', name: { 'zh-TW': '簽核 1' }, approvers: { source: 'manager', level: 1 }, mode: 'any', editableFields: [], onEmpty: 'fallback' });
  });

  it('kinds that cannot be inserted on an edge leave the state alone', () => {
    const s = line();
    expect(insertOnEdge(s, 'e2', 'join', opts)).toBe(s);
    expect(insertOnEdge(s, 'e2', 'end', opts)).toBe(s);
    expect(insertOnEdge(s, 'nope', 'approval', opts)).toBe(s);
  });

  it('reserved codes of the published version are not reused', () => {
    const s = insertOnEdge(line(), 'e2', 'approval', { ...opts, reserved: ['approval-1'] });
    expect(ids(s)).toContain('approval-2');
    expect(ids(s)).not.toContain('approval-1');
  });

  it('does not mutate its input', () => {
    const s = line();
    const before = JSON.stringify(s);
    insertOnEdge(s, 'e2', 'fork', opts);
    expect(JSON.stringify(s)).toBe(before);
  });
});

// #109：插入後新節點不疊在既有節點上；上游與無關節點不動，只有新節點與下游往後推。
describe('insertOnEdge makes room (#109)', () => {
  const overlaps = (s: GraphState) => ids(s).flatMap((a, i) => ids(s).slice(i + 1).filter((b) =>
    Math.abs(s.positions[a].x - s.positions[b].x) < NODE_W && Math.abs(s.positions[a].y - s.positions[b].y) < NODE_H).map((b) => `${a}+${b}`));
  const tidied = (s: GraphState) => relayout(s);
  const added = (before: GraphState, after: GraphState) => ids(after).filter((id) => !ids(before).includes(id));
  const kinds = ['approval', 'notify', 'condition', 'fork'] as const;

  it.each(kinds)('%s on a tidy line: nothing overlaps, upstream stays, downstream only moves right', (kind) => {
    const before = tidied(line());
    const s = insertOnEdge(before, 'e2', kind, opts);
    expect(overlaps(s)).toEqual([]);
    expect(s.positions.start).toEqual(before.positions.start);
    expect(s.positions.mgr).toEqual(before.positions.mgr);
    for (const id of ['fin', 'end']) {
      expect(s.positions[id].y).toBe(before.positions[id].y);
      expect(s.positions[id].x).toBeGreaterThan(before.positions[id].x);
    }
    // 新節點都在上游右側、下游左側，且欄距不小於整理排版的 COL_GAP
    for (const id of added(before, s)) {
      expect(s.positions[id].x).toBeGreaterThanOrEqual(s.positions.mgr.x + NODE_W + COL_GAP);
      expect(s.positions.fin.x).toBeGreaterThanOrEqual(s.positions[id].x + NODE_W + COL_GAP);
    }
    expect(s.positions.end.x).toBeGreaterThanOrEqual(s.positions.fin.x + NODE_W + COL_GAP);
  });

  it('an approval on a tidy line lands where tidy would put it', () => {
    const s = insertOnEdge(tidied(line()), 'e2', 'approval', opts);
    expect(s.positions).toEqual(relayout(s).positions);
  });

  it('when there is already room, no existing node moves', () => {
    const before = line();
    ['fin', 'ceo', 'end'].forEach((id, i) => { before.positions[id] = { x: 2000 + i * 224, y: 0 }; });
    const s = insertOnEdge(before, 'e2', 'fork', opts);
    for (const id of ids(before)) expect(s.positions[id]).toEqual(before.positions[id]);
    expect(overlaps(s)).toEqual([]);
  });

  it.each(kinds)('%s on one branch of a fork: the other branch and the fork stay put, nothing overlaps', (kind) => {
    const base = tidied(insertOnEdge(tidied(line()), 'e2', 'fork', opts));
    const [first, second] = base.definition.edges.filter((e) => e.from === 'fork-1').map((e) => e.to);
    for (const [mine, other] of [[first, second], [second, first]]) {
      const into = base.definition.edges.find((e) => e.from === 'fork-1' && e.to === mine)!;
      const s = insertOnEdge(base, into.id, kind, opts);
      expect(overlaps(s)).toEqual([]);
      for (const id of ['start', 'mgr', 'fork-1', other]) expect(s.positions[id]).toEqual(base.positions[id]);
      expect(s.positions[mine].x).toBeGreaterThan(base.positions[mine].x);
    }
  });

  /** 指定座標（y 都一樣時只給 x）的圖。 */
  const at = (s: GraphState, xs: Record<string, number>) => { for (const [id, x] of Object.entries(xs)) s.positions[id] = { x, y: s.positions[id].y }; return s; };
  const STEP = NODE_W + COL_GAP;
  const permutations = <T>(list: T[]): T[][] => (list.length < 2 ? [list] : list.flatMap((x, i) => permutations([...list.slice(0, i), ...list.slice(i + 1)]).map((p) => [x, ...p])));

  it('a loop downstream: forward lines keep their gap whatever order the nodes are defined in', () => {
    const nodes = [node('S', 'start'), node('C', 'condition'), appr('B'), appr('A')];
    for (const order of permutations(nodes)) {
      const before = at(mk(order, [edge('sa', 'S', 'A'), edge('ab', 'A', 'B'), edge('bc', 'B', 'C'), edge('ca', 'C', 'A', { default: true })]), { S: 0, A: STEP, B: 2 * STEP, C: 3 * STEP });
      const s = insertOnEdge(before, 'sa', 'approval', opts);
      const name = order.map((n) => n.id).join('');
      expect(Object.fromEntries(['S', 'approval-1', 'A', 'B', 'C'].map((id) => [id, s.positions[id]])), name).toEqual(
        { S: { x: 0, y: 0 }, 'approval-1': { x: STEP, y: 0 }, A: { x: 2 * STEP, y: 0 }, B: { x: 3 * STEP, y: 0 }, C: { x: 4 * STEP, y: 0 } },
      );
    }
  });

  it('a line that already ran backwards is not a constraint: its target is not dragged past its source', () => {
    const before = at(mk(
      [node('start', 'start'), appr('a'), node('c', 'condition'), node('end', 'end')],
      [edge('e1', 'start', 'a'), edge('e2', 'a', 'c'), edge('back', 'c', 'a', { order: 1 }), edge('e3', 'c', 'end', { default: true })],
    ), { start: 0, a: STEP, c: 2 * STEP, end: 3 * STEP + 80 });
    const s = insertOnEdge(before, 'e1', 'approval', opts);
    expect(s.positions.a.x).toBe(2 * STEP);
    expect(s.positions.c.x).toBeGreaterThanOrEqual(s.positions.a.x + STEP);
    expect(s.positions.end.x).toBeGreaterThanOrEqual(s.positions.c.x + NODE_W + COL_GAP);
    expect(overlaps(s)).toEqual([]);
  });

  it('a shared downstream node waits for every moved predecessor, in any definition order', () => {
    // start → f 分兩路：f → p → q → m（長）、f → r → m（短），插在短路上讓它變成較晚的那一路
    const nodes = [node('start', 'start'), node('f', 'fork'), appr('p'), appr('q'), appr('r'), node('m', 'join', { forkId: 'f' })];
    for (const order of [nodes, [...nodes].reverse()]) {
      const before = mk(order, [edge('e1', 'start', 'f'), edge('fp', 'f', 'p'), edge('pq', 'p', 'q'), edge('qm', 'q', 'm'), edge('fr', 'f', 'r'), edge('rm', 'r', 'm')]);
      const xy = (x: number, y: number) => ({ x: x * STEP, y });
      before.positions = { start: xy(0, 0), f: xy(1, 0), p: xy(2, -100), q: xy(3, -100), r: xy(2, 100), m: xy(4, 0) };
      let s = insertOnEdge(before, 'fr', 'approval', opts);
      s = insertOnEdge(s, 'fr', 'approval', opts);
      for (const id of ['start', 'f', 'p', 'q']) expect(s.positions[id]).toEqual(before.positions[id]);
      expect(s.positions.r).toEqual(xy(4, 100));
      expect(s.positions.m).toEqual(xy(5, 0));
    }
  });

  it.each(['default', 'conditional'] as const)('inserting on the %s line of a condition keeps the line attributes and leaves the rest of the condition alone', (which) => {
    const before = tidied(insertOnEdge(tidied(line()), 'e2', 'condition', opts));
    const out = before.definition.edges.find((e) => e.from === 'cond-1' && !!e.default === (which === 'default'))!;
    const s = insertOnEdge(before, out.id, 'approval', opts);
    const n = added(before, s)[0];
    expect(s.definition.edges.find((e) => e.id === out.id)).toEqual({ ...out, to: n });
    const still = which === 'default' ? ['start', 'mgr', 'cond-1', 'approval-1'] : ['start', 'mgr', 'cond-1'];
    for (const id of still) expect(s.positions[id]).toEqual(before.positions[id]);
    for (const id of ids(before)) expect(s.positions[id].y).toBe(before.positions[id].y);
    expect(s.positions.fin.x).toBeGreaterThanOrEqual(s.positions[n].x + NODE_W + COL_GAP);
    expect(overlaps(s)).toEqual([]);
  });

  it('an unrelated node in the way is never moved; the new nodes go past it', () => {
    const before = tidied(line());
    before.definition.nodes.push(node('loose', 'approval'));
    before.positions.loose = { x: before.positions.fin.x, y: before.positions.fin.y + 100 };
    const s = insertOnEdge(before, 'e2', 'condition', opts);
    expect(s.positions.loose).toEqual(before.positions.loose);
    expect(overlaps(s)).toEqual([]);
  });
});

describe('addNode', () => {
  it('adding a fork on blank canvas brings its join and two branches without outer edges', () => {
    const s = addNode(line(), 'fork', { x: 900, y: 400 }, opts);
    const f = ids(s).find((i) => i.startsWith('fork-'))!;
    const j = s.definition.nodes.find((x) => x.kind === 'join')!;
    expect(j.forkId).toBe(f);
    expect(s.definition.edges.filter((e) => e.from === f)).toHaveLength(2);
    expect(s.definition.edges.filter((e) => e.to === f)).toHaveLength(0);
    expect(s.definition.edges.filter((e) => e.from === j.id)).toHaveLength(0);
    expect(s.positions[f]).toEqual({ x: 900, y: 400 });
    expect(s.definition.edges).toHaveLength(4 + 4);
    // 簽核節點的一條出線在匯合，所以本地不變式成立
    expect(localInvariants(s)).toEqual([]);
  });

  it('adding a condition, approval or end on blank canvas adds just that node at the given place', () => {
    for (const kind of ['condition', 'approval', 'end'] as const) {
      const base = line();
      const s = addNode(base, kind, { x: 10, y: 20 }, opts);
      expect(s.definition.nodes).toHaveLength(base.definition.nodes.length + 1);
      expect(s.definition.edges).toHaveLength(base.definition.edges.length);
      const added = s.definition.nodes.at(-1)!;
      expect(added.kind).toBe(kind);
      expect(s.positions[added.id]).toEqual({ x: 10, y: 20 });
    }
  });

  it('join is not offered by addNode', () => {
    const s = line();
    expect(addNode(s, 'join', { x: 0, y: 0 }, opts)).toBe(s);
    expect(addNode(s, 'start', { x: 0, y: 0 }, opts)).toBe(s);
  });
});

describe('connect and canConnect', () => {
  it('canConnect refuses into start, out of end, self loops, duplicate pairs and a second out edge of an approval node', () => {
    const d = line().definition;
    expect(canConnect(d, 'mgr', 'start')).toBe('intoStart');
    expect(canConnect(d, 'end', 'mgr')).toBe('outOfEnd');
    expect(canConnect(d, 'mgr', 'mgr')).toBe('selfLoop');
    expect(canConnect(d, 'mgr', 'fin')).toBe('duplicate');
    expect(canConnect(d, 'mgr', 'ceo')).toBe('outLimit');
    expect(canConnect(d, 'start', 'ceo')).toBe('outLimit');
    expect(canConnect(d, 'nope', 'ceo')).toBe('missing');
  });

  it('canConnect allows what the node kinds allow', () => {
    const s = addNode(line(), 'approval', { x: 0, y: 0 }, opts);
    const lone = s.definition.nodes.at(-1)!.id;
    expect(canConnect(s.definition, lone, 'end')).toBeNull();
    expect(canConnect(s.definition, 'ceo', 'end')).toBe('duplicate');
    const c = cond().definition;
    expect(canConnect(c, 'c', 'end')).toBeNull();
    expect(canConnect(c, 'c', 'x')).toBe('duplicate');
  });

  it('connect adds an edge with the next free edge code and refuses what canConnect refuses', () => {
    const s = addNode(line(), 'approval', { x: 0, y: 0 }, opts);
    const lone = s.definition.nodes.at(-1)!.id;
    const t = connect(s, lone, 'end');
    expect(t.definition.edges.at(-1)).toMatchObject({ from: lone, to: 'end', id: 'e-1' });
    expect(connect(t, lone, 'end')).toBe(t);
  });

  it('a condition can take a second out edge, which gets the next order', () => {
    const s = connect(cond(), 'c', 'end');
    const outs = conditionOutEdges(s.definition, 'c');
    expect(outs.map((e) => e.order ?? 'default')).toEqual([1, 2, 'default']);
    expect(outs[1].when).toBeUndefined();
  });

  it('a condition edge dragged out gets the same "條件 n" label as one made by insertOnEdge; the default edge has none', () => {
    const s = addNode(line(), 'condition', { x: 0, y: 0 }, opts);
    const c = s.definition.nodes.at(-1)!.id;
    const t = connect(connect(connect(s, c, 'end', opts), c, 'ceo', opts), c, 'fin', opts);
    const outs = conditionOutEdges(t.definition, c);
    expect(outs.map((e) => e.label)).toEqual([{ 'zh-TW': '條件 1' }, { 'zh-TW': '條件 2' }, undefined]);
    const inserted = insertOnEdge(line(), 'e2', 'condition', opts);
    expect(inserted.definition.edges.find((e) => e.order === 1)!.label).toEqual(outs[0].label);
  });

  it('the first out edge of a fresh condition becomes its default edge', () => {
    const s = addNode(line(), 'condition', { x: 0, y: 0 }, opts);
    const c = s.definition.nodes.at(-1)!.id;
    const t = connect(connect(s, c, 'end'), c, 'ceo');
    const outs = conditionOutEdges(t.definition, c);
    expect(outs.map((e) => e.default === true)).toEqual([false, true]);
    expect(outs[0]).toMatchObject({ order: 1, to: 'ceo' });
  });
});

describe('removeNode', () => {
  it('reconnecting around a removed node never makes a self loop (A→X→A)', () => {
    const s = mk([node('start', 'start'), appr('a'), appr('x'), node('end', 'end')], [edge('e1', 'start', 'a'), edge('e2', 'a', 'x'), edge('e3', 'x', 'a')]);
    const r = removeNode(s, 'x');
    expect(pairs(r)).toEqual(['start>a']);
  });

  it('removing a one-in one-out node bridges its neighbours and keeps the incoming edge\'s label and condition', () => {
    const s = cond();
    const withLabel = setEdge(line(), 'e2', { label: { 'zh-TW': '標籤' } });
    const t = removeNode(withLabel, 'fin');
    expect(ids(t)).not.toContain('fin');
    expect(edgeOf(t, 'mgr', 'ceo')).toMatchObject({ id: 'e2', label: { 'zh-TW': '標籤' } });
    expect(t.definition.edges.map((e) => e.id).sort()).toEqual(['e1', 'e2', 'e4']);
    expect(t.positions.fin).toBeUndefined();
    expect(localInvariants(t)).toEqual([]);
    // 條件的出線也一樣：條件 1 的線改指向下一個節點，條件與順序留下
    const u = removeNode(mk(
      [node('start', 'start'), node('c', 'condition'), appr('x'), appr('y'), node('end', 'end')],
      [edge('e1', 'start', 'c'), edge('e2', 'c', 'end', { default: true }), edge('e3', 'c', 'x', { order: 1, when: { all: [{ field: 1, op: 'gte', value: 1 }] } }), edge('e4', 'x', 'y'), edge('e5', 'y', 'end')],
    ), 'x');
    expect(edgeOf(u, 'c', 'y')).toMatchObject({ id: 'e3', order: 1, when: { all: [{ field: 1, op: 'gte', value: 1 }] } });
    expect(s.definition.edges).toHaveLength(5);
  });

  it('removing a node does not bridge when the bridge would duplicate an existing edge', () => {
    const t = removeNode(cond(), 'x');
    expect(pairs(t)).toEqual(['b>end', 'c>b', 'start>c']);
    // 條件 c 只剩預設線，本地不變式仍成立（驗證時才會指出出線不足）
    expect(localInvariants(t)).toEqual([]);
  });

  it('removing a notify node bridges like an approval node', () => {
    const s = mk([node('start', 'start'), appr('a'), node('n', 'notify'), node('end', 'end')], [edge('e1', 'start', 'a'), edge('e2', 'a', 'n'), edge('e3', 'n', 'end')]);
    expect(pairs(removeNode(s, 'n'))).toEqual(['a>end', 'start>a']);
  });

  it('fg5d: a new notify node (addNode and insertOnEdge) gets the U-b defaults: name, one initiator recipient, title {title}, empty body', () => {
    const o: EditOptions = { names, notifyDefaults: (n) => ({ name: { 'zh-TW': `通知 ${n}` }, title: { 'zh-TW': '{title}' } }) };
    const added = nodeOf(addNode(line(), 'notify', { x: 0, y: 0 }, o), 'notify-1');
    expect(added).toEqual({ id: 'notify-1', kind: 'notify', name: { 'zh-TW': '通知 1' }, recipients: [{ kind: 'initiator' }], template: { title: { 'zh-TW': '{title}' }, body: {} } });
    const ins = insertOnEdge(line(), 'e2', 'notify', o);
    expect(pairs(ins)).toEqual(['ceo>end', 'fin>ceo', 'mgr>notify-1', 'notify-1>fin', 'start>mgr']);
    expect(nodeOf(ins, 'notify-1').name).toEqual({ 'zh-TW': '通知 1' });
    expect(localInvariants(ins)).toEqual([]);
    // 第二個通知取下一個流水號；預設值各節點各自一份，不共用物件
    const two = addNode(addNode(line(), 'notify', { x: 0, y: 0 }, o), 'notify', { x: 0, y: 200 }, o);
    expect(nodeOf(two, 'notify-2').name).toEqual({ 'zh-TW': '通知 2' });
    expect(nodeOf(two, 'notify-2').recipients).not.toBe(nodeOf(two, 'notify-1').recipients);
  });

  it('removing a condition does not bridge', () => {
    const t = removeNode(cond(), 'c');
    expect(ids(t)).not.toContain('c');
    expect(pairs(t)).toEqual(['b>end', 'x>b']);
  });

  it('removing a fork with its join removes everything between them', () => {
    const s = insertOnEdge(line(), 'e2', 'fork', opts);
    const f = ids(s).find((i) => i.startsWith('fork-'))!;
    const t = removeNode(s, f, { withJoin: true });
    expect(ids(t)).toEqual(['start', 'mgr', 'fin', 'ceo', 'end']);
    expect(pairs(t)).toEqual(['ceo>end', 'fin>ceo', 'start>mgr']);
    for (const k of Object.keys(t.positions)) expect(ids(t)).toContain(k);
  });

  it('an unclosed fork block: removing it with its join only removes the nodes between them, not the rest of the main line or the end node', () => {
    // 編輯到一半：f 的分支 b 沒有接到匯合 j，直接走到 end；j 之後是 ceo → end
    const s = mk(
      [node('start', 'start'), node('f', 'fork'), appr('a'), appr('b'), node('j', 'join', { forkId: 'f', mode: 'all' }), appr('ceo'), node('end', 'end')],
      [edge('e1', 'start', 'f'), edge('e2', 'f', 'a'), edge('e3', 'a', 'j'), edge('e4', 'f', 'b'), edge('e5', 'b', 'end'), edge('e6', 'j', 'ceo'), edge('e7', 'ceo', 'end')],
    );
    const t = removeNode(s, 'f', { withJoin: true });
    expect(ids(t).sort()).toEqual(['b', 'ceo', 'end', 'start']);
    expect(pairs(t)).toEqual(['b>end', 'ceo>end']);
    for (const k of Object.keys(t.positions)) expect(ids(t)).toContain(k);
  });

  it('a fork whose branch ends in a dead end: the dead-end node is outside the block and stays', () => {
    const s = mk(
      [node('start', 'start'), node('f', 'fork'), appr('a'), appr('b'), node('j', 'join', { forkId: 'f', mode: 'all' }), node('end', 'end')],
      [edge('e1', 'start', 'f'), edge('e2', 'f', 'a'), edge('e3', 'a', 'j'), edge('e4', 'f', 'b'), edge('e5', 'j', 'end')],
    );
    const t = removeNode(s, 'f', { withJoin: true });
    expect(ids(t).sort()).toEqual(['b', 'end', 'start']);
  });

  it('removing a fork without its join keeps the rest', () => {
    const s = insertOnEdge(line(), 'e2', 'fork', opts);
    const f = ids(s).find((i) => i.startsWith('fork-'))!;
    const t = removeNode(s, f);
    expect(ids(t)).not.toContain(f);
    expect(t.definition.nodes.some((x) => x.kind === 'join')).toBe(true);
  });

  it('removing a nested fork block removes only the inner region', () => {
    let s = insertOnEdge(line(), 'e2', 'fork', opts);
    const outer = ids(s).find((i) => i.startsWith('fork-'))!;
    const branchEdge = s.definition.edges.find((e) => e.from === outer)!;
    s = insertOnEdge(s, branchEdge.id, 'fork', opts);
    const inner = ids(s).find((i) => i.startsWith('fork-') && i !== outer)!;
    const t = removeNode(s, inner, { withJoin: true });
    expect(t.definition.nodes.filter((x) => x.kind === 'fork').map((x) => x.id)).toEqual([outer]);
    expect(t.definition.nodes.filter((x) => x.kind === 'join')).toHaveLength(1);
  });

  it('start cannot be removed', () => {
    const s = line();
    expect(removeNode(s, 'start')).toBe(s);
    expect(removeNode(s, 'nope')).toBe(s);
  });

  it('removing an end node removes its edges', () => {
    const t = removeNode(line(), 'end');
    expect(ids(t)).not.toContain('end');
    expect(pairs(t)).not.toContain('ceo>end');
  });
});

describe('edges, nodes and positions', () => {
  it('removeEdge removes just that edge', () => {
    expect(pairs(removeEdge(line(), 'e2'))).toEqual(['ceo>end', 'fin>ceo', 'start>mgr']);
  });

  it('setNode and setEdge merge a patch and drop undefined values; moveNode sets the position', () => {
    let s = setNode(line(), 'mgr', { name: { 'zh-TW': '新名' }, dueHours: 8 });
    expect(nodeOf(s, 'mgr')).toMatchObject({ name: { 'zh-TW': '新名' }, dueHours: 8, kind: 'approval' });
    s = setNode(s, 'mgr', { dueHours: undefined });
    expect('dueHours' in nodeOf(s, 'mgr')).toBe(false);
    s = setEdge(s, 'e1', { label: { 'zh-TW': 'x' } });
    expect(s.definition.edges[0].label).toEqual({ 'zh-TW': 'x' });
    s = moveNode(s, 'mgr', { x: 5, y: 6 });
    expect(s.positions.mgr).toEqual({ x: 5, y: 6 });
    const same = line();
    expect(setNode(same, 'nope', { dueHours: 1 })).toBe(same);
    expect(moveNode(same, 'nope', { x: 1, y: 1 })).toBe(same);
  });

  it('reordering keeps the default edge last', () => {
    let s = connect(cond(), 'c', 'end');
    const second = conditionOutEdges(s.definition, 'c')[1].id;
    s = reorderConditionEdge(s, second, -1);
    let outs = conditionOutEdges(s.definition, 'c');
    expect(outs[0].id).toBe(second);
    expect(outs.map((e) => e.order ?? 'default')).toEqual([1, 2, 'default']);
    expect(outs.at(-1)!.default).toBe(true);
    // 往下一格回去；預設線與已到邊界的移動都不動
    s = reorderConditionEdge(s, second, 1);
    expect(conditionOutEdges(s.definition, 'c')[1].id).toBe(second);
    const same = s;
    expect(reorderConditionEdge(same, second, 1)).toBe(same);
    expect(reorderConditionEdge(same, conditionOutEdges(same.definition, 'c')[0].id, -1)).toBe(same);
    expect(reorderConditionEdge(same, 'e2', -1)).toBe(same);
    outs = conditionOutEdges(same.definition, 'c');
    expect(outs.at(-1)!.default).toBe(true);
  });

  it('renaming a code updates edges, forkId and positions', () => {
    const s = insertOnEdge(line(), 'e2', 'fork', opts);
    const f = ids(s).find((i) => i.startsWith('fork-'))!;
    const t = renameCode(s, f, 'split');
    expect(ids(t)).toContain('split');
    expect(ids(t)).not.toContain(f);
    expect(t.definition.nodes.find((x) => x.kind === 'join')!.forkId).toBe('split');
    expect(t.definition.edges.filter((e) => e.from === 'split')).toHaveLength(2);
    expect(t.definition.edges.some((e) => e.to === 'split')).toBe(true);
    expect(t.positions.split).toBeDefined();
    expect(t.positions[f]).toBeUndefined();
    expect(localInvariants(t)).toEqual([]);
  });

  it('renaming refuses a used, invalid or unknown code', () => {
    const s = line();
    expect(renameCode(s, 'mgr', 'fin')).toBe(s);
    expect(renameCode(s, 'mgr', 'Bad Code')).toBe(s);
    expect(renameCode(s, 'mgr', '1abc')).toBe(s);
    expect(renameCode(s, 'nope', 'ok')).toBe(s);
    expect(renameCode(s, 'mgr', 'mgr')).toBe(s);
  });
});

describe('relayout and topoOrder', () => {
  it('relayout gives every node a position', () => {
    const s = { ...cond(), positions: {} };
    const t = relayout(s);
    for (const n of t.definition.nodes) expect(t.positions[n.id]).toBeDefined();
  });

  it('relayout of an already tidy graph returns the same state (no empty undo step)', () => {
    const t = relayout(cond());
    expect(relayout(t)).toBe(t);
  });

  it('relayout widens the gap after a column that has labeled edges', () => {
    const t = relayout(cond());
    const plain = layoutLeftToRight(cond().definition.nodes, cond().definition.edges);
    expect(t.positions.x.x - t.positions.c.x).toBeGreaterThan(plain.positions.x.x - plain.positions.c.x);
  });

  it('topoOrder lists nodes from start', () => {
    expect(topoOrder(line().definition)).toEqual(['start', 'mgr', 'fin', 'ceo', 'end']);
    const c = cond().definition;
    const order = topoOrder(c);
    expect(order[0]).toBe('start');
    expect(order.indexOf('c')).toBeLessThan(order.indexOf('x'));
    expect(order.indexOf('x')).toBeLessThan(order.indexOf('b'));
    expect(order.at(-1)).toBe('end');
    expect(order).toHaveLength(c.nodes.length);
  });

  it('topoOrder puts unreachable nodes after the reachable ones', () => {
    const s = addNode(line(), 'approval', { x: 0, y: 0 }, opts);
    const order = topoOrder(s.definition);
    expect(order.slice(0, 5)).toEqual(['start', 'mgr', 'fin', 'ceo', 'end']);
    expect(order).toHaveLength(6);
  });
});

interface SharedCase { id: string; errors: unknown[]; definition: GraphDefinition }
const valid = (cases.cases as unknown as SharedCase[]).filter((c) => c.errors.length === 0);

describe('invariants over the shared valid cases', () => {
  it.each(valid.map((c) => [c.id, c] as const))('every operation on every valid shared case keeps the local invariants (%s)', (_id, c) => {
    const positions: GraphState['positions'] = {};
    c.definition.nodes.forEach((n, i) => { positions[n.id] = { x: i * 224, y: 0 }; });
    const base: GraphState = { definition: structuredClone(c.definition), positions };
    expect(localInvariants(base)).toEqual([]);
    for (const e of base.definition.edges) {
      for (const kind of ['approval', 'condition', 'fork'] as const) {
        const t = insertOnEdge(base, e.id, kind, opts);
        expect(localInvariants(t), `insert ${kind} on ${e.id}`).toEqual([]);
        expect(t.definition.nodes.length).toBeGreaterThan(base.definition.nodes.length);
      }
    }
    for (const n of base.definition.nodes) {
      const ins = base.definition.edges.filter((e) => e.to === n.id).length;
      const outs = base.definition.edges.filter((e) => e.from === n.id).length;
      if ((n.kind === 'approval' || n.kind === 'notify') && ins === 1 && outs === 1) {
        const t = removeNode(base, n.id);
        expect(t.definition.nodes).toHaveLength(base.definition.nodes.length - 1);
        // 刪掉一個節點後，簽核節點仍是一條出線、沒有重複的線（條件節點的出線不足留給驗證）
        expect(localInvariants(t), `remove ${n.id}`).toEqual([]);
        expect(t.definition.edges.filter((e) => e.from === n.id || e.to === n.id)).toEqual([]);
      }
    }
  });
});

describe('patch values are copied at the source (U60 regression)', () => {
  const whenOf = (s: GraphState) => edgeOf(s, 'c', 'x').when as { all: { value: unknown }[] };

  it('undo after: edit condition, edit label, edit condition again goes back to the first condition value', () => {
    // ConditionEditor 之後還會原地修改它發出去的那個物件；復原堆疊不能跟它共用
    const row = { cond: { field: 1, op: 'eq' as const, value: 1 } };
    let h = createHistory(cond());
    h = push(h, setEdge(h.present, 'e3', { when: { all: [row.cond] } }));
    h = push(h, setEdge(h.present, 'e3', { label: { 'zh-TW': 'L' } }));
    row.cond.value = 2;
    h = push(h, setEdge(h.present, 'e3', { when: { all: [row.cond] } }));
    expect(whenOf(h.present).all[0].value).toBe(2);
    h = undo(h);
    h = undo(h);
    expect(whenOf(h.present).all[0].value).toBe(1);
  });

  it('a patch made of Vue reactive proxies neither throws nor stays shared', () => {
    const when = reactive({ all: [{ field: 1, op: 'eq', value: 5 }] });
    const next = setEdge(cond(), 'e3', { when: when as never });
    when.all[0].value = 6;
    expect(whenOf(next).all[0].value).toBe(5);
    expect(() => setNode(next, 'x', { name: reactive({ 'zh-TW': 'n' }) })).not.toThrow();
    expect(() => moveNode(setEdge(next, 'e3', { label: undefined }), 'x', { x: 1, y: 1 })).not.toThrow();
  });
});
