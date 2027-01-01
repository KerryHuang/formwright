import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { computed, defineComponent, h, type Component } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, RouterView, useRoute, type Router, type RouteRecordRaw } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { noSystemPrivileges } from 'src/domain/dynamic/system-privileges';
import { routes } from 'src/router/routes';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';

/** 對話框測試共用的假資料、頁面清單與操作（denied-dialogs、denied-dialogs-rules 兩份測試）。 */
// #634：權限被收回、或換到另一筆之後，先前打開的對話框要收掉，恢復權限或換回來也不能自己再打開；
// 選單、名單、預覽這類次要查詢被拒時，只收掉那一塊與依賴它的送出動作。頁面內容本身的無權限由 forbidden-sticky.vitest.spec.ts 守著。

export const S = '機密';
export const zh = (s: string) => ({ 'zh-TW': s });
export const PRIV = { read: true, add: true, edit: true, delete: true };
export const SP = noSystemPrivileges();
export const ME = { userId: 'amy', displayName: 'amy', isSystemAdmin: true, designer: PRIV, permissionAdmin: true, groups: [] };
export const POLICIES = { 'design.maxRulesPerModule': 9, 'task.maxRulesPerModule': 9, 'task.maxTasksPerRule': 9 };
export const page = (items: unknown[]) => ({ items, totalCount: items.length, currentPage: 1, pagesSize: 20, pageCount: 1 });
export const field = (id: number, type = 'text', label = `欄位${id}`) => ({ id, key: `f_${id}`, type, label: zh(label), options: [], config: { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true } });
export const schemaOf = (key: string, name: string, fields = [field(1)]) => ({
  key, name: zh(name), titleFieldKey: 'f_1', kind: 'standalone', version: 1, permissions: { ...PRIV, printExport: false, pricing: true }, rules: [], details: [],
  blocks: [{ id: 1, label: zh('區塊'), collapsed: false, columns: 2, fields }],
});
export const recordOf = (id: number, moduleKey = 'm', title = `單據${id}`) => ({
  id, moduleKey, title, values: { f_1: title }, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'r', references: {}, hostKey: null,
});
export const moduleOf = (key: string, name: string) => ({
  id: key.charCodeAt(0), key, programCode: 'P', name: zh(name), status: 'Draft', version: 1, kind: 'standalone', section: zh('區'),
  blocks: [{ id: key.charCodeAt(0), label: zh(`${name}區塊`), collapsed: false, columns: 2, fields: [{ ...field(1), status: 'Active' }] }],
});
export const appOf = (key: string, name: string, more: Record<string, unknown> = {}) => ({
  key, name: zh(name), kind: 'app', packageVersion: '1.0.0', formatVersion: 40, source: 'builtIn', status: 'Open', rowVersion: 'r', modules: [], dependents: [],
  unaffiliatedReferrers: [], warnings: [], integrations: [], upgrade: null, requires: { apps: [], masters: [], entities: [] }, ...more,
});
export const packageOf = (id: string, name: string, status: string | null = 'Open') => ({ id, version: '1', name: zh(name), source: 'imported', kind: 'app', requires: { apps: [] }, groups: [], modules: [], status });
export const reportOf = (id: number, name: string) => ({
  id, name: zh(name), ownerName: 'a', isOwner: true, sharedGroupIds: [], mainModuleKey: 'm', canExport: true,
  definition: { version: 1, mainModuleKey: 'm', child: null, columns: [], measures: [], groups: [], filters: [], primaryDateField: null, dateRange: null, sort: [], viz: 'table' },
});
export const graph = { shape: 'graph', stages: [], nodes: [{ id: 's', kind: 'start' }, { id: 'e', kind: 'end' }], edges: [{ id: 'e1', from: 's', to: 'e' }] };
export const flowOf = (key: string, name: string) => ({
  key, name: zh(name), toOptionId: 12, priority: 1, active: true, used: false, pendingCount: 0, moduleKey: 'm', version: null, versionId: null, definition: null, graph, draft: { rev: 'd1', definition: graph },
});
export const userOf = (userId: string, name: string) => ({
  userId, displayName: name, isActive: true, isSystemAdmin: false, isDemoAccount: false, isLocked: false, groupIds: [1], twoFactor: 'on', email: null, emailVerified: false,
  systemPrivileges: SP, effectiveSystemPrivileges: SP, systemPrivilegeSources: [],
});
export const groupOf = (id: number, name: string, memberUserIds: string[] = []) => ({ id, key: `g${id}`, nameI18n: zh(name), memberUserIds, systemPrivileges: SP });
export const DENIED = new HttpFail(403, { message: '沒有權限' });
export const BOOM = new HttpFail(500, { message: 'boom' });

/** 流程設計頁只能經路由延後載入（vue-flow-boundary 守著），所以從正式路由取。 */
const flowDesigner = routes.flatMap((r) => r.children ?? []).find((r) => r.name === 'flow-designer')!.component as () => Promise<{ default: Component }>;

