import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, RouterView } from 'vue-router';
import type { ApprovalFlow, GraphDefinition } from 'src/domain/dynamic/approval-flow-types';
import type { DesignerField, ModuleDetail, Workflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { dynamicApi } from 'src/services/api/dynamic-api';
import { BUILTIN_LOCALES } from 'src/i18n/locale';
import { setLocaleInfos } from 'src/i18n/locale-settings';
import { resetUiMessagesForTests } from 'src/i18n/ui-messages';
import * as uiMessages from 'src/i18n/ui-messages';
import FlowDesignerPage from './FlowDesignerPage.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getModule: vi.fn(), getWorkflow: vi.fn(), getApprovalFlow: vi.fn(), getApprovalFlows: vi.fn(), getMe: vi.fn(), getUsers: vi.fn(), getGroups: vi.fn(), getEffectivePolicies: vi.fn(), getModulePolicies: vi.fn(), validateApprovalFlow: vi.fn(), saveApprovalFlowDraft: vi.fn(), createApprovalFlowDraft: vi.fn(), discardApprovalFlowDraft: vi.fn(), deleteApprovalFlow: vi.fn(), publishApprovalFlow: vi.fn(), previewApprovalDraft: vi.fn(), getPagedRecords: vi.fn(), getUiMessages: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const canvasCalls = vi.hoisted(() => ({ fitAll: vi.fn(), focusNode: vi.fn(), dropAt: vi.fn(), centerPosition: vi.fn(() => ({ x: 600, y: 400 })) }));
// 真實的畫布只在瀏覽器驗；這裡的替身把收到的節點與線寫成文字，並提供觸發事件的按鈕。
const CanvasStub = defineComponent({
  name: 'DesignerCanvas', props: ['canvasId', 'nodes', 'edges', 'draggable', 'initialNodes', 'canConnect', 'insertKinds'], emits: ['node-open', 'edge-open', 'pane-click', 'node-move', 'connect', 'edge-insert'],
  setup(p, { emit, expose }) {
    expose(canvasCalls);
    return () => h('div', { 'data-testid': 'canvas', 'data-id': p.canvasId, 'data-draggable': String(p.draggable), 'data-initial': JSON.stringify(p.initialNodes ?? null) }, [
      ...p.nodes.map((n: { id: string; data: { label: string }; position: { x: number } }) => h('button', { 'data-testid': `n-${n.id}`, 'data-x': n.position.x, onClick: () => emit('node-open', n.id) }, n.data.label)),
      h('button', { 'data-testid': 'move-a', onClick: () => emit('node-move', 'a', { x: 500, y: 40 }) }),
      h('button', { 'data-testid': 'pane', onClick: () => emit('pane-click') }),
      h('div', { 'data-testid': 'trial-states', 'data-nodes': JSON.stringify(Object.fromEntries(p.nodes.map((n: { id: string; data: { trial?: { state: string } } }) => [n.id, n.data.trial?.state ?? null]))), 'data-edges': p.edges.map((e: { class: string }) => e.class).join('|') }),
      h('button', { 'data-testid': 'edge-e1', onClick: () => emit('edge-open', 'e1') }),
      h('button', { 'data-testid': 'plus-e2-condition', 'data-kinds': JSON.stringify(p.insertKinds ?? null), onClick: () => emit('edge-insert', 'e2', 'condition') }),
      h('button', { 'data-testid': 'connect-a-s', 'data-ok': String(p.canConnect?.('a', 's') ?? null), onClick: () => emit('connect', 'a', 's') }),
    ]);
  },
});

const num: DesignerField = {
  id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, blockId: 1, sequence: 1, status: 'Active',
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
  options: [11, 12].map((n) => ({ id: n, value: `o${n}`, label: { 'zh-TW': `狀態${n}` }, sequence: n, active: true })),
};
const mod: ModuleDetail = { id: 1, key: 'doc', programCode: 'P', name: { 'zh-TW': '單據' }, status: 'Active', version: 1, blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields: [num] }] };
const wf: Workflow = { statusFieldId: 5, initialOptionId: 11, states: [{ optionId: 11, readOnly: false }, { optionId: 12, readOnly: false }], transitions: [] };
const def = (label = '財務'): GraphDefinition => ({
  shape: 'graph', stages: [],
  nodes: [{ id: 's', kind: 'start' }, { id: 'a', kind: 'approval', name: { 'zh-TW': label }, approvers: { source: 'manager', level: 1 }, mode: 'any', editableFields: [], onEmpty: 'fallback' }, { id: 'e', kind: 'end' }],
  edges: [{ id: 'e1', from: 's', to: 'a' }, { id: 'e2', from: 'a', to: 'e' }],
});
const flow = (p: Partial<ApprovalFlow> = {}): ApprovalFlow => ({
  key: 'po', name: { 'zh-TW': '採購流程' }, toOptionId: 12, priority: 1, active: true, used: false, pendingCount: 0, moduleKey: 'doc', version: 1, versionId: 3, definition: def(), graph: def(), ...p,
});

