import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter } from 'vue-router';
import type { ApprovalFlow } from 'src/domain/dynamic/approval-flow-types';
import type { DesignerField, ModuleDetail, Workflow } from 'src/domain/dynamic/types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useDesignerCodesStore } from 'src/stores/use-designer-codes-store';
import { dynamicApi } from 'src/services/api/dynamic-api';
import ApprovalFlowsTab from './ApprovalFlowsTab.vue';

vi.mock('src/services/api/dynamic-api', () => ({
  dynamicApi: { getUsers: vi.fn(), getGroups: vi.fn(), getEffectivePolicies: vi.fn(), getModulePolicies: vi.fn(), getWorkflow: vi.fn(), getApprovalFlows: vi.fn(), getMe: vi.fn(), updateApprovalFlow: vi.fn(), deleteApprovalFlow: vi.fn(), reorderApprovalFlows: vi.fn() },
}));
const api = vi.mocked(dynamicApi);

const num: DesignerField = {
  id: 7, key: 'f_7', type: 'decimal', label: { 'zh-TW': '總額' }, blockId: 1, sequence: 2, status: 'Active',
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false }, options: [],
};
const status: DesignerField = {
  id: 5, key: 'f_5', type: 'enum', label: { 'zh-TW': '狀態' }, blockId: 1, sequence: 1, status: 'Active',
  config: { required: false, readOnly: false, showInList: false, isFilterable: false, isSortable: false },
  options: [11, 12, 13].map((n) => ({ id: n, value: `opt_${n}`, label: { 'zh-TW': `狀態${n}` }, sequence: n, active: true })),
};
const mod = (extra: Partial<ModuleDetail> = {}): ModuleDetail => ({
  id: 1, key: 'doc', programCode: 'P', name: { 'zh-TW': '單據' }, status: 'Active', version: 1,
  blocks: [{ id: 1, label: { 'zh-TW': 'b' }, sequence: 1, collapsed: false, columns: 2, fields: [status, num] }], ...extra,
});
const wf: Workflow = {
  statusFieldId: 5, initialOptionId: 11,
  states: [{ optionId: 11, readOnly: false }, { optionId: 12, readOnly: false }, { optionId: 13, readOnly: true }],
  transitions: [{ from: 11, to: 12, groupIds: [], approval: { required: true, noMatch: 'block' } }, { from: 12, to: 13, groupIds: [] }],
};
const flow = (key: string, toOptionId: number, priority: number, extra: Partial<ApprovalFlow> = {}): ApprovalFlow => ({
  key, name: { 'zh-TW': `流程${key}` }, toOptionId, priority, active: true, moduleKey: 'doc', version: 2, used: false, pendingCount: 0,
  definition: { shape: 'sequence', when: { field: 7, op: 'gte', value: 100 } as never, stages: [{ code: 's1', name: { 'zh-TW': 'a' }, approvers: { source: 'manager', level: 1 }, mode: 'any', editableFields: [], onEmpty: 'fallback' }] },
  ...extra,
});

/** A flow that was never published, as the backend sends it: null is not written, so there is no `version`, `definition` or `versionId` key at all. */
const draftOnly = (key: string, toOptionId: number, priority: number, extra: Partial<ApprovalFlow> = {}): ApprovalFlow => {
  const f = flow(key, toOptionId, priority, extra);
  delete f.version;
  delete f.definition;
  return f;
};