export type Step = string | (() => unknown);
export interface Case {
  name: string;
  load: () => Promise<{ default: Component }>;
  path: string;
  route: string;
  /** 決定這一頁看不看得到的請求。 */
  guard: string;
  data: Record<string, unknown>;
  /** 進頁後要先做的事。 */
  before?: Step[];
  /** 名稱 → 打開那個對話框的步驟。 */
  dialogs: Record<string, Step[]>;
  /** 元件會沿用的另一筆、另一個模組、另一個積木包。 */
  other?: string;
}

export let replies: Record<string, (() => unknown) | undefined> = {};
export let wrapper: ReturnType<typeof mount> | undefined;
export let client: QueryClient;
export let router: Router;
export let calls: Call[];
export let broken: unknown[] = [];
/** 後端真的回了錯誤的請求：`403 /records/5`。 */
export let failures: string[] = [];

/** 通知的容器是 Quasar 安裝時建的，只建一次，不能跟著清掉。 */
export const clearBody = () => [...document.body.children].forEach((e) => { if (!e.id.startsWith('q-notify') && !e.querySelector('.q-notifications')) e.remove(); });
export const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
export const text = () => document.body.textContent ?? '';
export const dialogs = () => [...document.body.querySelectorAll('.q-dialog')].map((e) => e.textContent ?? '');
export const noDialog = (when: string) => vi.waitFor(() => expect(dialogs(), when).toEqual([]));
export const component = (name: string) => wrapper!.findComponent({ name });
export const sent = (method: string, url: string) => calls.filter((c) => c.method === method && c.url === url);
export async function click(step: Step) {
  if (typeof step === 'string') {
    await vi.waitFor(() => expect(find(step), `找不到 ${step}；畫面：${text()}`).not.toBeNull());
    find(step)!.click();
  } else await step();
  await flushPromises();
}
export async function run(steps: Step[]) { for (const s of steps) await click(s); }
export async function settle() {
  await vi.waitFor(() => expect(client.isFetching()).toBe(0));
  await flushPromises();
}
export async function refetch() {
  await client.refetchQueries({ type: 'active' });
  await settle();
}
export function hold(next: () => unknown) {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => { release = resolve; });
  return { reply: () => gate.then(next), release };
}
export async function mountAt(x: Pick<Case, 'load' | 'path' | 'route' | 'data' | 'before'>, routes: RouteRecordRaw[] = []) {
  replies = {};
  client = new QueryClient({ defaultOptions: { queries: { retry: false, retryDelay: 0 } } });
  failures = [];
  calls = mockHttp(async (call) => {
    const own = replies[`${call.method} ${call.url}`] ?? replies[call.url];
    if (own) {
      const result = await own();
      if (result instanceof HttpFail) failures.push(`${result.status} ${call.url}`);
      return result;
    }
    const key = `${call.method} ${call.url}` in x.data ? `${call.method} ${call.url}` : call.url;
    if (key in x.data) { const v = x.data[key]; return typeof v === 'function' ? v(call) : v; }
    return call.url === '/me' ? ME : call.url === '/policies/effective' ? { values: POLICIES } : [];
  });
  router = createRouter({ history: createMemoryHistory(), routes: [
    ...routes, { path: x.route, name: 'page', component: (await x.load()).default }, { path: '/:p(.*)*', component: { render: () => null } },
  ] });
  await router.push(x.path);
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('amy');
  wrapper = mount({ render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(RouterView))) }, {
    attachTo: document.body,
    global: {
      // 元件自己畫到一半丟錯會讓後面的斷言失真，直接記下來讓測試失敗
      config: { errorHandler: (e: unknown) => { broken.push(e); } },
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify, Dialog: quasar.Dialog } }], pinia, router,
        createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: client }]],
      stubs: { DesignerCanvas: true },
    },
  });
  await settle();
  await run(x.before ?? []);
  await settle();
}
/** 選檔案：jsdom 的 input 不能直接設 files。 */
export const pickFile = (id: string) => () => {
  const input = find(id) as HTMLInputElement;
  Object.defineProperty(input, 'files', { configurable: true, value: [{ size: 1, name: 'a.json', text: () => Promise.resolve('{}') }] });
  input.dispatchEvent(new Event('change'));
};

beforeEach(() => {
  window.innerWidth = 1366;
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  localStorage.clear();
});
afterEach(() => {
  try { wrapper?.unmount(); } catch { /* 已卸載 */ }
  wrapper = undefined;
  clearBody();
  const [error] = broken.splice(0);
  if (error) throw error; // 保留原本的堆疊
});