let router: ReturnType<typeof createRouter>;
async function mountAt(url: string, opts: { flow?: ApprovalFlow | 404; edit?: boolean; width?: number; flowError?: number; moduleError?: number; meError?: boolean; locale?: string } = {}) {
  window.innerWidth = opts.width ?? 1366;
  window.dispatchEvent(new Event('resize'));
  if (opts.moduleError) api.getModule.mockRejectedValue({ status: opts.moduleError }); else api.getModule.mockResolvedValue(mod);
  api.getWorkflow.mockResolvedValue(wf as never);
  if (opts.flow === 404 || opts.flowError) api.getApprovalFlow.mockRejectedValue({ status: opts.flowError ?? 404 });
  else api.getApprovalFlow.mockReturnValue(Promise.resolve(opts.flow ?? flow()) as never);
  api.getApprovalFlows.mockResolvedValue([]);
  if (opts.meError) api.getMe.mockRejectedValue({ status: 500 });
  else api.getMe.mockResolvedValue({ designer: { read: true, add: true, edit: opts.edit ?? true, delete: true } } as never);
  api.getUsers.mockResolvedValue([]);
  api.getGroups.mockResolvedValue([]);
  api.getEffectivePolicies.mockResolvedValue({ values: {} } as never);
  api.getModulePolicies.mockResolvedValue([]);
  const stub = { template: '<i/>' };
  router = createRouter({
    history: createMemoryHistory(),
    routes: [
      { path: '/system/dynamic-modules/:moduleKey', name: 'editor', component: stub },
      { path: '/system/dynamic-modules/:moduleKey/approval-flows/_new', name: 'flow-designer-new', component: FlowDesignerPage, meta: { collapseDrawer: true } },
      { path: '/system/dynamic-modules/:moduleKey/approval-flows/:flowKey', name: 'flow-designer', component: FlowDesignerPage, meta: { collapseDrawer: true } },
    ],
  });
  await router.push(url);
  const i18n = createI18n({ legacy: false, locale: opts.locale ?? 'zh-TW', fallbackLocale: 'zh-TW', missingWarn: false, fallbackWarn: false, messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(RouterView))) };
  const w = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [createPinia(), [quasar.Quasar, { components: quasar, plugins: { Notify: quasar.Notify } }], router, i18n, [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]],
      stubs: { DesignerCanvas: CanvasStub },
    },
  });
  await new Promise((r) => setTimeout(r, 80));
  await flushPromises();
  return w;
}
const url = (key = 'po') => `/system/dynamic-modules/doc/approval-flows/${key}`;