async function mountTab(flows: ApprovalFlow[], opts: { workflow?: Workflow | null; edit?: boolean; focusTarget?: number | null; createOnEmpty?: boolean; focusFlow?: string | null; m?: ModuleDetail } = {}) {
  api.getWorkflow.mockImplementation(async () => {
    if (opts.workflow === null) throw { status: 404 };
    return (opts.workflow ?? wf) as never;
  });
  api.getApprovalFlows.mockResolvedValue(flows);
  api.getUsers.mockResolvedValue([]);
  api.getGroups.mockResolvedValue([]);
  api.getEffectivePolicies.mockResolvedValue({ values: {} } as never);
  api.getModulePolicies.mockResolvedValue([]);
  api.getMe.mockResolvedValue({ designer: { read: true, add: true, edit: opts.edit ?? true, delete: true } } as never);
  api.updateApprovalFlow.mockResolvedValue({} as never);
  api.reorderApprovalFlows.mockResolvedValue([] as never);
  api.deleteApprovalFlow.mockResolvedValue(undefined as never);
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  router = createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }, { path: '/d/:moduleKey/_new', name: 'flow-designer-new', component: { template: '<i/>' } }, { path: '/d/:moduleKey/:flowKey', name: 'flow-designer', component: { template: '<i/>' } }] });
  await router.push('/');
  const w = mount(ApprovalFlowsTab, {
    attachTo: document.body,
    props: { module: opts.m ?? mod(), focusTarget: opts.focusTarget, createOnEmpty: opts.createOnEmpty, focusFlow: opts.focusFlow },
    global: { plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], createPinia(), i18n, router,
      [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
  });
  notify = vi.fn();
  (w.vm as unknown as { $q: { notify: unknown } }).$q.notify = notify;
  await flushPromises();
  return w;
}
// Notify does not render under jsdom, so $q.notify is replaced by a spy after mount.
let notify: ReturnType<typeof vi.fn>;
let router: ReturnType<typeof createRouter>;
const notified = (text: string) => expect(notify.mock.calls.map((c) => (c[0] as { message: string }).message).join('|')).toContain(text);
const body = (id: string) => document.body.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;