export const ENUM = field(2, 'enum', '狀態');
export const boardSchema = (key: string, name: string) => ({ ...schemaOf(key, name, [field(1), ENUM]), workflow: { statusFieldKey: 'f_2', states: [], transitions: [] } });
export const boardView = (id: number) => [{ id, name: zh('看板'), shared: false, isOwner: true, columns: [], sort: [], isDefault: true, staleFieldIds: [], display: 'board', config: { groupBy: 2, cardFields: [] } }];
export const boardOf = (record: unknown) => ({
  groupBy: 2, groupByKey: 'f_2', cardFields: [], truncated: false, pageSize: 20, canEdit: true, transitions: null,
  columns: [
    { key: 'a', kind: 'value', title: '新建', value: 'a', inactive: false, total: 1, cards: [{ canMove: true, record }], droppable: true },
    { key: 'b', kind: 'value', title: '完成', value: 'b', inactive: false, total: 0, cards: [], droppable: true },
  ],
});
export const moveCard = () => component('RecordBoardView').vm.$emit('move', { canMove: true, record: recordOf(5) }, 'a', 'b');
export const PLACE = { '/records/5/approval': { current: null, previous: [], submitTargets: [] }, '/records/6/approval': { current: null, previous: [], submitTargets: [] } };
export const tasksOf = () => ({ canAdd: true, items: [], manualRules: [] });
export const notifyEvent = { event: 'e1', name: zh('變更'), groups: [], missing: [], token: 't' };
export const integration = { code: 'i1', name: zh('串接'), enabled: true, installed: true, status: 'Active', reason: null, onPartnerClosed: 'skip', partners: [], catchUp: [{ event: 'e', name: zh('進貨') }], notifyEvents: [notifyEvent] };

/** 模組設計的分頁各自查自己的設定；直接掛分頁，模組由網址決定。 */
export const STATUS = { ...field(5, 'enum', '狀態'), status: 'Active', options: [11, 12].map((n) => ({ id: n, value: `opt_${n}`, label: zh(`狀態${n}`), sequence: n, active: true })) };
export const tabModule = { ...moduleOf('m', '報修單'), status: 'Active', blocks: [{ id: 1, label: zh('區塊'), sequence: 1, collapsed: false, columns: 2, fields: [STATUS, { ...field(4, 'reference', '沖銷'), status: 'Active', config: { ...field(4).config, refTarget: { kind: 'module', key: 'm' }, readOnly: true } }] }] };
export const tab = (load: () => Promise<{ default: Component }>) => async () => {
  const inner = (await load()).default;
  return { default: defineComponent({ setup() {
    const key = computed(() => String(useRoute().params.moduleKey));
    return () => h(inner, { module: { ...tabModule, key: key.value } });
  } }) };
};
export const WORKFLOW = { statusFieldId: 5, initialOptionId: 11, states: [11, 12].map((optionId) => ({ optionId, readOnly: false })), transitions: [{ from: 11, to: 12, groupIds: [], approval: { required: true, noMatch: 'block' } }], lockedStates: [], editableStates: [], lockedFieldIds: [] };
export const TASK_RULE = { key: 'follow', name: zh('跟進'), moduleKey: 'm', active: true, repeat: 'once', trigger: { on: 'manual' }, tasks: [{ code: 'call', title: zh('回電'), assigneeFieldId: 1, dueOffsetDays: 0 }], warnings: [] };
export const TAB = { path: '/t/m', route: '/t/:moduleKey' };
export const TABS: Case[] = [
  {
    ...TAB, name: '任務規則分頁', load: tab(() => import('src/presentation/dynamic/tasks/TaskRulesTab.vue')), guard: '/modules/m/task-rules',
    data: { '/modules/m/task-rules': [TASK_RULE, { ...TASK_RULE, key: 'halt', autoPause: { reason: 'failures', at: '2026-11-01T00:00:00Z', failures: [] } }] },
    dialogs: { 新增: ['add-task-rule'], 恢復: ['task-rule-resume-halt'], 刪除: ['task-rule-delete-follow'] },
  },
  {
    ...TAB, name: '狀態流程分頁', load: tab(() => import('src/presentation/dynamic/workflow/WorkflowTab.vue')), guard: '/modules/m/workflow', data: { '/modules/m/workflow': WORKFLOW },
    dialogs: { 移除流程: ['remove-workflow'], 移除需簽核的轉換: ['transition-remove-0'] },
  },
  {
    ...TAB, name: '簽核流程分頁', load: tab(() => import('src/presentation/dynamic/approval-designer/ApprovalFlowsTab.vue')), guard: '/approval-flows',
    data: { '/modules/m/workflow': WORKFLOW, '/approval-flows': [{ ...flowOf('po', '甲流程'), definition: graph, version: 1, versionId: 1, pendingCount: 1 }, flowOf('p2', '乙流程')] },
    dialogs: { 停用: ['flow-active-po'], 刪除: ['flow-delete-p2'] },
  },
  {
    ...TAB, name: '事件分頁', load: tab(() => import('src/presentation/dynamic/events/EventsTab.vue')), guard: '/events',
    data: { '/modules/m/workflow': WORKFLOW, '/modules/m': tabModule, '/events': [{ key: 'post', name: zh('過帳'), sourceModuleKey: 'm', active: true, definition: { trigger: { on: 'create' }, effects: [] } }] },
    dialogs: { 新增: ['event-create'], 刪除: ['event-delete-post'] },
  },
  {
    ...TAB, name: '檢查分頁', load: tab(() => import('src/presentation/dynamic/checks/ChecksTab.vue')), guard: '/checks',
    data: { '/modules/m': tabModule, '/checks': [{ key: 'stock', name: zh('庫存'), moduleKey: 'm', active: true, definition: { groupBy: [5], function: 'sum', fieldId: 5, assert: { op: 'gte', limit: { const: 0 } }, message: zh('不足') } }] },
    dialogs: { 新增: ['check-create'], 刪除: ['check-delete-stock'] },
  },
  {
    ...TAB, name: '分錄分頁', load: tab(() => import('src/presentation/dynamic/ledger/LedgerTab.vue')), guard: '/modules/m/ledger',
    data: {
      '/modules/m/workflow': null, '/modules/m/ledger': { moduleKey: 'm', reversalFieldId: 4, negate: [4], swap: [], recordCount: 0 },
      'put /modules/m/ledger': new HttpFail(409, { code: 'ledgerFreezeConfirm', message: '會凍結', params: { count: 3 } }),
    },
    dialogs: { 確認凍結: ['ledger-save'] },
  },
  {
    ...TAB, name: '列印分頁', load: tab(() => import('src/presentation/dynamic/print/PrintTab.vue')), guard: '/modules/m/print-templates/definitions',
    data: { '/modules/m/print-templates/definitions': [{ key: 'sheet', name: zh('報價單'), body: '<p></p>', active: true }] },
    dialogs: { 刪除: ['print-item-sheet', 'print-remove'] },
  },
];