describe('FlowDesignerPage', () => {
  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  });
  // Quasar Screen 以 setTimeout 延後處理 resize；等它跑完，避免檔案結束、jsdom 拆掉後才觸發而丟 window is not defined
  afterEach(async () => {
    window.innerWidth = 1366;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 100));
  });

  it('shows a title bar and canvas skeleton while loading, gone once the flow is drawn', async () => {
    const loading = await mountAt(url(), { flow: new Promise(() => {}) as never });
    const sk = loading.get('[data-testid="loading-skeleton"]');
    expect(sk.attributes('aria-busy')).toBe('true');
    expect(sk.attributes('aria-label')).toBe(zhTW.designer.loading);
    expect(sk.findAll('.q-skeleton')).toHaveLength(2);
    loading.unmount();
    const done = await mountAt(url());
    expect(done.find('[data-testid="loading-skeleton"]').exists()).toBe(false);
    expect(done.find('[data-testid="canvas"]').exists()).toBe(true);
    done.unmount();
  });

  it('loads the draft when there is one, else the published graph', async () => {
    const withDraft = await mountAt(url(), { flow: flow({ draft: { definition: def('草稿財務') }, draftRev: 'r1' }) });
    expect(withDraft.find('[data-testid="n-a"]').text()).toBe('草稿財務');
    withDraft.unmount();
    const published = await mountAt(url());
    expect(published.find('[data-testid="n-a"]').text()).toBe('財務');
    published.unmount();
  });

  it('a flow without layout is laid out left to right', async () => {
    const w = await mountAt(url());
    const xs = ['s', 'a', 'e'].map((id) => Number(w.get(`[data-testid="n-${id}"]`).attributes('data-x')));
    expect(xs[0]).toBeLessThan(xs[1]);
    expect(xs[1]).toBeLessThan(xs[2]);
    w.unmount();
  });

  it('uses the flow-keyed canvas id, and designer-new for a new flow', async () => {
    const w = await mountAt(url());
    expect(w.get('[data-testid="canvas"]').attributes('data-id')).toBe('designer-po');
    w.unmount();
    const n = await mountAt('/system/dynamic-modules/doc/approval-flows/_new?target=12');
    expect(n.get('[data-testid="canvas"]').attributes('data-id')).toBe('designer-new');
    expect(n.findAll('[data-testid^="n-"]').length).toBe(3);
    n.unmount();
  });

  it('the new-flow route is _new so a flow coded new still opens', async () => {
    const w = await mountAt(url('new'), { flow: flow({ key: 'new' }) });
    expect(api.getApprovalFlow).toHaveBeenCalledWith('new');
    expect(w.get('[data-testid="n-a"]').text()).toBe('財務');
    expect(router.currentRoute.value.name).toBe('flow-designer');
    w.unmount();
  });

  it('a wrong moduleKey in the url is replaced with the flow module', async () => {
    const w = await mountAt('/system/dynamic-modules/other/approval-flows/po', { flow: flow({ moduleKey: 'doc' }) });
    expect(router.currentRoute.value.params.moduleKey).toBe('doc');
    w.unmount();
  });

  it('?node= selects that node and opens the properties; an unknown node is ignored; the query survives the module-key redirect (px1c AC-29)', async () => {
    const w = await mountAt(`${url()}?node=a`);
    expect(w.get('[data-testid="de-panel-title"]').text()).toBe('財務');
    expect(canvasCalls.focusNode).toHaveBeenCalledWith('a', 0);
    w.unmount();

    canvasCalls.focusNode.mockClear();
    const missing = await mountAt(`${url()}?node=gone`);
    expect(missing.find('[data-testid="de-load-failed"]').exists()).toBe(false);
    expect(missing.find('[data-testid="canvas"]').exists()).toBe(true);
    expect(canvasCalls.focusNode).not.toHaveBeenCalled();
    missing.unmount();

    const moved = await mountAt('/system/dynamic-modules/other/approval-flows/po?node=a', { flow: flow({ moduleKey: 'doc' }) });
    expect(router.currentRoute.value.params.moduleKey).toBe('doc');
    expect(router.currentRoute.value.query.node).toBe('a');
    await new Promise((r) => setTimeout(r, 200));
    await flushPromises();
    expect(moved.get('[data-testid="de-panel-title"]').text()).toBe('財務');
    moved.unmount();
  });

  it('?node= on a phone opens the properties dialog straight away; the skipped-group hint shows for that node (px1c AC-29、AC-30)', async () => {
    const skipped = def();
    skipped.nodes![1] = { ...skipped.nodes![1], approvers: { source: 'group', groupIds: [1], unmatchedGroups: ['董事會'] } };
    // Quasar 的螢幕寬度以 resize 事件延後更新；先等它到 390，頁面載入選取時才會走手機的對話框
    window.innerWidth = 390;
    window.dispatchEvent(new Event('resize'));
    await new Promise((r) => setTimeout(r, 150));
    const w = await mountAt(`${url()}?node=a`, { width: 390, flow: flow({ definition: skipped, graph: skipped }) });
    expect(document.body.querySelector('[data-testid="de-phone-panel"]')).not.toBeNull();
    expect(document.body.querySelector('[data-testid="source-unmatched-groups"]')?.textContent).toContain('董事會');
    w.unmount();
  });

  it('dragging a node on a tablet moves it and marks unsaved', async () => {
    const w = await mountAt(url(), { width: 820 });
    expect(w.get('[data-testid="canvas"]').attributes('data-draggable')).toBe('true');
    expect(w.find('[data-testid="de-unsaved"]').exists()).toBe(false);
    await w.get('[data-testid="move-a"]').trigger('click');
    expect(w.get('[data-testid="n-a"]').attributes('data-x')).toBe('500');
    expect(w.find('[data-testid="de-unsaved"]').text()).toBe('未儲存');
    w.unmount();
  });

  it('phone: nodes are not draggable and tapping opens the properties dialog', async () => {
    const w = await mountAt(url(), { width: 390 });
    expect(w.get('[data-testid="canvas"]').attributes('data-draggable')).toBe('false');
    expect(document.body.querySelector('[data-testid="de-phone-panel"]')).toBeNull();
    await w.get('[data-testid="n-a"]').trigger('click');
    await flushPromises();
    expect(document.body.querySelector('[data-testid="de-phone-panel"]')).not.toBeNull();
    w.unmount();
  });

  it('phone first screen frames the first 3 nodes in topological order; tablet and up frame the whole graph (J66)', async () => {
    const phone = await mountAt(url(), { width: 390 });
    expect(JSON.parse(phone.get('[data-testid="canvas"]').attributes('data-initial')!)).toEqual(['s', 'a', 'e']);
    phone.unmount();
    const long = await mountAt(url(), { width: 390, flow: flow({ definition: { ...def(), nodes: [...def().nodes, { id: 'x', kind: 'notify' }], edges: [{ id: 'e1', from: 's', to: 'a' }, { id: 'e3', from: 'a', to: 'x' }, { id: 'e4', from: 'x', to: 'e' }] }, graph: undefined }) });
    expect(JSON.parse(long.get('[data-testid="canvas"]').attributes('data-initial')!)).toEqual(['s', 'a', 'x']);
    long.unmount();
    const tablet = await mountAt(url(), { width: 820 });
    expect(tablet.get('[data-testid="canvas"]').attributes('data-initial')).toBe('null');
    tablet.unmount();
  });

  it('tablet: the panel is a drawer that opens on a node and closes on the empty canvas, and the node is scrolled into view', async () => {
    const w = await mountAt(url(), { width: 820 });
    expect(w.find('[data-testid="de-drawer"]').exists()).toBe(false);
    expect(w.find('[data-testid="de-dock"]').exists()).toBe(false);
    await w.get('[data-testid="n-a"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-testid="de-drawer"]').exists()).toBe(true);
    expect(canvasCalls.focusNode).toHaveBeenCalledWith('a', 360);
    await w.get('[data-testid="pane"]').trigger('click');
    expect(w.find('[data-testid="de-drawer"]').exists()).toBe(false);
    w.unmount();
  });

  it('laptop and desktop dock the panel; desktop is wider', async () => {
    const laptop = await mountAt(url(), { width: 1366 });
    expect(laptop.get('[data-testid="de-dock"]').attributes('style')).toContain('360px');
    laptop.unmount();
    const desktop = await mountAt(url(), { width: 1920 });
    expect(desktop.get('[data-testid="de-dock"]').attributes('style')).toContain('440px');
    desktop.unmount();
  });

  it.each([
    [390, true, true], [390, false, false], [820, true, false], [1366, false, false],
  ])('%ipx、觸控 %s：工具列收合 %s（只有手機觸控把次要操作收進「更多」，滑鼠的工具列不變）', async (width, coarse, collapsed) => {
    vi.stubGlobal('matchMedia', (query: string) => ({ matches: coarse && query === '(pointer: coarse)', addEventListener() {}, removeEventListener() {} }));
    const w = await mountAt(url(), { width });
    expect(w.find('[data-testid="tb-validate"]').exists()).toBe(!collapsed);
    expect(w.find('[data-testid="tb-fit"]').exists()).toBe(!collapsed);
    expect(w.find('[data-testid="tb-more"]').exists()).toBe(collapsed);
    expect(w.find('[data-testid="tb-publish"]').exists()).toBe(true);
    w.unmount();
    vi.unstubAllGlobals();
  });

  it('同一個頁面：指標型別或寬度改變，工具列收合跟著變（390↔820），離開頁面時移除監聽', async () => {
    const pointer = { matches: true, listeners: new Set<() => void>() };
    vi.stubGlobal('matchMedia', (query: string) => ({
      get matches() { return query === '(pointer: coarse)' && pointer.matches; },
      addEventListener: (_: string, f: () => void) => { if (query === '(pointer: coarse)') pointer.listeners.add(f); },
      removeEventListener: (_: string, f: () => void) => { pointer.listeners.delete(f); },
    }));
    const w = await mountAt(url(), { width: 390 });
    const collapsed = () => !w.find('[data-testid="tb-validate"]').exists();
    const resize = async (width: number) => {
      window.innerWidth = width;
      window.dispatchEvent(new Event('resize'));
      await new Promise((r) => setTimeout(r, 100));
      await flushPromises();
    };
    const setPointer = async (coarse: boolean) => {
      pointer.matches = coarse;
      pointer.listeners.forEach((f) => f());
      await flushPromises();
    };
    expect(collapsed()).toBe(true);
    await resize(820);
    expect(collapsed()).toBe(false);
    await resize(390);
    expect(collapsed()).toBe(true);
    await setPointer(false);
    expect(collapsed()).toBe(false);
    await setPointer(true);
    expect(collapsed()).toBe(true);
    w.unmount();
    expect(pointer.listeners.size).toBe(0);
    vi.unstubAllGlobals();
  });

  it('瀏覽器沒有 matchMedia 時，390 寬也不收合', async () => {
    vi.stubGlobal('matchMedia', undefined);
    const w = await mountAt(url(), { width: 390 });
    expect(w.find('[data-testid="tb-validate"]').exists()).toBe(true);
    w.unmount();
    vi.unstubAllGlobals();
  });

  it('read-only designer sees the graph with no drag; the toolbar has no undo', async () => {
    const w = await mountAt(url(), { edit: false });
    expect(w.get('[data-testid="canvas"]').attributes('data-draggable')).toBe('false');
    expect(w.find('[data-testid="de-readonly"]').exists()).toBe(true);
    expect(w.find('[data-testid="tb-undo"]').exists()).toBe(false);
    expect(w.find('[data-testid="tb-fit"]').exists()).toBe(true);
    await w.get('[data-testid="move-a"]').trigger('click');
    expect(w.find('[data-testid="de-unsaved"]').exists()).toBe(false);
    w.unmount();
  });

  it('the flow name is disabled for a read-only designer and editable with designer.edit (U62, #38)', async () => {
    for (const edit of [false, true]) {
      const w = await mountAt(url(), { edit });
      const name = w.get('[data-testid="flow-props-panel"] [data-testid="i18n-zh-TW"] input').element as HTMLInputElement;
      expect(name.value).toBe('採購流程');
      expect(name.disabled).toBe(!edit);
      w.unmount();
    }
  });

  it('structure editing (fg3e): laptop has the full palette, tablet a compact one; phone and read-only have none, and no relayout or delete', async () => {
    const laptop = await mountAt(url(), { width: 1366 });
    expect(laptop.get('[data-testid="de-palette"]').classes()).not.toContain('de-palette-compact');
    expect(laptop.find('[data-testid="tb-relayout"]').exists()).toBe(true);
    laptop.unmount();
    const tablet = await mountAt(url(), { width: 820 });
    expect(tablet.get('[data-testid="de-palette"]').classes()).toContain('de-palette-compact');
    tablet.unmount();
    for (const o of [{ width: 390 }, { edit: false }]) {
      const w = await mountAt(url(), o);
      expect(w.find('[data-testid="de-palette"]').exists()).toBe(false);
      expect(w.find('[data-testid="tb-relayout"]').exists()).toBe(false);
      expect(w.find('[data-testid="tb-remove"]').exists()).toBe(false);
      w.unmount();
    }
  });

  it('a palette drop on a line inserts there; a tap adds at the centre; both select the new node and mark unsaved', async () => {
    const w = await mountAt(url());
    canvasCalls.dropAt.mockReturnValueOnce({ position: { x: 300, y: 40 }, edgeId: 'e2' });
    w.findComponent({ name: 'DesignerPalette' }).vm.$emit('drop', 'approval', 500, 300);
    await flushPromises();
    expect(canvasCalls.dropAt).toHaveBeenCalledWith(500, 300);
    expect(w.find('[data-testid="n-approval-1"]').exists()).toBe(true);
    expect(w.get('[data-testid="de-panel-title"]').text()).toBe('簽核 1');
    expect(w.find('[data-testid="de-unsaved"]').exists()).toBe(true);
    await w.get('[data-testid="de-palette-end"]').trigger('click');
    expect(w.get('[data-testid="n-end-1"]').attributes('data-x')).toBe('600');
    w.unmount();
  });

  it('the plus on a line inserts the chosen kind; connect asks canConnect and refuses into start', async () => {
    const w = await mountAt(url());
    expect(JSON.parse(w.get('[data-testid="plus-e2-condition"]').attributes('data-kinds')!).map((k: { kind: string }) => k.kind)).toEqual(['approval', 'condition', 'notify', 'fork']);
    expect(w.get('[data-testid="connect-a-s"]').attributes('data-ok')).toBe('false');
    await w.get('[data-testid="plus-e2-condition"]').trigger('click');
    expect(w.find('[data-testid="n-cond-1"]').exists()).toBe(true);
    await w.get('[data-testid="connect-a-s"]').trigger('click');
    await w.get('[data-testid="tb-undo"]').trigger('click');
    expect(w.find('[data-testid="n-cond-1"]').exists()).toBe(false);
    w.unmount();
  });

  it('Delete removes the selected node (not when typing in a field); a fork asks whether to take its join along', async () => {
    const w = await mountAt(url());
    await w.get('[data-testid="n-a"]').trigger('click');
    const input = document.body.querySelector('[data-testid="de-panel"] input') as HTMLInputElement;
    expect(input).not.toBeNull();
    input.dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete', bubbles: true }));
    expect(w.find('[data-testid="n-a"]').exists()).toBe(true);
    // 焦點在屬性面板裡的其他控制項（單選、開關、按鈕）也不刪：只有畫布或 body 上才刪
    document.body.querySelector('[data-testid="de-panel"]')!.dispatchEvent(new KeyboardEvent('keydown', { key: 'Backspace', bubbles: true }));
    await flushPromises();
    expect(w.find('[data-testid="n-a"]').exists()).toBe(true);
    window.dispatchEvent(new KeyboardEvent('keydown', { key: 'Delete' }));
    await flushPromises();
    expect(w.find('[data-testid="n-a"]').exists()).toBe(false);
    await w.get('[data-testid="tb-undo"]').trigger('click');
    // 分支：插入後選取分支節點，按刪除先問
    w.findComponent({ name: 'DesignerCanvas' }).vm.$emit('edge-insert', 'e2', 'fork');
    await flushPromises();
    await w.get('[data-testid="tb-remove"]').trigger('click');
    await flushPromises();
    expect(document.body.querySelector('[data-testid="fork-dialog"]')).not.toBeNull();
    (document.body.querySelector('[data-testid="fork-with-join"]') as HTMLElement).click();
    await flushPromises();
    expect(w.find('[data-testid="n-fork-1"]').exists()).toBe(false);
    expect(w.find('[data-testid="n-join-1"]').exists()).toBe(false);
    w.unmount();
  });

  it('relayout recomputes positions as one undo step and fits the view', async () => {
    const w = await mountAt(url());
    await w.get('[data-testid="move-a"]').trigger('click');
    await w.get('[data-testid="tb-relayout"]').trigger('click');
    await flushPromises();
    expect(w.get('[data-testid="n-a"]').attributes('data-x')).not.toBe('500');
    expect(canvasCalls.fitAll).toHaveBeenCalled();
    await w.get('[data-testid="tb-undo"]').trigger('click');
    expect(w.get('[data-testid="n-a"]').attributes('data-x')).toBe('500');
    w.unmount();
  });

  it('a missing flow shows not found with a back button', async () => {
    const w = await mountAt(url('zzz'), { flow: 404 });
    expect(w.get('[data-testid="de-not-found"]').text()).toContain('找不到流程');
    w.unmount();
  });

  it('no permission shows the forbidden notice, not "load failed" (flow 403, module 403, read-only on _new)', async () => {
    for (const o of [{ flowError: 403 }, { moduleError: 403 }]) {
      const w = await mountAt(url(), o);
      expect(w.find('[data-testid="forbidden"]').exists()).toBe(true);
      expect(w.find('[data-testid="de-load-failed"]').exists()).toBe(false);
      w.unmount();
    }
    const ro = await mountAt('/system/dynamic-modules/doc/approval-flows/_new?target=12', { edit: false });
    expect(ro.find('[data-testid="forbidden"]').exists()).toBe(true);
    expect(ro.find('[data-testid="canvas"]').exists()).toBe(false);
    ro.unmount();
    const rw = await mountAt('/system/dynamic-modules/doc/approval-flows/_new?target=12');
    expect(rw.find('[data-testid="forbidden"]').exists()).toBe(false);
    rw.unmount();
  });

  it('a failed permission lookup is a load failure, not an endless spinner', async () => {
    const w = await mountAt(url(), { meError: true });
    expect(w.find('[data-testid="de-load-failed"]').exists()).toBe(true);
    w.unmount();
  });

  it('a stage-format (sequence) flow opens as the converted straight graph with the conversion notice (§10.7, J14)', async () => {
    const seq = flow({ definition: { shape: 'sequence', stages: [] } as never, graph: def('轉來的關卡'), pendingCount: 4 });
    const w = await mountAt(url(), { flow: seq });
    expect(router.currentRoute.value.name).toBe('flow-designer');
    expect(w.get('[data-testid="de-sequence-notice"]').text()).toBe('這條流程已轉成流程圖；發布後以流程圖保存，進行中的 4 張單照舊版走完');
    expect(w.find('[data-testid="n-a"]').text()).toBe('轉來的關卡');
    w.unmount();
  });

  it('a graph flow and a new flow show no conversion notice', async () => {
    const g = await mountAt(url());
    expect(g.find('[data-testid="de-sequence-notice"]').exists()).toBe(false);
    g.unmount();
    const n = await mountAt('/system/dynamic-modules/doc/approval-flows/_new?target=12');
    expect(n.find('[data-testid="de-sequence-notice"]').exists()).toBe(false);
    n.unmount();
  });

  it('a sequence flow converted to a graph can be saved as a draft (the graph is what is sent)', async () => {
    const seq = flow({ definition: { shape: 'sequence', stages: [] } as never, graph: def('轉來的關卡') });
    api.saveApprovalFlowDraft.mockResolvedValue(flow({ draft: { definition: def() }, draftRev: 'r2' }) as never);
    const w = await mountAt(url(), { flow: seq });
    await w.get('[data-testid="move-a"]').trigger('click');
    await w.get('[data-testid="tb-save"]').trigger('click');
    await flushPromises();
    expect(api.saveApprovalFlowDraft).toHaveBeenCalledTimes(1);
    expect(api.saveApprovalFlowDraft.mock.calls[0][1].definition.shape).toBe('graph');
    w.unmount();
  });

  it('back goes to the flows tab of the module and focuses the target state and the flow card', async () => {
    const w = await mountAt(url());
    await w.get('[data-testid="de-back"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/system/dynamic-modules/doc?tab=approvalFlows&target=12&flow=po');
    w.unmount();
  });

  it('back from a new flow that was never saved has no flow to return the focus to', async () => {
    const w = await mountAt('/system/dynamic-modules/doc/approval-flows/_new?target=12');
    await w.get('[data-testid="de-back"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/system/dynamic-modules/doc?tab=approvalFlows');
    w.unmount();
  });

  it('a ?target= that is not a positive integer is ignored: nothing is prefilled', async () => {
    api.validateApprovalFlow.mockResolvedValue({ errors: {}, warnings: [], newVersion: false, pendingCount: 0 });
    for (const bad of ['abc', '-3', '1.5', '0']) {
      api.validateApprovalFlow.mockClear();
      const w = await mountAt(`/system/dynamic-modules/doc/approval-flows/_new?target=${bad}`);
      await w.get('[data-testid="tb-validate"]').trigger('click');
      await flushPromises();
      // Without a target the designer stops on "target required" before anything is sent; a NaN target would be sent.
      expect(api.validateApprovalFlow, bad).not.toHaveBeenCalled();
      w.unmount();
    }
  });

  it('the conversion notice says no records are in progress when there are none', async () => {
    const seq = flow({ definition: { shape: 'sequence', stages: [] } as never, graph: def('轉來的關卡'), pendingCount: 0 });
    const w = await mountAt(url(), { flow: seq });
    expect(w.get('[data-testid="de-sequence-notice"]').text()).toBe('這條流程已轉成流程圖；發布後以流程圖保存，已送出的單不受影響');
    w.unmount();
  });

  it('leaving in-app with unsaved changes offers leave or cancel (U52)', async () => {
    const w = await mountAt(url());
    await w.get('[data-testid="move-a"]').trigger('click');
    void router.push('/system/dynamic-modules/doc');
    await flushPromises();
    expect(router.currentRoute.value.name).toBe('flow-designer');
    const cancel = document.body.querySelector('[data-testid="de-leave-cancel"]') as HTMLElement;
    expect(cancel).not.toBeNull();
    cancel.click();
    await flushPromises();
    expect(router.currentRoute.value.name).toBe('flow-designer');
    void router.push('/system/dynamic-modules/doc');
    await flushPromises();
    (document.body.querySelector('[data-testid="de-leave-discard"]') as HTMLElement).click();
    await flushPromises();
    expect(router.currentRoute.value.name).toBe('editor');
    w.unmount();
  });

  it('leaving with nothing unsaved does not ask', async () => {
    const w = await mountAt(url());
    await router.push('/system/dynamic-modules/doc');
    expect(router.currentRoute.value.name).toBe('editor');
    w.unmount();
  });

  it('closing the tab with unsaved changes sets the native beforeunload prompt', async () => {
    const w = await mountAt(url());
    const clean = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(clean);
    expect(clean.defaultPrevented).toBe(false);
    await w.get('[data-testid="move-a"]').trigger('click');
    const dirty = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(dirty);
    expect(dirty.defaultPrevented).toBe(true);
    w.unmount();
    const after = new Event('beforeunload', { cancelable: true });
    window.dispatchEvent(after);
    expect(after.defaultPrevented).toBe(false);
  });

  const nodeError = { errors: { 'definition.nodes[1].approvers': ['請選簽核人'] }, warnings: [], newVersion: false, pendingCount: 0 };

  it('validate marks the node and lists the issue; clicking the issue selects the node, pans to it and opens its panel', async () => {
    api.validateApprovalFlow.mockResolvedValue(nodeError);
    const w = await mountAt(url());
    expect(w.find('[data-testid="de-issues"]').exists()).toBe(false);
    await w.get('[data-testid="tb-validate"]').trigger('click');
    await flushPromises();
    expect(w.get('[data-testid="tb-errors"]').text()).toContain('1');
    expect(w.find('[data-testid="de-issues"]').exists()).toBe(true);
    await w.get('[data-testid="de-issue-0"]').trigger('click');
    await flushPromises();
    expect(canvasCalls.focusNode).toHaveBeenCalledWith('a', 0);
    expect(w.get('[data-testid="de-panel-title"]').text()).toBe('財務');
    expect(w.get('[data-testid="de-panel"]').text()).toContain('請選簽核人');
    w.unmount();
  });

  it('save draft from the toolbar sends the working copy and clears the unsaved mark', async () => {
    api.saveApprovalFlowDraft.mockResolvedValue(flow({ draft: { definition: def() }, draftRev: 'r2' }) as never);
    const w = await mountAt(url());
    await w.get('[data-testid="move-a"]').trigger('click');
    expect(w.find('[data-testid="de-unsaved"]').exists()).toBe(true);
    await w.get('[data-testid="tb-save"]').trigger('click');
    await flushPromises();
    expect(api.saveApprovalFlowDraft).toHaveBeenCalledTimes(1);
    const body = api.saveApprovalFlowDraft.mock.calls[0][1];
    expect(body.layout?.nodes.a).toMatchObject({ x: 500 });
    expect(w.find('[data-testid="de-unsaved"]').exists()).toBe(false);
    w.unmount();
  });

  it('a flow that was published and has a draft can discard it after a confirmation', async () => {
    api.discardApprovalFlowDraft.mockResolvedValue(flow() as never);
    const w = await mountAt(url(), { flow: flow({ draft: { definition: def('草稿財務') }, draftRev: 'r1' }) });
    await w.get('[data-testid="tb-more"]').trigger('click');
    await new Promise((r) => setTimeout(r, 50));
    (document.body.querySelector('[data-testid="tb-discard"]') as HTMLElement).click();
    await flushPromises();
    expect(api.discardApprovalFlowDraft).not.toHaveBeenCalled();
    (document.body.querySelector('[data-testid="discard-confirm"]') as HTMLElement).click();
    await flushPromises();
    expect(api.discardApprovalFlowDraft).toHaveBeenCalledWith('po', 'r1', undefined);
    w.unmount();
  });

  it('the leave dialog can save the draft and leave', async () => {
    api.saveApprovalFlowDraft.mockResolvedValue(flow({ draft: { definition: def() }, draftRev: 'r2' }) as never);
    const w = await mountAt(url());
    await w.get('[data-testid="move-a"]').trigger('click');
    void router.push('/system/dynamic-modules/doc');
    await flushPromises();
    (document.body.querySelector('[data-testid="de-leave-save"]') as HTMLElement).click();
    await flushPromises();
    expect(api.saveApprovalFlowDraft).toHaveBeenCalledTimes(1);
    expect(router.currentRoute.value.name).toBe('editor');
    w.unmount();
  });

  it('the leave dialog: a 409 while saving closes it and leaves only the conflict dialog', async () => {
    api.saveApprovalFlowDraft.mockRejectedValue({ status: 409, code: 'DraftConflict', params: { draftRev: 'r9', draftUpdatedByName: 'Amy' } });
    const w = await mountAt(url());
    await w.get('[data-testid="move-a"]').trigger('click');
    void router.push('/system/dynamic-modules/doc');
    await flushPromises();
    (document.body.querySelector('[data-testid="de-leave-save"]') as HTMLElement).click();
    await flushPromises();
    expect(document.body.querySelector('[data-testid="conflict-dialog"]')).not.toBeNull();
    expect(document.body.querySelector('[data-testid="de-leave-save"]')).toBeNull();
    expect(router.currentRoute.value.name).toBe('flow-designer');
    w.unmount();
  });

  it('switching to another flow in the same route record asks about unsaved changes too', async () => {
    const w = await mountAt(url());
    await w.get('[data-testid="move-a"]').trigger('click');
    void router.push(url('other'));
    await flushPromises();
    expect(router.currentRoute.value.params.flowKey).toBe('po');
    expect(document.body.querySelector('[data-testid="de-leave-cancel"]')).not.toBeNull();
    (document.body.querySelector('[data-testid="de-leave-cancel"]') as HTMLElement).click();
    await flushPromises();
    expect(router.currentRoute.value.params.flowKey).toBe('po');
    w.unmount();
  });

  it('saving a new flow replaces the url with the flow key', async () => {
    api.createApprovalFlowDraft.mockResolvedValue(flow({ key: 'new-flow', version: null, versionId: null, draft: { definition: def() }, draftRev: 'r0' }) as never);
    const w = await mountAt('/system/dynamic-modules/doc/approval-flows/_new?target=12');
    const fields = w.findComponent({ name: 'FlowBasicFields' });
    fields.vm.$emit('patch', { key: 'new-flow', name: { 'zh-TW': '新流程' } });
    await flushPromises();
    await w.get('[data-testid="tb-save"]').trigger('click');
    await flushPromises();
    expect(api.createApprovalFlowDraft).toHaveBeenCalledTimes(1);
    expect(router.currentRoute.value.name).toBe('flow-designer');
    expect(router.currentRoute.value.params.flowKey).toBe('new-flow');
    w.unmount();
  });

  it('the node list opens from the toolbar (also read-only), and picking an item selects the node, pans to it and opens its panel', async () => {
    const w = await mountAt(url(), { edit: false });
    expect(w.find('[data-testid="de-nodelist"]').exists()).toBe(false);
    await w.get('[data-testid="tb-nodelist"]').trigger('click');
    expect(w.find('[data-testid="de-nodelist"]').exists()).toBe(true);
    await w.get('[data-testid="de-nodelist-a"]').trigger('click');
    await flushPromises();
    expect(canvasCalls.focusNode).toHaveBeenCalledWith('a', 0);
    expect(w.get('[data-testid="de-panel-title"]').text()).toBe('財務');
    w.unmount();
  });

  describe('trial overlay (fg3d, §10.6)', () => {
    const result = {
      outcome: 'flow', flowName: { 'zh-TW': '採購流程' }, flowKey: 'po', picks: [],
      stages: [{ code: 'a', name: { 'zh-TW': '財務' }, status: 'enter', approvers: [{ userId: 'u1', displayName: '王小明' }], usesFallback: false }],
      path: { nodeIds: ['s', 'a', 'e'], edgeIds: ['e1', 'e2'] },
    };
    const hidden = (w: Awaited<ReturnType<typeof mountAt>>, id: string) => (w.get(`[data-testid="${id}"]`).attributes('style') ?? '').includes('display: none');
    async function tryIt(w: Awaited<ReturnType<typeof mountAt>>) {
      w.findAllComponents(quasar.QSelect).find((c) => c.props('label') === '發起人')!.vm.$emit('update:modelValue', 'u1');
      await flushPromises();
      (document.body.querySelector('[data-testid="trial-run"]') as HTMLElement).click();
      await flushPromises();
    }
    const states = (w: Awaited<ReturnType<typeof mountAt>>) => JSON.parse(w.get('[data-testid="trial-states"]').attributes('data-nodes')!) as Record<string, string | null>;

    beforeEach(() => { api.previewApprovalDraft.mockResolvedValue(result as never); });

    it('the toolbar opens the trial in place of the property panel, the result is overlaid on the canvas, ending it clears the overlay', async () => {
      const w = await mountAt(url());
      expect(w.find('[data-testid="de-trial-aside"]').exists()).toBe(false);
      await w.get('[data-testid="tb-trial"]').trigger('click');
      expect(hidden(w, 'de-dock')).toBe(true);
      expect(hidden(w, 'de-trial-aside')).toBe(false);
      expect(states(w)).toEqual({ s: null, a: null, e: null });
      await tryIt(w);
      expect(states(w)).toEqual({ s: 'path', a: 'path', e: 'path' });
      expect(w.get('[data-testid="trial-states"]').attributes('data-edges')).toContain('de-edge-trial-path');
      // the body of the trial is posted from the page's working copy
      expect(api.previewApprovalDraft.mock.calls[0][1]).toMatchObject({ initiatorUserId: 'u1', draft: { key: 'po', toOptionId: 12 } });
      await w.get('[data-testid="de-trial-close"]').trigger('click');
      expect(states(w)).toEqual({ s: null, a: null, e: null });
      expect(hidden(w, 'de-dock')).toBe(false);
      expect(w.get('[data-testid="tb-trial"]').attributes('aria-pressed')).toBe('false');
      w.unmount();
    });

    it('toggling the toolbar button again ends the trial; clicking a node during the trial selects it but opens no property panel', async () => {
      const w = await mountAt(url(), { width: 820 });
      await w.get('[data-testid="tb-trial"]').trigger('click');
      await tryIt(w);
      await w.get('[data-testid="n-a"]').trigger('click');
      await flushPromises();
      expect(w.find('[data-testid="de-drawer"]').exists()).toBe(false);
      expect(states(w).a).toBe('path');
      await w.get('[data-testid="tb-trial"]').trigger('click');
      expect(states(w).a).toBeNull();
      w.unmount();
    });

    it('read-only designer can run a trial and see the overlay', async () => {
      const w = await mountAt(url(), { edit: false });
      await w.get('[data-testid="tb-trial"]').trigger('click');
      await tryIt(w);
      expect(api.previewApprovalDraft).toHaveBeenCalledTimes(1);
      expect(states(w).a).toBe('path');
      w.unmount();
    });

    it('phone: the sheet covers the canvas with the list view; "view on the graph" folds it away behind a bar that goes back or ends the trial', async () => {
      const w = await mountAt(url(), { width: 390 });
      await w.get('[data-testid="tb-trial"]').trigger('click');
      expect(hidden(w, 'de-trial-aside')).toBe(false);
      await tryIt(w);
      expect(document.body.querySelector('[data-testid="preview-stages"]')).not.toBeNull();
      (document.body.querySelector('[data-testid="trial-show-on-canvas"]') as HTMLElement).click();
      await flushPromises();
      expect(hidden(w, 'de-trial-aside')).toBe(true);
      expect(states(w).a).toBe('path');
      expect(w.find('[data-testid="de-trial-bar"]').exists()).toBe(true);
      await w.get('[data-testid="de-trial-back"]').trigger('click');
      expect(hidden(w, 'de-trial-aside')).toBe(false);
      expect(w.find('[data-testid="de-trial-bar"]').exists()).toBe(false);
      // the initiator and the result survived being folded away
      expect(document.body.querySelector('[data-testid="trial-result"]')).not.toBeNull();
      (document.body.querySelector('[data-testid="trial-show-on-canvas"]') as HTMLElement).click();
      await flushPromises();
      await w.get('[data-testid="de-trial-end"]').trigger('click');
      expect(states(w).a).toBeNull();
      expect(w.find('[data-testid="de-trial-bar"]').exists()).toBe(false);
      w.unmount();
    });
  });

  describe('新流程的初始節點名稱涵蓋每個已安裝語系（i4b 判斷 16）', () => {
    // 單例 i18n 在測試裡已預載內建四語；用沒有預載的 ja、ko 測「從 API 取」
    const info = (code: string) => ({ code, nativeName: code, quasarLang: code, fallbackCode: 'zh-TW', uiHash: code.toUpperCase() });
    const text = (code: string) => ({ hash: code.toUpperCase(), messages: { 'approval.designer.graph.newApproval': `承認-${code} {n}` } });
    const newUrl = '/system/dynamic-modules/doc/approval-flows/_new?target=12';
    beforeEach(() => { resetUiMessagesForTests(); });
    afterEach(() => { setLocaleInfos(BUILTIN_LOCALES); vi.useRealTimers(); });

    it('文字回來前沒有初始節點；回來後初始簽核節點有 ja 名稱，ensureLocaleMessages 只呼叫一次', async () => {
      setLocaleInfos([...BUILTIN_LOCALES, info('ja')]);
      let release!: () => void;
      api.getUiMessages.mockImplementation((code) => new Promise((r) => { release = () => r(text(code)); }));
      const ensure = vi.spyOn(uiMessages, 'ensureLocaleMessages');
      const w = await mountAt(newUrl, { locale: 'ja' });
      expect(w.findAll('[data-testid^="n-"]')).toHaveLength(0);
      release();
      await flushPromises();
      expect(w.get('[data-testid="n-approval-1"]').text()).toBe('承認-ja 1');
      expect(ensure).toHaveBeenCalledTimes(1);
      ensure.mockRestore();
      w.unmount();
    });

    it('某語系永不回：預算用完後照常載入，初始節點沒有那個語系', async () => {
      vi.useFakeTimers({ shouldAdvanceTime: true });
      setLocaleInfos([...BUILTIN_LOCALES, info('ko')]);
      api.getUiMessages.mockImplementation(() => new Promise(() => {}));
      const w = await mountAt(newUrl, { locale: 'ko' });
      expect(w.findAll('[data-testid^="n-"]')).toHaveLength(0);
      await vi.advanceTimersByTimeAsync(3000);
      await flushPromises();
      // ko 沒有自己的名稱：畫布依退回鏈顯示繁中
      expect(w.get('[data-testid="n-approval-1"]').text()).toBe('簽核 1');
      w.unmount();
    });
  });
});