describe('ApprovalFlowsTab', () => {
  it('shows three card skeletons while loading, gone once the flows arrive', async () => {
    api.getApprovalFlows.mockReturnValue(new Promise(() => {}));
    api.getWorkflow.mockResolvedValue(wf as never);
    api.getMe.mockResolvedValue({ designer: { read: true, add: true, edit: true, delete: true } } as never);
    const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
    const loading = mount(ApprovalFlowsTab, {
      props: { module: mod() },
      global: { plugins: [[quasar.Quasar, { components: quasar }], createPinia(), i18n, createRouter({ history: createMemoryHistory(), routes: [{ path: '/', component: { template: '<i/>' } }] }),
        [VueQueryPlugin, { queryClient: new QueryClient({ defaultOptions: { queries: { retry: false } } }) }]] },
    });
    await flushPromises();
    const sk = loading.get('[data-testid="loading-skeleton"]');
    expect(sk.attributes('aria-busy')).toBe('true');
    expect(sk.attributes('aria-label')).toBe(zhTW.designer.loading);
    expect(sk.findAll('.q-skeleton')).toHaveLength(3);
    loading.unmount();
    const done = await mountTab([flow('a', 12, 1)]);
    expect(done.find('[data-testid="loading-skeleton"]').exists()).toBe(false);
  });

  beforeEach(() => {
    vi.clearAllMocks();
    document.body.innerHTML = '';
    vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
    quasar.Screen.setDebounce(0);
  });
  // A test that fails between setting a mobile width and restoring it must not leave every later test on the mobile layout.
  afterEach(() => {
    window.innerWidth = 1024;
    window.dispatchEvent(new Event('resize'));
  });

  it('groups flows by target state with entry transitions in the header', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 13, 1)]);
    expect(w.find('[data-testid="flow-group-12"]').text()).toContain('狀態12');
    expect(w.find('[data-testid="flow-entries-12"]').text()).toContain('狀態11 → 狀態12');
    expect(w.findAll('[data-testid^="flow-group-"]').map((g) => g.attributes('data-testid'))).toEqual(['flow-group-12', 'flow-group-13']);
    w.unmount();
  });

  it('card shows name, condition summary, stage count, version and pending count', async () => {
    const w = await mountTab([flow('a', 12, 1, { pendingCount: 3 })]);
    const card = w.find('[data-testid="flow-card-a"]').text();
    expect(card).toContain('流程a');
    expect(card).toContain('總額');
    expect(card).toContain('1 關');
    expect(card).toContain('第 2 版');
    expect(card).toContain('進行中 3 張');
    w.unmount();
  });

  it('flows tab renders a draft-only flow without a definition', async () => {
    const w = await mountTab([flow('a', 12, 1), draftOnly('d', 12, 2, { draft: { definition: { shape: 'graph', stages: [], nodes: [], edges: [] } } })]);
    const card = w.find('[data-testid="flow-card-d"]').text();
    expect(card).toContain('流程d');
    expect(card).not.toContain('關');
    expect(card).not.toContain('第');
    expect(card).not.toContain('undefined');
    w.unmount();
  });

  it('toggling a draft-only flow is not sent', async () => {
    const w = await mountTab([draftOnly('d', 12, 1, { active: false })]);
    await w.find('[data-testid="flow-active-d"]').trigger('click');
    await flushPromises();
    expect(api.updateApprovalFlow).not.toHaveBeenCalled();
    w.unmount();
  });

  const graphDef: ApprovalFlow['definition'] = {
    shape: 'graph', stages: [],
    nodes: [{ id: 'start', kind: 'start' }, { id: 'a', kind: 'approval' }, { id: 'b', kind: 'approval' }, { id: 'end', kind: 'end' }], edges: [],
  };

  it('graph and sequence flow cards both open the designer route', async () => {
    const w = await mountTab([flow('g', 12, 1, { definition: graphDef }), flow('s', 12, 2)], { edit: true });
    await w.find('[data-testid="flow-edit-g"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/g');
    await router.push('/');
    await w.find('[data-testid="flow-card-s"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/s');
    w.unmount();
  });

  it('a draft-only flow card opens the designer route', async () => {
    const w = await mountTab([draftOnly('d', 12, 1, { draft: { definition: { shape: 'graph', stages: [], nodes: [], edges: [] } } })]);
    await w.find('[data-testid="flow-card-d"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/d');
    w.unmount();
  });

  it('read-only user can open any flow card (labelled view), sequence included', async () => {
    const w = await mountTab([flow('g', 12, 1, { definition: graphDef }), flow('s', 12, 2)], { edit: false });
    const g = w.find('[data-testid="flow-card-g"]');
    expect(g.attributes('aria-label')).toBe('檢視 流程g');
    expect(g.attributes('tabindex')).toBe('0');
    await g.trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/g');
    await router.push('/');
    await w.find('[data-testid="flow-card-s"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/s');
    w.unmount();
  });

  it('target without approval entries shows the no-entry warning', async () => {
    const w = await mountTab([flow('b', 13, 1)]);
    expect(w.find('[data-testid="flow-no-entry-13"]').text()).toBe('這個狀態還沒有需簽核的入口，流程不會被用到');
    w.unmount();
  });

  it('move down sends the reordered keys for that target and notifies future-only', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2), flow('c', 13, 1)]);
    await w.find('[data-testid="flow-down-a"]').trigger('click');
    await flushPromises();
    expect(api.reorderApprovalFlows).toHaveBeenCalledWith('doc', 12, ['b', 'a']);
    notified('已調整優先序，只影響之後送出的單');
    w.unmount();
  });

  it('a group with a single flow has both move buttons disabled', async () => {
    const w = await mountTab([flow('a', 12, 1)]);
    expect(w.find('[data-testid="flow-up-a"]').attributes('disabled')).toBeDefined();
    expect(w.find('[data-testid="flow-down-a"]').attributes('disabled')).toBeDefined();
    w.unmount();
  });

  it('deactivate asks for confirmation with the pending count, then saves active false with the same definition', async () => {
    const f = flow('a', 12, 1, { pendingCount: 4, used: true });
    const w = await mountTab([f]);
    await w.find('[data-testid="flow-active-a"]').trigger('click');
    await flushPromises();
    expect(api.updateApprovalFlow).not.toHaveBeenCalled();
    expect(body('flow-off-confirm-text')!.textContent).toContain('進行中的 4 張');
    body('flow-off-confirm')!.click();
    await flushPromises();
    expect(api.updateApprovalFlow).toHaveBeenCalledWith('a', { key: 'a', name: f.name, toOptionId: 12, priority: 1, active: false, definition: f.definition });
    w.unmount();
  });

  it('activate saves immediately, without a confirmation', async () => {
    const w = await mountTab([flow('a', 12, 1, { active: false })]);
    expect(w.find('[data-testid="flow-card-a"]').classes()).toContain('flow-card--off');
    await w.find('[data-testid="flow-active-a"]').trigger('click');
    await flushPromises();
    expect(body('flow-off-confirm')).toBeNull();
    expect(api.updateApprovalFlow).toHaveBeenCalledWith('a', expect.objectContaining({ active: true }));
    notified('已啟用，只影響之後送出的單');
    w.unmount();
  });

  it('used flow has no delete action; unused flow delete confirms and calls delete', async () => {
    const w = await mountTab([flow('a', 12, 1, { used: true }), flow('b', 12, 2)]);
    expect(w.find('[data-testid="flow-delete-a"]').exists()).toBe(false);
    expect(w.find('[data-testid="flow-used-a"]').exists()).toBe(true);
    await w.find('[data-testid="flow-delete-b"]').trigger('click');
    expect(api.deleteApprovalFlow).not.toHaveBeenCalled();
    body('flow-delete-confirm')!.click();
    await flushPromises();
    expect(api.deleteApprovalFlow).toHaveBeenCalledWith('b');
    w.unmount();
  });

  it('backend 400 on deactivate shows the message', async () => {
    const w = await mountTab([flow('a', 12, 1)]);
    api.updateApprovalFlow.mockRejectedValue({ status: 400, errors: { active: ['直接轉移的入口至少要有一個啟用中的流程'] } });
    await w.find('[data-testid="flow-active-a"]').trigger('click');
    await flushPromises();
    body('flow-off-confirm')!.click();
    await flushPromises();
    notified('直接轉移的入口至少要有一個啟用中的流程');
    w.unmount();
  });

  it('desktop cards are draggable and a drop reorders; mobile cards are not draggable', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    const a = w.find('[data-testid="flow-card-a"]');
    expect(a.attributes('draggable')).toBe('true');
    await a.trigger('dragstart');
    await w.find('[data-testid="flow-card-b"]').trigger('drop');
    await flushPromises();
    expect(api.reorderApprovalFlows).toHaveBeenCalledWith('doc', 12, ['b', 'a']);
    w.unmount();

    window.innerWidth = 390;
    window.dispatchEvent(new Event('resize'));
    const m = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    await flushPromises();
    expect(m.find('[data-testid="flow-card-a"]').attributes('draggable')).toBe('false');
    expect(m.find('[data-testid="flow-menu-a"]').exists()).toBe(true);
    expect(m.find('[data-testid="flow-up-a"]').exists()).toBe(false);
    m.unmount();
    window.innerWidth = 1024;
    window.dispatchEvent(new Event('resize'));
  });

  it('a second move while a reorder is pending sends nothing (desktop buttons, drop and mobile menu)', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2), flow('c', 12, 3)]);
    api.reorderApprovalFlows.mockReturnValue(new Promise(() => {}));
    await w.find('[data-testid="flow-down-a"]').trigger('click');
    await flushPromises();
    expect(w.find('[data-testid="flow-down-b"]').attributes('disabled')).toBeDefined();
    await w.find('[data-testid="flow-down-a"]').trigger('click');
    await w.find('[data-testid="flow-card-a"]').trigger('dragstart');
    await w.find('[data-testid="flow-card-c"]').trigger('drop');
    expect(api.reorderApprovalFlows).toHaveBeenCalledTimes(1);
    w.unmount();

    window.innerWidth = 390;
    window.dispatchEvent(new Event('resize'));
    const m = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    api.reorderApprovalFlows.mockClear();
    api.reorderApprovalFlows.mockReturnValue(new Promise(() => {}));
    // The QMenu mounts and unmounts through transitions, so each step waits for the menu state instead of assuming it is settled.
    await m.find('[data-testid="flow-menu-a"]').trigger('click');
    await vi.waitFor(() => expect(body('flow-down-a')).not.toBeNull());
    (body('flow-down-a') as HTMLElement).click();
    await flushPromises();
    await vi.waitFor(() => expect(body('flow-down-a')).toBeNull());
    await m.find('[data-testid="flow-menu-a"]').trigger('click');
    await vi.waitFor(() => expect(body('flow-down-a')).not.toBeNull());
    expect(body('flow-down-a')!.getAttribute('aria-disabled')).toBe('true');
    (body('flow-down-a') as HTMLElement).click();
    expect(api.reorderApprovalFlows).toHaveBeenCalledTimes(1);
    m.unmount();
    window.innerWidth = 1024;
    window.dispatchEvent(new Event('resize'));
  });

  it('a drop from another target group is ignored', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 13, 1)]);
    await w.find('[data-testid="flow-card-a"]').trigger('dragstart');
    await w.find('[data-testid="flow-card-b"]').trigger('drop');
    expect(api.reorderApprovalFlows).not.toHaveBeenCalled();
    w.unmount();
  });

  it('a reorder 400 shows the backend message', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    api.reorderApprovalFlows.mockRejectedValue({ status: 400, errors: { keys: ['必須剛好列出這個目標狀態上的全部流程'] } });
    await w.find('[data-testid="flow-down-a"]').trigger('click');
    await flushPromises();
    notified('必須剛好列出這個目標狀態上的全部流程');
    w.unmount();
  });

  it('buttons carry the flow name in their aria-label', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    expect(w.find('[data-testid="flow-down-a"]').attributes('aria-label')).toContain('流程a');
    expect(w.find('[data-testid="flow-delete-b"]').attributes('aria-label')).toContain('流程b');
    w.unmount();
  });

  it('deactivate confirm reads without the pending sentence when none are running', async () => {
    const w = await mountTab([flow('a', 12, 1)]);
    await w.find('[data-testid="flow-active-a"]').trigger('click');
    await flushPromises();
    expect(body('flow-off-confirm-text')!.textContent).toBe('停用後，之後送出的單不再比對這個流程。');
    w.unmount();
  });

  it('read-only designer sees no toggles or actions', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)], { edit: false });
    expect(w.find('[data-testid="flow-card-a"]').exists()).toBe(true);
    expect(w.find('[data-testid="flow-active-a"]').exists()).toBe(false);
    expect(w.find('[data-testid="flow-down-a"]').exists()).toBe(false);
    expect(w.find('[data-testid="flow-delete-b"]').exists()).toBe(false);
    w.unmount();
  });

  it('module without workflow shows the create-workflow hint', async () => {
    const w = await mountTab([], { workflow: null });
    expect(w.find('[data-testid="flows-no-workflow"]').text()).toContain('先到「狀態流程」分頁建立');
    w.unmount();
  });

  it('focusTarget on a state with no saved entry and no flow still shows and highlights its group', async () => {
    const w = await mountTab([flow('a', 12, 1)], { focusTarget: 13 });
    const g = w.find('[data-testid="flow-group-13"]');
    expect(g.exists()).toBe(true);
    expect(g.classes()).toContain('flow-group--focus');
    expect(g.text()).toContain('這個狀態還沒有流程');
    expect(w.find('[data-testid="flow-draft-13"]').exists()).toBe(true);
    w.unmount();
  });

  it('focusTarget highlights that group', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 13, 1)], { focusTarget: 13 });
    expect(w.find('[data-testid="flow-group-13"]').classes()).toContain('flow-group--focus');
    expect(w.find('[data-testid="flow-group-12"]').classes()).not.toContain('flow-group--focus');
    w.unmount();
  });
  it('整頁只有頁首一個「新增流程」；沒有流程的組只寫還沒有流程（ux1 #140）', async () => {
    const w = await mountTab([flow('a', 12, 1)], { focusTarget: 13 });
    const adds = w.findAll('button').filter((b) => b.text().includes(zhTW.approval.designer.list.add));
    expect(adds.map((b) => b.attributes('data-testid'))).toEqual(['flow-add']);
    expect(w.find('[data-testid="flow-group-13"]').text()).toContain(zhTW.approval.designer.list.noFlows);
    expect(w.find('[data-testid="flow-add-12"]').exists()).toBe(false);
    expect(w.find('[data-testid="flow-add-13"]').exists()).toBe(false);
    w.unmount();
  });

  it('停用的流程只用關著的開關與淡化卡片表達，沒有「停用中」章；開關標「啟用」（ux1 #140）', async () => {
    const w = await mountTab([flow('a', 12, 1, { active: false })]);
    const card = w.get('[data-testid="flow-card-a"]');
    expect(card.classes()).toContain('flow-card--off');
    expect(card.find('[data-testid="flow-inactive-a"]').exists()).toBe(false);
    expect(card.text()).not.toContain('停用中');
    const toggle = card.get('[data-testid="flow-active-a"]');
    expect(toggle.text()).toBe(zhTW.approval.designer.list.active);
    expect(toggle.attributes('aria-checked')).toBe('false');
    w.unmount();
  });

  it('使用中的流程鎖頭旁寫「使用中，不能刪除」（ux1 #140）', async () => {
    const w = await mountTab([flow('a', 12, 1, { used: true }), flow('b', 12, 2)]);
    const label = w.get('[data-testid="flow-used-label-a"]');
    expect(label.text()).toBe('使用中，不能刪除');
    expect(label.classes()).toEqual(expect.arrayContaining(['text-caption', 'text-muted']));
    expect(w.find('[data-testid="flow-used-label-b"]').exists()).toBe(false);
    w.unmount();
  });

  it('列內圖示按鈕滑過顯示文字提示（ux1 #140）', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    for (const id of ['flow-edit-a', 'flow-down-a', 'flow-up-b', 'flow-delete-a']) {
      const button = w.findAllComponents(quasar.QBtn).find((b) => b.attributes('data-testid') === id)!;
      const tooltip = button.findComponent(quasar.QTooltip);
      expect(tooltip.exists(), id).toBe(true);
      (tooltip.vm as unknown as { show(): void }).show();
      await vi.waitFor(() => expect(document.body.querySelector('.q-tooltip')?.textContent).toBe(button.attributes('aria-label')));
      (tooltip.vm as unknown as { hide(): void }).hide();
      await vi.waitFor(() => expect(document.body.querySelector('.q-tooltip')).toBeNull());
    }
    w.unmount();
  });

  it('卡片上的流程代碼只在打開「顯示代碼」時列出（ux1 #140）', async () => {
    const w = await mountTab([flow('code-a', 12, 1, { name: { 'zh-TW': '大額採購' } })]);
    const card = () => w.get('[data-testid="flow-card-code-a"]').text();
    expect(card()).not.toContain('code-a');
    useDesignerCodesStore().show = true;
    await flushPromises();
    expect(card()).toContain('code-a');
    expect(w.get('[data-testid="flow-card-code-a"]').findAll('.code').map((e) => e.text())).toEqual(['code-a']);
    w.unmount();
  });

  it('the top add button opens the new-flow designer page without a target', async () => {
    const w = await mountTab([flow('a', 12, 1)]);
    await w.find('[data-testid="flow-add"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/_new');
    w.unmount();
  });

  it('card click and Enter or Space open the designer; toggle and buttons inside do not', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)]);
    const card = w.find('[data-testid="flow-card-a"]');
    expect(card.attributes('tabindex')).toBe('0');
    await card.trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/a');
    await router.push('/');
    await w.find('[data-testid="flow-card-b"]').trigger('keydown', { key: 'Enter' });
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/b');
    await router.push('/');
    await w.find('[data-testid="flow-card-a"]').trigger('keydown', { key: ' ' });
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/a');
    await router.push('/');
    await w.find('[data-testid="flow-down-a"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/');
    w.unmount();
  });

  it('the edit button opens the designer with that flow', async () => {
    const w = await mountTab([flow('a', 12, 1)]);
    await w.find('[data-testid="flow-edit-a"]').trigger('click');
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/a');
    w.unmount();
  });

  it('focusTarget from the workflow tab goes to the new-flow designer page with the target when it has no flow yet', async () => {
    const w = await mountTab([flow('a', 13, 1)], { focusTarget: 12, createOnEmpty: true });
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/d/doc/_new?target=12');
    w.unmount();
  });

  it('focusTarget alone (from the address, e.g. back after deleting the target\'s only flow) highlights but never opens the new-flow page', async () => {
    const w = await mountTab([flow('a', 13, 1)], { focusTarget: 12 });
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/');
    expect(w.find('[data-testid="flow-group-12"]').classes()).toContain('flow-group--focus');
    w.unmount();
  });

  it('focusFlow puts the keyboard focus back on that flow card', async () => {
    const w = await mountTab([flow('a', 12, 1), flow('b', 12, 2)], { focusFlow: 'b' });
    await flushPromises();
    expect(document.activeElement).toBe(w.get('[data-testid="flow-card-b"]').element);
    w.unmount();
  });

  it('focusFlow that is gone (deleted) or never saved falls back to the add-flow button', async () => {
    const w = await mountTab([flow('a', 12, 1)], { focusFlow: 'gone' });
    await flushPromises();
    expect(document.activeElement).toBe(w.get('[data-testid="flow-add"]').element);
    w.unmount();
  });

  it('focusTarget on a target that already has flows only highlights it', async () => {
    const w = await mountTab([flow('a', 12, 1)], { focusTarget: 12 });
    await flushPromises();
    expect(router.currentRoute.value.fullPath).toBe('/');
    w.unmount();
  });

  it('a read-only designer gets no add button and cannot create by focusTarget', async () => {
    const w = await mountTab([flow('a', 12, 1)], { edit: false, focusTarget: 13, createOnEmpty: true });
    expect(w.find('[data-testid="flow-add"]').exists()).toBe(false);
    expect(w.find('[data-testid="flow-add-12"]').exists()).toBe(false);
    expect(w.find('[data-testid="flow-edit-a"]').exists()).toBe(false);
    expect(router.currentRoute.value.fullPath).toBe('/');
    w.unmount();
  });

  describe('badges (U61, §10.8)', () => {
    const forkDef: ApprovalFlow['definition'] = {
      shape: 'graph', stages: [],
      nodes: [{ id: 'start', kind: 'start' }, { id: 'f', kind: 'fork' }, { id: 'a', kind: 'approval' }, { id: 'b', kind: 'approval' }, { id: 'j', kind: 'join' }, { id: 'end', kind: 'end' }], edges: [],
    };
    const condDef: ApprovalFlow['definition'] = {
      shape: 'graph', stages: [], nodes: [{ id: 'start', kind: 'start' }, { id: 'c', kind: 'condition' }, { id: 'a', kind: 'approval' }, { id: 'end', kind: 'end' }], edges: [],
    };
    const emptyDraft = { definition: { shape: 'graph' as const, stages: [], nodes: [], edges: [] } };

    it('a straight graph shows "n 個簽核節點" and no branch badge', async () => {
      const w = await mountTab([flow('g', 12, 1, { definition: graphDef })]);
      expect(w.find('[data-testid="flow-stages-g"]').text()).toBe('2 個簽核節點');
      expect(w.find('[data-testid="flow-branches-g"]').exists()).toBe(false);
      w.unmount();
    });

    it('a graph with a fork or a condition node gets the branch badge', async () => {
      const w = await mountTab([flow('f', 12, 1, { definition: forkDef }), flow('c', 12, 2, { definition: condDef })]);
      expect(w.find('[data-testid="flow-stages-f"]').text()).toBe('2 個簽核節點');
      expect(w.find('[data-testid="flow-branches-f"]').text()).toBe('含分支');
      expect(w.find('[data-testid="flow-branches-c"]').text()).toBe('含分支');
      w.unmount();
    });

    it('a sequence flow keeps "n 關" and has no branch badge', async () => {
      const w = await mountTab([flow('s', 12, 1)]);
      expect(w.find('[data-testid="flow-stages-s"]').text()).toBe('1 關');
      expect(w.find('[data-testid="flow-branches-s"]').exists()).toBe(false);
      w.unmount();
    });

    it('a draft-only flow shows "尚未發布" instead of a version', async () => {
      const w = await mountTab([draftOnly('d', 12, 1, { draft: emptyDraft })]);
      expect(w.find('[data-testid="flow-unpublished-d"]').text()).toBe('尚未發布');
      expect(w.find('[data-testid="flow-has-draft-d"]').exists()).toBe(false);
      expect(w.find('[data-testid="flow-card-d"]').text()).not.toContain('第');
      w.unmount();
    });

    it('a published flow with a draft shows "有未發布的變更" next to its version', async () => {
      const w = await mountTab([flow('a', 12, 1, { draft: emptyDraft }), flow('b', 12, 2)]);
      expect(w.find('[data-testid="flow-has-draft-a"]').text()).toBe('有未發布的變更');
      expect(w.find('[data-testid="flow-card-a"]').text()).toContain('第 2 版');
      expect(w.find('[data-testid="flow-unpublished-a"]').exists()).toBe(false);
      expect(w.find('[data-testid="flow-has-draft-b"]').exists()).toBe(false);
      w.unmount();
    });
  });

  it('the focusable card has an accessible name that says it edits the flow', async () => {
    const w = await mountTab([flow('a', 12, 1)]);
    expect(w.find('[data-testid="flow-card-a"]').attributes('aria-label')).toBe('編輯 流程a');
    w.unmount();
  });
});