export const INCIDENT = {
  id: 7, fingerprint: 'f', source: 'config', category: 'config', severity: 'warning', status: 'open', titleKey: 'ops.title.rulePaused', titleParams: { ruleKey: 'r', failures: 5 }, code: 'taskRule.autoPaused',
  occurrenceCount: 1, firstSeenUtc: '2026-11-19T01:00:00Z', lastSeenUtc: '2026-11-19T01:00:00Z', firstVersion: '1.0.0', lastVersion: '1.0.0', regression: false, reopenCount: 0, handler: 'designer', manualResolvable: true,
};
export const BACKUP = { id: 3, runKey: 'k', trigger: 'manual', requestedUserId: 'a', locationId: 'a', status: 'succeeded', queuedUtc: '2026-11-22T00:00:00Z' };
export const SENT = { id: 5, kind: 'telemetry', sentUtc: '2026-12-01T02:00:00Z', itemCount: 1, resultCode: 'ok' };
export const AUDIT = { id: 41, occurredUtc: '2026-11-19T02:00:00Z', actorUserId: 'a', actorName: 'a', actorKind: 'user', action: 'auth.login', result: 'success', channel: 'web', targetKind: null, targetLabel: null };
/** 維運事件的詳細由上層的網址決定（`?incident=`），這裡用同樣的接法掛起來。 */
export const routed = (load: () => Promise<{ default: Component }>) => async () => {
  const inner = (await load()).default;
  return { default: defineComponent({ setup() {
    const route = useRoute();
    return () => h(inner, { incidentId: route.query.incident ? Number(route.query.incident) : null, onOpenIncident: (id: number | null) => void router.replace({ query: { incident: id ?? undefined } }) });
  } }) };
};

export const OVERVIEW = {
  overall: 'ok', memoryOnly: false, pendingIncidentWrites: 0, pendingDropped: 0, checks: [],
  openIncidents: { critical: 1, warning: 2, info: 0, byCategory: {} }, needsAttention: [], jobs: [],
  channel: { kind: 'smtp', configured: false, enabled: false, consecutiveFailures: 0 }, version: '1.0.0', commit: 'abc', edition: 'Cloud', database: 'Sqlite', 
};

export const LIST: Case = {
  name: '列表看板', load: () => import('./dynamic/ListPage.vue'), path: '/dynamic/m', route: '/dynamic/:moduleKey', guard: '/modules/m/schema', other: '/dynamic/n',
  data: {
    '/modules/m/schema': boardSchema('m', '報修單'), '/modules/n/schema': boardSchema('n', '保養單'), '/modules/m/views': boardView(9), '/modules/n/views': boardView(8),
    '/modules/m/board': boardOf(recordOf(5)), '/modules/n/board': boardOf(recordOf(7, 'n')), '/records/5': recordOf(5),
    'put /records/5': new HttpFail(400, { errors: { f_1: ['必填'] } }), 'put /modules/m/records/5': new HttpFail(400, { errors: { f_1: ['必填'] } }),
  },
  dialogs: { 另存檢視: ['view-btn', 'view-save-as'], '刪除檢視（程式開的框）': ['view-btn', 'view-delete'], 看板設定: ['toolbar-board-settings'], 移動表單: [moveCard], 匯入: ['import-btn'] },
};

export const CASES: Case[] = [
  {
    name: '儀表板管理', load: () => import('./system/DashboardsAdminPage.vue'), path: '/a', route: '/a', guard: '/admin/dashboards',
    data: {
      '/admin/dashboards': [{ id: 1, name: zh('甲'), cardCount: 0, groupIds: [], version: 1 }, { id: 2, name: zh('乙'), cardCount: 0, groupIds: [], version: 1 }],
      '/admin/dashboards/1': { id: 1, name: zh('甲'), layout: { cards: [] }, groupIds: [], version: 1 }, '/admin/dashboards/2': { id: 2, name: zh('乙'), layout: { cards: [] }, groupIds: [], version: 1 },
    },
    before: ['admin-dashboard-1'], dialogs: { 新增: ['admin-dashboard-create'], 加卡片: ['admin-add-card'], 刪除: ['admin-delete'] },
  },
  {
    name: '模組清單', load: () => import('./system/dynamic-modules/ModuleListPage.vue'), path: '/a', route: '/a', guard: '/modules',
    data: { '/modules': [moduleOf('m', '報修單')], 'post /templates/import': new HttpFail(400, { errors: { template: ['格式不符'] } }) },
    dialogs: { 新增模組: ['new-module'], 從範本建立: ['from-template'], 匯入錯誤: [pickFile('import-template-input')] },
  },
  {
    name: '工作日曆', load: () => import('./system/WorkCalendarPage.vue'), path: '/a', route: '/a', guard: '/work-calendar',
    data: { '/work-calendar': { schedules: [
      { id: 1, code: 'day', name: zh('日班'), isDefault: true, active: true, start: '08:00', end: '17:00', dailyHours: 8, breaks: [], weekPattern: ['work', 'work', 'work', 'work', 'work', 'off', 'off'], sortOrder: 1 },
      { id: 2, code: 'late', name: zh('晚班'), isDefault: false, active: true, start: '14:00', end: '22:00', dailyHours: 8, breaks: [], weekPattern: ['work', 'work', 'work', 'work', 'work', 'off', 'off'], sortOrder: 2 },
    ], days: [], maxBreaks: 3, today: '2026-11-01', weekStart: 'monday' } },
    dialogs: {
      當日: ['work-calendar-day-2026-11-05'], 匯入: ['work-calendar-import'], 新增班別: ['work-calendar-tab-schedules', 'work-schedule-add'],
      '刪除班別（程式開的框）': ['work-calendar-tab-schedules', 'work-schedule-delete-late'],
    },
  },
  {
    name: '期間鎖定', load: () => import('./system/PeriodLocksPage.vue'), path: '/a', route: '/a', guard: '/period-locks',
    data: { '/period-locks': { canDefine: true, today: '2026-11-01', maxGroups: 5, groups: [{ code: 'g', name: zh('會計'), fromApp: false, lockedThrough: null, members: [], recentHistory: [], canLock: true, canUnlock: false, lockGroups: [], unlockGroups: [], rowVersion: 'r' }] }, '/period-locks/g/history': page([]) },
    dialogs: { 新增: ['period-lock-add'], 編輯: ['period-lock-edit-g'], 鎖定: ['period-lock-lock-g'], 歷程: ['period-lock-history-g'], '刪除（程式開的框）': ['period-lock-delete-g'] },
  },
  {
    name: '流程設計', load: flowDesigner, path: '/d/m/po', route: '/d/:moduleKey/:flowKey', guard: '/approval-flows/po', other: '/d/m/p2',
    data: {
      '/modules/m': moduleOf('m', '報修單'), '/modules/m/workflow': { statusFieldId: 5, initialOptionId: 11, states: [], transitions: [] },
      '/approval-flows/po': flowOf('po', '甲流程'), '/approval-flows/p2': flowOf('p2', '乙流程'), '/approval-flows': [],
      '/approval-flows/validate': { errors: {}, warnings: [], newVersion: true, nextVersion: 2, pendingCount: 0 },
      '/approval-flows/po/draft': new HttpFail(409, { code: 'DraftConflict', message: '別人改過', params: {} }),
    },
    dialogs: {
      刪除: [() => component('DesignerToolbar').vm.$emit('deleteFlow')], 捨棄草稿: [() => component('DesignerToolbar').vm.$emit('discard')],
      發布: [() => component('DesignerToolbar').vm.$emit('publish')], 草稿衝突: [() => component('DesignerToolbar').vm.$emit('save')],
    },
  },
  {
    name: '單據轉換', load: () => import('./system/ConversionsPage.vue'), path: '/a', route: '/a', guard: '/conversions',
    data: { '/modules': [moduleOf('a', '報價'), moduleOf('b', '訂單')], '/modules/a': moduleOf('a', '報價'), '/modules/b': moduleOf('b', '訂單'), '/modules/a/workflow': { statusFieldId: 5, initialOptionId: 11, states: [], transitions: [] }, '/conversions': [{ key: 'q2o', name: zh('報價轉訂單'), sourceModuleKey: 'a', targetModuleKey: 'b', active: true, definition: { sourceStates: [], header: { sourceFieldId: 1, copy: [] } } }] },
    dialogs: { 新增: ['conversion-create'], 編輯: ['conversion-row-q2o'], 刪除: ['conversion-delete-q2o'] },
  },
  {
    name: '積木包更新', load: () => import('./system/AppUpgradeRoute.vue'), path: '/system/apps/crm/upgrade', route: '/system/apps/:key/upgrade', guard: '/apps/crm/upgrade/preview', other: '/system/apps/erp/upgrade',
    data: Object.fromEntries(['crm', 'erp'].map((k) => [`/apps/${k}/upgrade/preview`, {
      app: k, name: zh(k), fromVersion: '1', toVersion: '2', hasBaseline: true, token: 't', canApply: true, blockers: [], groups: [], keyConflicts: [], counts: {}, masters: [], warnings: [], masterNotApplied: [],
      items: [{ id: 'module:a', section: 'modules', category: 'added', inCurrent: true, defaultSelected: true, label: zh('客戶'), applicable: true, selected: true, dependsOn: [], impacts: [], attachedPermissions: [], properties: [{ name: 'note', base: null, new: 'x'.repeat(400), current: null, result: 'newOnly' }] }],
    }])),
    dialogs: {
      確認套用: ['upgrade-apply'],
      長內容: [() => { if (!find('upgrade-prop')) find('upgrade-expand')!.click(); }, () => [...document.querySelectorAll<HTMLElement>('[data-testid="upgrade-prop"] button')][0]!.click()],
    },
  },
  {
    name: '積木包詳細', load: () => import('./system/AppDetailPage.vue'), path: '/system/apps/crm', route: '/system/apps/:key', guard: '/apps/crm', other: '/system/apps/erp',
    data: {
      '/apps/crm': appOf('crm', '客戶管理', { integrations: [integration] }), '/apps/erp': appOf('erp', '進銷存', { integrations: [integration] }), '/apps': [appOf('crm', '客戶管理'), appOf('erp', '進銷存')],
      ...Object.fromEntries(['crm', 'erp'].map((k) => [`/apps/${k}/integrations/i1/catch-up-candidates`, { items: [], hasMore: false, next: null }])),
      '/app-group-maps/crm': { available: true, groups: [{ code: 'sales', name: zh('業務'), status: 'mapped', groupId: 7, groupName: zh('業務部'), substitutions: [] }] },
    },
    dialogs: { 關閉: ['app-close'], 停用整合: ['integration-toggle'], 補連動: ['integration-catch-up'], 變更通知: ['integration-notify-adjust'], 調整群組: ['group-map-adjust'] },
  },
  {
    name: '積木包詳細（已關閉）', load: () => import('./system/AppDetailPage.vue'), path: '/system/apps/crm', route: '/system/apps/:key', guard: '/apps/crm', other: '/system/apps/erp',
    data: { '/apps/crm': appOf('crm', '客戶管理', { status: 'Closed' }), '/apps/erp': appOf('erp', '進銷存', { status: 'Closed' }) },
    dialogs: { 刪除: ['app-delete'] },
  },
  {
    name: '積木包清單', load: () => import('./system/AppsPage.vue'), path: '/a', route: '/a', guard: '/apps/packages',
    data: {
      '/apps/packages': [packageOf('crm', '客戶管理'), packageOf('mes', '製造', null), packageOf('erp', '進銷存', 'Closed')], '/apps': [appOf('crm', '客戶管理'), appOf('erp', '進銷存', { status: 'Closed' })],
      '/apps/packages/mes/preview': { groups: [], masters: [], errors: [], keyConflicts: [], hostEntityConflicts: [], missingDependencies: [], warnings: [], canOpen: true },
    },
    dialogs: { 開啟: ['app-open'], 關閉: ['app-close'], 刪除: ['app-delete'] },
  },
  {
    name: '群組', load: () => import('./system/GroupsPage.vue'), path: '/a', route: '/a', guard: '/admin/groups',
    data: { '/admin/groups': [groupOf(1, '業務')], '/admin/users': [userOf('bob', '鮑伯')], '/admin/groups/1/impact': { memberCount: 0, modules: [], fieldPermissionCount: 0, dataScopeCount: 0, reports: [], dashboards: [], silencedNotifications: [], blockingOptions: [] } },
    dialogs: { 新增: ['group-create'], 編輯: ['group-row-1'], 刪除: ['group-delete-1'] },
  },
  {
    name: '使用者', load: () => import('./system/UsersPage.vue'), path: '/a', route: '/a', guard: '/admin/users', data: { '/admin/users': [userOf('bob', '鮑伯')], '/groups': [{ id: 1, key: 'g1', name: zh('業務') }] },
    dialogs: {
      新增: ['user-create'], 編輯: ['user-row-bob'], 重設密碼: ['user-more-bob', 'user-reset-bob'], 設定Email: ['user-more-bob', 'user-email-bob'], 重設雙因素: ['user-more-bob', 'user-reset-2fa-bob'],
      停用: ['user-more-bob', 'user-toggle-bob'],
    },
  },
  {
    name: '系統政策', load: () => import('./system/PoliciesPage.vue'), path: '/a', route: '/a', guard: '/system/policies',
    data: { '/system/policies': [
      { code: 'form.maxColumns', category: 'form', kind: 'integer', scope: 'system', unit: 'count', value: null, factory: 4, effective: 4, min: 1, max: 9 }, { code: 'task.maxTasksPerRule', category: 'task', kind: 'integer', scope: 'system', unit: 'count', value: null, factory: 9, effective: 9, min: 1, max: 9 },
    ] },
    dialogs: { '放棄改動（程式開的框）': [
      () => { const i = document.querySelector<HTMLInputElement>('[data-testid="policy-row-form.maxColumns"] input')!; i.value = '3'; i.dispatchEvent(new Event('input')); },
      () => [...document.querySelectorAll<HTMLElement>('.q-tab')].at(-1)!.click(),
    ] },
  },
  {
    name: '維運事件', load: routed(() => import('src/presentation/ops/OpsIncidentsTab.vue')), path: '/a', route: '/a', guard: '/system/ops/incidents',
    data: { '/system/ops/incidents': { items: [INCIDENT], nextCursor: null }, '/system/ops/incidents/7': { ...INCIDENT, samples: [], history: [], historyTruncated: false } },
    dialogs: { 詳細: [() => router.replace({ query: { incident: '7' } })], 標為已解決: [() => find('incident-resolve-7') ?? find('incident-more-7')!.click(), 'incident-resolve-7'] },
  },
  {
    name: '維運監控', load: () => import('./system/OpsPage.vue'), path: '/a?tab=incidents', route: '/a', guard: '/system/ops/overview',
    data: { '/system/ops/overview': OVERVIEW, '/system/ops/incidents': { items: [INCIDENT], nextCursor: null }, '/system/ops/incidents/7': { ...INCIDENT, samples: [], history: [], historyTruncated: false } },
    dialogs: { 事件詳細: ['incident-row-7'] },
  },
  {
    name: '維運中心', load: () => import('src/presentation/ops/OpsCenterTab.vue'), path: '/a', route: '/a', guard: '/system/ops/center/sent',
    data: {
      '/system/ops/center': { edition: 'OnPrem', configured: true, telemetry: { enabled: true, intervalMinutes: 360, consent: 'wizard', installationId: 'a1' }, update: { enabled: true, currentVersion: '1.3.0', isDev: false, checkCooldownSeconds: 60 } },
      '/system/ops/center/sent': { items: [SENT] }, '/system/ops/center/sent/5': { item: SENT, payloadJson: '{}' },
    },
    dialogs: { 送出內容: ['center-sent-5'] },
  },
  {
    name: '維運備份', load: () => import('src/presentation/ops/OpsBackupTab.vue'), path: '/a', route: '/a', guard: '/system/ops/backups',
    data: {
      '/system/ops/backups': {
        configured: true, locationValid: true, locationStatus: 'ok', isolated: true, edition: 'OnPrem', storeKind: 'local', displayLocation: 'x', locationId: 'a', canDelete: true, includesKeys: false,
        schedule: { hour: 2, offsetMinutes: 480 }, retentionCount: 7, manualRetentionDays: 7, manualAllowed: true, nextCursor: null, runs: [BACKUP],
      },
      '/system/ops/backups/3': BACKUP,
    },
    dialogs: { 詳細: ['backup-row-3'] },
  },
  {
    name: '帳號信寄送紀錄', load: () => import('src/presentation/ops/MailOutboxSection.vue'), path: '/a', route: '/a', guard: '/system/mail-outbox',
    data: { '/system/mail-outbox': { items: [{ id: 1, createdUtc: '2026-11-24T01:00:00Z', kind: 'emailVerify', userId: 'u', toAddress: 'a@example.com', status: 'sent', attempts: 1, previewSubject: '主旨', previewBody: '內文' }], total: 1, page: 1, pageSize: 50, publicUrlMissing: false, demoInbox: true } },
    dialogs: { 看信: ['mail-outbox-view-1'] },
  },
  {
    name: '稽核', load: () => import('./system/AuditPage.vue'), path: '/a', route: '/a', guard: '/system/ops/audit',
    data: { '/system/ops/audit': { items: [AUDIT], nextCursor: null }, '/system/ops/audit/41': { ...AUDIT, changes: [], details: {} } },
    dialogs: { 詳細: [() => router.replace({ query: { id: '41' } })] },
  },
  {
    name: '語系', load: () => import('./system/LocalesPage.vue'), path: '/a', route: '/a', guard: '/i18n/locales',
    data: { '/i18n/design-scopes': { apps: [], modules: [] }, '/i18n/locales': { importEnabled: true, packMaxBytes: 100, defaultTemplateSource: 'zh-TW', defaultTemplateReference: 'en-US', locales: [] } },
    dialogs: { 匯入: ['locales-import'], 匯出樣板: ['locales-new-template'] },
  },
  {
    name: '儀表板', load: () => import('./dashboards/DashboardPage.vue'), path: '/dashboards/1', route: '/dashboards/:id(\\d+)?', guard: '/dashboards',
    data: {
      '/dashboards': { assigned: [], mine: [{ id: 1, name: zh('甲'), version: 1, adjusted: false, hasUpdate: false }], sharedReports: [] },
      '/dashboards/1': { id: 1, name: zh('甲'), kind: 'mine', version: 1, adjusted: false, hasUpdate: false, layout: { cards: [] }, reportNames: {} },
    },
    dialogs: { 新增: ['dashboard-create'], 刪除: ['dashboard-delete-1'] },
  },
  {
    name: '儀表板（單張被拒）', load: () => import('./dashboards/DashboardPage.vue'), path: '/dashboards/1', route: '/dashboards/:id(\\d+)?', guard: '/dashboards/1',
    data: {
      '/dashboards': { assigned: [], mine: [{ id: 1, name: zh('甲'), version: 1, adjusted: false, hasUpdate: true }], sharedReports: [] },
      '/dashboards/1': { id: 1, name: zh('甲'), kind: 'mine', version: 1, adjusted: false, hasUpdate: true, layout: { cards: [] }, reportNames: {} },
    },
    before: [() => { if (!find('dashboard-add-card')) find('dashboard-edit-toggle')!.click(); }], dialogs: { 加卡片: ['dashboard-add-card'], 改名: ['dashboard-rename'], 恢復原版: ['dashboard-restore'] },
  },
  {
    name: '報表', load: () => import('./reports/ReportViewPage.vue'), path: '/reports/7', route: '/reports/:id(\\d+)', guard: '/reports/7', other: '/reports/8',
    data: {
      '/reports/7': reportOf(7, '甲報表'), '/reports/8': reportOf(8, '乙報表'), '/reports/catalog/m': { fields: [], via: [], children: [] },
      ...Object.fromEntries([7, 8].map((id) => [`/reports/${id}/run`, { state: 'ok', rowMeaning: '', basisDate: '2026-11-05', dedupedNote: false, columns: [], groups: [], total: {} }])),
    },
    dialogs: { 分享: ['report-share'], 刪除: ['report-delete'] },
  },
  {
    name: '已刪除的記錄', load: () => import('./dynamic/DeletedRecordsPage.vue'), path: '/dynamic/m/deleted', route: '/dynamic/:moduleKey/deleted', guard: '/modules/m/deleted-batches', other: '/dynamic/n/deleted',
    data: Object.fromEntries(['m', 'n'].flatMap((k) => [
      [`/modules/${k}/schema`, schemaOf(k, k)], [`/modules/${k}/deleted-batches`, page([{ id: 1, recordId: 5, title: '單據5', alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' }])],
      ['/deleted-batches/1', { batch: { id: 1, recordId: 5, title: '單據5', alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' }, record: recordOf(5) }],
    ])),
    dialogs: { 預覽: ['deleted-open-1'] },
  },
  {
    name: '單據', load: () => import('./dynamic/DetailPage.vue'), path: '/dynamic/m/5', route: '/dynamic/:moduleKey/:id(\\d+)', guard: '/records/5', other: '/dynamic/m/6',
    data: {
      '/modules/m/schema': schemaOf('m', '報修單'), '/records/5': { ...recordOf(5), catchUp: [{ event: 'e', name: zh('補扣庫存') }] }, '/records/6': recordOf(6), ...PLACE,
      '/records/5/history': page([]), '/records/6/history': page([]), '/records/5/tasks': tasksOf(), '/records/6/tasks': tasksOf(),
      '/records/5/conversions': [{ key: 'q2o', name: zh('轉訂單'), targetName: zh('訂單'), targetModuleKey: 'o', allowed: true, lines: [], targets: [] }],
    },
    dialogs: { 刪除: ['record-delete'], 補連動: ['catch-up-e'], 轉單: ['convert-open-q2o'], 新增任務: ['task-add'] },
  },
  ...TABS,
  LIST,
  { ...LIST, name: '列表看板（看板被拒）', guard: '/modules/m/board', other: undefined },
  {
    name: '模組設計', load: () => import('./system/dynamic-modules/ModuleEditorPage.vue'), path: '/m/m', route: '/m/:moduleKey', guard: '/modules/m', other: '/m/n', data: { '/modules/m': moduleOf('m', '報修單'), '/modules/n': moduleOf('n', '保養單') },
    dialogs: { 人員與部門: [() => component('SubjectSettings').vm.$emit, () => { (component('SubjectSettings').vm as unknown as { confirmOpen: boolean }).confirmOpen = true; }], 區塊: ['add-block'], 欄位: ['add-field'], 刪除模組: ['delete-module'], 規則: ['tab-rules', 'add-rule'] },
  },
];

export const caseOf = (name: string) => CASES.find((x) => x.name === name)!;
/** 讓一個查詢回指定的錯誤並重抓，確認那個請求真的發出也真的失敗。 */
export async function fail(url: string, reply: HttpFail = DENIED) {
  const before = failures.length;
  replies[url] = () => reply;
  await refetch();
  expect(failures.slice(before), `${url} 沒有真的收到 ${reply.status}`).toContain(`${reply.status} ${url}`);
}
/** 恢復正常並重抓。 */
export async function recover(url: string) {
  replies[url] = undefined;
  const before = calls.length;
  await refetch();
  expect(calls.slice(before).map((c) => c.url), `${url} 沒有重抓`).toContain(url);
}
/** 畫面上看得到的字，包含輸入框裡的。 */
export const shown = () => text() + [...document.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>('input, textarea')].map((i) => i.value).join();
/** 進頁面、做完這些步驟，確認對話框開著、`secret`（只有 `url` 的內容才有的字）看得到，再讓那個查詢被拒。 */
export async function denySecondary(x: Parameters<typeof mountAt>[0], steps: Step[], url: string, secret: string, reply?: HttpFail, inline = false) {
  await mountAt(x);
  await run(steps);
  await settle();
  if (steps.length && !inline) await vi.waitFor(() => expect(dialogs(), `對話框沒有打開；畫面：${text()}`).not.toEqual([]));
  await vi.waitFor(() => expect(shown(), '被拒之前就看不到').toContain(secret));
  await fail(url, reply);
}
export const disabled = (id: string) => find(id)?.closest('button, .q-field')?.matches('.disabled, [disabled], .q-field--disabled') ?? false;
