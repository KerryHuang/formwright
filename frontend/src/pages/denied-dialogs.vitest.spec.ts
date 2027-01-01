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
import { useIdentityStore } from 'src/stores/use-identity-store';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';

// #634：權限被收回、或換到另一筆之後，先前打開的對話框要收掉，恢復權限或換回來也不能自己再打開；
// 選單、名單、預覽這類次要查詢被拒時，只收掉那一塊與依賴它的送出動作。頁面內容本身的無權限由 forbidden-sticky.vitest.spec.ts 守著。
vi.mock('src/presentation/reports/ReportChart.vue', () => ({ default: { template: '<i />' } }));

const S = '機密';
const zh = (s: string) => ({ 'zh-TW': s });
const PRIV = { read: true, add: true, edit: true, delete: true };
const SP = noSystemPrivileges();
const ME = { userId: 'amy', displayName: 'amy', isSystemAdmin: true, designer: PRIV, permissionAdmin: true, groups: [] };
const POLICIES = { 'design.maxRulesPerModule': 9, 'task.maxRulesPerModule': 9, 'task.maxTasksPerRule': 9 };
const page = (items: unknown[]) => ({ items, totalCount: items.length, currentPage: 1, pagesSize: 20, pageCount: 1 });
const field = (id: number, type = 'text', label = `欄位${id}`) => ({ id, key: `f_${id}`, type, label: zh(label), options: [], config: { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true } });
const schemaOf = (key: string, name: string, fields = [field(1)]) => ({
  key, name: zh(name), titleFieldKey: 'f_1', kind: 'standalone', version: 1, permissions: { ...PRIV, printExport: false, pricing: true }, rules: [], details: [],
  blocks: [{ id: 1, label: zh('區塊'), collapsed: false, columns: 2, fields }],
});
const recordOf = (id: number, moduleKey = 'm', title = `單據${id}`) => ({
  id, moduleKey, title, values: { f_1: title }, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'r', references: {}, hostKey: null,
});
const moduleOf = (key: string, name: string) => ({
  id: key.charCodeAt(0), key, programCode: 'P', name: zh(name), status: 'Draft', version: 1, kind: 'standalone', section: zh('區'),
  blocks: [{ id: key.charCodeAt(0), label: zh(`${name}區塊`), collapsed: false, columns: 2, fields: [{ ...field(1), status: 'Active' }] }],
});
const appOf = (key: string, name: string, more: Record<string, unknown> = {}) => ({
  key, name: zh(name), kind: 'app', packageVersion: '1.0.0', formatVersion: 40, source: 'builtIn', status: 'Open', rowVersion: 'r', modules: [], dependents: [],
  unaffiliatedReferrers: [], warnings: [], integrations: [], upgrade: null, requires: { apps: [], masters: [], entities: [] }, ...more,
});
const packageOf = (id: string, name: string, status: string | null = 'Open') => ({ id, version: '1', name: zh(name), source: 'imported', kind: 'app', requires: { apps: [] }, groups: [], modules: [], status });
const reportOf = (id: number, name: string) => ({
  id, name: zh(name), ownerName: 'a', isOwner: true, sharedGroupIds: [], mainModuleKey: 'm', canExport: true,
  definition: { version: 1, mainModuleKey: 'm', child: null, columns: [], measures: [], groups: [], filters: [], primaryDateField: null, dateRange: null, sort: [], viz: 'table' },
});
const graph = { shape: 'graph', stages: [], nodes: [{ id: 's', kind: 'start' }, { id: 'e', kind: 'end' }], edges: [{ id: 'e1', from: 's', to: 'e' }] };
const flowOf = (key: string, name: string) => ({
  key, name: zh(name), toOptionId: 12, priority: 1, active: true, used: false, pendingCount: 0, moduleKey: 'm', version: null, versionId: null, definition: null, graph, draft: { rev: 'd1', definition: graph },
});
const userOf = (userId: string, name: string) => ({
  userId, displayName: name, isActive: true, isSystemAdmin: false, isDemoAccount: false, isLocked: false, groupIds: [1], twoFactor: 'on', email: null, emailVerified: false,
  systemPrivileges: SP, effectiveSystemPrivileges: SP, systemPrivilegeSources: [],
});
const groupOf = (id: number, name: string, memberUserIds: string[] = []) => ({ id, key: `g${id}`, nameI18n: zh(name), memberUserIds, systemPrivileges: SP });
const DENIED = new HttpFail(403, { message: '沒有權限' });
const BOOM = new HttpFail(500, { message: 'boom' });

type Step = string | (() => unknown);
interface Case {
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

let replies: Record<string, (() => unknown) | undefined> = {};
let wrapper: ReturnType<typeof mount> | undefined;
let client: QueryClient;
let router: Router;
let calls: Call[];
let broken: unknown[] = [];

const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
const text = () => document.body.textContent ?? '';
const dialogs = () => [...document.body.querySelectorAll('.q-dialog')].map((e) => e.textContent ?? '');
const noDialog = (when: string) => vi.waitFor(() => expect(dialogs(), when).toEqual([]));
const component = (name: string) => wrapper!.findComponent({ name });
const sent = (method: string, url: string) => calls.filter((c) => c.method === method && c.url === url);
async function click(step: Step) {
  if (typeof step === 'string') {
    await vi.waitFor(() => expect(find(step), `找不到 ${step}；畫面：${text()}`).not.toBeNull());
    find(step)!.click();
  } else await step();
  await flushPromises();
}
async function run(steps: Step[]) { for (const s of steps) await click(s); }
async function settle() {
  await vi.waitFor(() => expect(client.isFetching()).toBe(0));
  await flushPromises();
}
async function refetch() {
  await client.refetchQueries({ type: 'active' });
  await settle();
}
function hold(next: () => unknown) {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => { release = resolve; });
  return { reply: () => gate.then(next), release };
}
async function mountAt(x: Pick<Case, 'load' | 'path' | 'route' | 'data' | 'before'>, routes: RouteRecordRaw[] = []) {
  replies = {};
  client = new QueryClient({ defaultOptions: { queries: { retry: false, retryDelay: 0 } } });
  calls = mockHttp((call) => {
    const own = replies[`${call.method} ${call.url}`] ?? replies[call.url];
    if (own) return own();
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
const pickFile = (id: string) => () => {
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
  document.body.innerHTML = '';
  const [error] = broken.splice(0);
  if (error) throw error; // 保留原本的堆疊
});

const ENUM = field(2, 'enum', '狀態');
const boardSchema = (key: string, name: string) => ({ ...schemaOf(key, name, [field(1), ENUM]), workflow: { statusFieldKey: 'f_2', states: [], transitions: [] } });
const boardView = (id: number) => [{ id, name: zh('看板'), shared: false, isOwner: true, columns: [], sort: [], isDefault: true, staleFieldIds: [], display: 'board', config: { groupBy: 2, cardFields: [] } }];
const boardOf = (record: unknown) => ({
  groupBy: 2, groupByKey: 'f_2', cardFields: [], truncated: false, pageSize: 20, canEdit: true, transitions: null,
  columns: [
    { key: 'a', kind: 'value', title: '新建', value: 'a', inactive: false, total: 1, cards: [{ canMove: true, record }], droppable: true },
    { key: 'b', kind: 'value', title: '完成', value: 'b', inactive: false, total: 0, cards: [], droppable: true },
  ],
});
const moveCard = () => component('RecordBoardView').vm.$emit('move', { canMove: true, record: recordOf(5) }, 'a', 'b');
const PLACE = { '/records/5/approval': { current: null, previous: [], submitTargets: [] }, '/records/6/approval': { current: null, previous: [], submitTargets: [] } };
const tasksOf = () => ({ canAdd: true, items: [], manualRules: [] });
const notifyEvent = { event: 'e1', name: zh('變更'), groups: [], missing: [], token: 't' };
const integration = { code: 'i1', name: zh('串接'), enabled: true, installed: true, status: 'Active', reason: null, onPartnerClosed: 'skip', partners: [], catchUp: [{ event: 'e', name: zh('進貨') }], notifyEvents: [notifyEvent] };

/** 模組設計的分頁各自查自己的設定；直接掛分頁，模組由網址決定。 */
const STATUS = { ...field(5, 'enum', '狀態'), status: 'Active', options: [11, 12].map((n) => ({ id: n, value: `opt_${n}`, label: zh(`狀態${n}`), sequence: n, active: true })) };
const tabModule = { ...moduleOf('m', '報修單'), status: 'Active', blocks: [{ id: 1, label: zh('區塊'), sequence: 1, collapsed: false, columns: 2, fields: [STATUS, { ...field(4, 'reference', '沖銷'), status: 'Active', config: { ...field(4).config, refTarget: { kind: 'module', key: 'm' }, readOnly: true } }] }] };
const tab = (load: () => Promise<{ default: Component }>) => async () => {
  const inner = (await load()).default;
  return { default: defineComponent({ setup() {
    const key = computed(() => String(useRoute().params.moduleKey));
    return () => h(inner, { module: { ...tabModule, key: key.value } });
  } }) };
};
const WORKFLOW = { statusFieldId: 5, initialOptionId: 11, states: [11, 12].map((optionId) => ({ optionId, readOnly: false })), transitions: [{ from: 11, to: 12, groupIds: [], approval: { required: true, noMatch: 'block' } }], lockedStates: [], editableStates: [], lockedFieldIds: [] };
const TASK_RULE = { key: 'follow', name: zh('跟進'), moduleKey: 'm', active: true, repeat: 'once', trigger: { on: 'manual' }, tasks: [{ code: 'call', title: zh('回電'), assigneeFieldId: 1, dueOffsetDays: 0 }], warnings: [] };
const TAB = { path: '/t/m', route: '/t/:moduleKey' };
const TABS: Case[] = [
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

const INCIDENT = {
  id: 7, fingerprint: 'f', source: 'config', category: 'config', severity: 'warning', status: 'open', titleKey: 'ops.title.rulePaused', titleParams: { ruleKey: 'r', failures: 5 }, code: 'taskRule.autoPaused',
  occurrenceCount: 1, firstSeenUtc: '2026-11-19T01:00:00Z', lastSeenUtc: '2026-11-19T01:00:00Z', firstVersion: '1.0.0', lastVersion: '1.0.0', regression: false, reopenCount: 0, handler: 'designer', manualResolvable: true,
};
const BACKUP = { id: 3, runKey: 'k', trigger: 'manual', requestedUserId: 'a', locationId: 'a', status: 'succeeded', queuedUtc: '2026-11-22T00:00:00Z' };
const SENT = { id: 5, kind: 'telemetry', sentUtc: '2026-12-01T02:00:00Z', itemCount: 1, resultCode: 'ok' };
const AUDIT = { id: 41, occurredUtc: '2026-11-19T02:00:00Z', actorUserId: 'a', actorName: 'a', actorKind: 'user', action: 'auth.login', result: 'success', channel: 'web', targetKind: null, targetLabel: null };
/** 維運事件的詳細由上層的網址決定（`?incident=`），這裡用同樣的接法掛起來。 */
const routed = (load: () => Promise<{ default: Component }>) => async () => {
  const inner = (await load()).default;
  return { default: defineComponent({ setup() {
    const route = useRoute();
    return () => h(inner, { incidentId: route.query.incident ? Number(route.query.incident) : null, onOpenIncident: (id: number | null) => void router.replace({ query: { incident: id ?? undefined } }) });
  } }) };
};

const OVERVIEW = {
  overall: 'ok', memoryOnly: false, pendingIncidentWrites: 0, pendingDropped: 0, checks: [],
  openIncidents: { critical: 1, warning: 2, info: 0, byCategory: {} }, needsAttention: [], jobs: [],
  channel: { kind: 'smtp', configured: false, enabled: false, consecutiveFailures: 0 }, version: '1.0.0', commit: 'abc', edition: 'Cloud', database: 'Sqlite', 
};

const LIST: Case = {
  name: '列表看板', load: () => import('./dynamic/ListPage.vue'), path: '/dynamic/m', route: '/dynamic/:moduleKey', guard: '/modules/m/schema', other: '/dynamic/n',
  data: {
    '/modules/m/schema': boardSchema('m', '報修單'), '/modules/n/schema': boardSchema('n', '保養單'), '/modules/m/views': boardView(9), '/modules/n/views': boardView(8),
    '/modules/m/board': boardOf(recordOf(5)), '/modules/n/board': boardOf(recordOf(7, 'n')), '/records/5': recordOf(5),
    'put /records/5': new HttpFail(400, { errors: { f_1: ['必填'] } }), 'put /modules/m/records/5': new HttpFail(400, { errors: { f_1: ['必填'] } }),
  },
  dialogs: { 另存檢視: ['view-btn', 'view-save-as'], '刪除檢視（程式開的框）': ['view-btn', 'view-delete'], 看板設定: ['toolbar-board-settings'], 移動表單: [moveCard], 匯入: ['import-btn'] },
};

const CASES: Case[] = [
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
    name: '流程設計', load: () => import('./system/dynamic-modules/FlowDesignerPage.vue'), path: '/d/m/po', route: '/d/:moduleKey/:flowKey', guard: '/approval-flows/po', other: '/d/m/p2',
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

const EACH = CASES.flatMap((x) => Object.entries(x.dialogs).map(([box, steps]) => ({ ...x, label: `${x.name}（${box}）`, steps })));

describe('#634：被拒就關，恢復後不會自己再打開', () => {
  it.each(EACH.flatMap((x) => [['直接恢復', false], ['之後 500 再恢復', true]].map(([how, boom]) => ({ ...x, how, boom }))))('$label：403 $how', async (x) => {
    await mountAt(x);
    await run(x.steps);
    await vi.waitFor(() => expect(dialogs(), text()).not.toEqual([]));
    replies[x.guard] = () => DENIED;
    await refetch();
    await noDialog('收到 403');
    if (x.boom) {
      replies[x.guard] = () => BOOM;
      await refetch();
      await noDialog('403 之後又失敗');
    }
    replies[x.guard] = undefined;
    const before = calls.length;
    await refetch();
    expect(calls.slice(before).map((c) => c.url)).toContain(x.guard);
    await noDialog('恢復權限');
    await run([...x.before ?? [], ...x.steps]);
    await vi.waitFor(() => expect(dialogs(), `恢復後自己打得開；畫面：${text()}`).not.toEqual([]));
  });
});

describe('#634：單據離開看得到的資料範圍（後端回 404）', () => {
  it.each(EACH.filter((x) => x.name === '單據'))('$label：收掉，恢復後不會自己再打開', async (x) => {
    await mountAt(x);
    await run([...(x.before ?? []), ...x.steps]);
    await vi.waitFor(() => expect(dialogs()).not.toEqual([]));
    replies['/records/5'] = () => new HttpFail(404, {});
    await refetch();
    await noDialog('404');
    replies['/records/5'] = undefined;
    await refetch();
    await settle();
    await noDialog('恢復');
  });
});

describe('#634：按過取消的確認框', () => {
  it.each(EACH.filter((x) => x.label.includes('程式開的框')))('$label：取消之後才被拒，不會再收一次而出錯', async (x) => {
    await mountAt(x);
    await run(x.steps);
    await vi.waitFor(() => expect(dialogs()).not.toEqual([]));
    await click(() => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].at(0)!.click());
    await noDialog('按了取消');
    replies[x.guard] = () => DENIED;
    await refetch();
  });
});

describe('#634：換到另一筆就清，換回來也不會再打開', () => {
  it.each(EACH.filter((x) => x.other))('$label', async (x) => {
    await mountAt({ ...x, path: x.other! }); // 先看過另一筆：快取在，換過去時元件一路沿用
    await router.push(x.path);
    await settle();
    await run(x.before ?? []);
    await run(x.steps);
    await vi.waitFor(() => expect(dialogs(), text()).not.toEqual([]));
    await router.push(x.other!);
    await settle();
    await noDialog('換過去');
    await router.push(x.path);
    await settle();
    await noDialog('換回來');
  });
});

const caseOf = (name: string) => CASES.find((x) => x.name === name)!;
/** 進頁面、做完這些步驟，再讓某一個次要查詢被拒。 */
async function denySecondary(x: Parameters<typeof mountAt>[0], steps: Step[], url: string) {
  await mountAt(x);
  await run(steps);
  await settle();
  replies[url] = () => DENIED;
  await refetch();
}
const disabled = (id: string) => find(id)?.closest('button, .q-field')?.matches('.disabled, [disabled], .q-field--disabled') ?? false;

describe('#634：次要查詢被拒，只收掉那一塊與依賴它的送出動作', () => {
  it('群組：使用者名單被拒，成員那一區收掉；名稱照樣能存，不送成員', async () => {
    const x = caseOf('群組');
    await denySecondary({ ...x, data: { ...x.data, '/admin/groups': [groupOf(1, '業務', ['bob'])], '/admin/users': [userOf('bob', S)] } }, ['group-row-1'], '/admin/users');
    expect(text()).not.toContain(S);
    expect(find('member-bob')).toBeNull();
    const name = find('group-name') as HTMLInputElement;
    name.value = '業務二組';
    name.dispatchEvent(new Event('input'));
    await flushPromises();
    await click('group-save');
    await noDialog('存檔後');
    expect(calls.filter((c) => c.method === 'put' && c.url.startsWith('/admin/groups/1'))).toHaveLength(1);
    expect(calls.filter((c) => c.method !== 'get' && c.url.includes('members'))).toEqual([]);
  });

  it('使用者：群組名單被拒，群組欄收掉；其他資料照樣能存，原本的群組不變', async () => {
    const x = caseOf('使用者');
    await denySecondary({ ...x, data: { ...x.data, '/groups': [{ id: 1, key: 'g1', name: zh(S) }] } }, ['user-row-bob'], '/groups');
    expect(find('user-groups')).toBeNull();
    expect(text()).not.toContain(S);
    await click('user-save');
    await noDialog('存檔後');
    expect(bodyOf(sent('put', '/admin/users/bob')[0])).toMatchObject({ groupIds: [1] });
  });

  it('儀表板管理：群組名單被拒，指派那一區收掉，卡片與版面照常', async () => {
    const x = caseOf('儀表板管理');
    await denySecondary({ ...x, data: { ...x.data, '/admin/groups': [groupOf(1, S)] } }, [], '/admin/groups');
    expect(text()).not.toContain(S);
    expect(find('admin-groups')).toBeNull();
    expect(find('admin-save-assign')).toBeNull();
    expect(find('admin-add-card')).not.toBeNull();
  });

  it('積木包清單：群組名單被拒，開啟的對話框留著但不能選、不能開啟', async () => {
    const x = caseOf('積木包清單');
    const data = { ...x.data, '/apps/packages/mes/preview': { ...(x.data['/apps/packages/mes/preview'] as object), groups: [{ code: 'sales', name: zh('業務'), suggestedGroupId: null }] }, '/admin/groups': [groupOf(1, S)] };
    await denySecondary({ ...x, data }, ['app-open'], '/admin/groups');
    expect(dialogs()).toHaveLength(1);
    expect(find('open-groups-denied')).not.toBeNull();
    expect(disabled('open-confirm')).toBe(true);
    expect(find('app-close')).not.toBeNull();
  });

  it('積木包詳細：積木包名單被拒，不再顯示其他積木包的名稱，本頁照常', async () => {
    const x = caseOf('積木包詳細');
    const data = { ...x.data, '/apps': [appOf('crm', '客戶管理'), appOf('erp', S)], '/apps/crm': appOf('crm', '客戶管理', { dependents: ['erp'] }) };
    await mountAt({ ...x, data });
    await vi.waitFor(() => expect(text()).toContain(S));
    replies['/apps'] = () => DENIED;
    await refetch();
    expect(text()).not.toContain(S);
    expect(text()).toContain('客戶管理');
  });

  it('積木包詳細：群組對應被拒，調整群組的對話框收掉，恢復後不再打開；其他操作照常', async () => {
    await denySecondary(caseOf('積木包詳細'), ['group-map-adjust'], '/app-group-maps/crm');
    await noDialog('對應被拒');
    expect(find('app-close')).not.toBeNull();
    replies['/app-group-maps/crm'] = undefined;
    await refetch();
    await noDialog('恢復');
  });

  it('期間鎖定：群組名單被拒，編輯的對話框留著但不能存', async () => {
    await denySecondary({ ...caseOf('期間鎖定') }, ['period-lock-edit-g'], '/groups');
    expect(dialogs()).toHaveLength(1);
    expect(find('period-lock-options-denied')).not.toBeNull();
    expect(disabled('period-lock-save')).toBe(true);
  });

  it('已刪除的記錄：預覽被拒就收掉預覽，恢復後不再打開，清單照常', async () => {
    await denySecondary(caseOf('已刪除的記錄'), ['deleted-open-1'], '/deleted-batches/1');
    await noDialog('預覽被拒');
    expect(find('deleted-open-1')).not.toBeNull();
    replies['/deleted-batches/1'] = undefined;
    await refetch();
    await noDialog('恢復');
    await run(['deleted-open-1']);
    await vi.waitFor(() => expect(dialogs(), '恢復後自己打得開').not.toEqual([]));
  });

  it('看板移動表單：那一筆被拒就收掉，恢復後不再打開，看板照常', async () => {
    await denySecondary(LIST, [moveCard], '/records/5');
    await noDialog('那一筆被拒');
    expect(component('RecordBoardView').exists()).toBe(true);
    replies['/records/5'] = undefined;
    await refetch();
    await noDialog('恢復');
    await run([moveCard]);
    await vi.waitFor(() => expect(dialogs(), '恢復後自己打得開').not.toEqual([]));
  });

  it('單據：任務那一塊被拒就收掉，新增任務的對話框不留，其他內容照常', async () => {
    const x = caseOf('單據');
    await denySecondary(x, ['task-add'], '/records/5/tasks');
    await noDialog('任務被拒');
    expect(find('record-tasks')).toBeNull();
    expect(find('record-title')).not.toBeNull();
    replies['/records/5/tasks'] = undefined;
    await refetch();
    await noDialog('恢復');
    await run(['task-add']);
    await vi.waitFor(() => expect(dialogs()).not.toEqual([]));
  });

  it.each([['404', new HttpFail(404, {})], ['403', DENIED]])('新增單據帶入的參照：目標 %s 之後又失敗，仍不顯示先前的標題', async (_how, first) => {
    const ref = { ...field(2, 'reference', '客戶'), reference: { kind: 'module', targetKey: 't', lightUrl: '/modules/t/records/light' } };
    const shown = () => text() + [...document.querySelectorAll('input')].map((i) => i.value).join();
    await mountAt({
      load: () => import('./dynamic/FormPage.vue'), path: '/dynamic/m/new?prefill=f_2:9', route: '/dynamic/:moduleKey/new',
      data: { '/modules/m/schema': schemaOf('m', '報修單', [field(1), ref as never]), '/records/9': recordOf(9, 't', S) },
    });
    expect(shown()).toContain(S);
    for (const reply of [first, BOOM]) {
      replies['/records/9'] = () => reply;
      await refetch();
      expect(shown()).not.toContain(S);
    }
    replies['/records/9'] = undefined;
    await refetch();
    await vi.waitFor(() => expect(shown()).toContain(S));
  });
});

describe('#634：靠簽核權限看單', () => {
  it('模組 403 之後又 500，仍照簽核權限顯示，不變成載入失敗', async () => {
    const x = caseOf('單據');
    let plain: unknown = DENIED;
    const schema = (c: Call) => (c.params?.recordId === undefined ? plain : schemaOf('m', '報修單'));
    await mountAt({ ...x, data: { ...x.data, '/modules/m/schema': schema, '/records/5': { ...recordOf(5), approvalGrant: true } } });
    await vi.waitFor(() => expect(find('record-title')?.textContent).toContain('單據5'));
    plain = BOOM;
    await client.refetchQueries({ queryKey: ['schema', 'm'], exact: true });
    await settle();
    expect(find('record-title')?.textContent).toContain('單據5');
    expect(text()).not.toContain(zhTW.dynamic.loadFailed);
  });

  it('原本能讀模組、之後被收回：改用簽核看得到的那份欄位，不沿用先前整份', async () => {
    const x = caseOf('單據');
    let plain: unknown = schemaOf('m', '報修單', [field(1), field(3, 'text', S)]);
    const schema = (c: Call) => (c.params?.recordId === undefined ? plain : schemaOf('m', '報修單'));
    await mountAt({ ...x, data: { ...x.data, '/modules/m/schema': schema, '/records/5': { ...recordOf(5), approvalGrant: true, values: { f_1: '單據5', f_3: '值' } } } });
    await vi.waitFor(() => expect(text()).toContain(S));
    plain = DENIED;
    await client.refetchQueries({ queryKey: ['schema', 'm'], exact: true });
    await settle();
    await vi.waitFor(() => expect(find('record-title')?.textContent).toContain('單據5'));
    expect(text()).not.toContain(S);
  });
});

describe('#634：結果晚到，不能替已經換掉或被拒的畫面打開東西', () => {
  it('看板：拖卡片的結果在換到另一個模組之後才回來，不開移動表單', async () => {
    await mountAt(LIST);
    const late = hold(() => new HttpFail(400, { errors: { f_1: ['必填'] } }));
    replies['put /modules/m/records/5'] = replies['put /records/5'] = late.reply;
    await click(moveCard);
    expect(calls.some((c) => c.method === 'put')).toBe(true);
    await router.push(LIST.other!);
    late.release();
    await settle();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('模組清單：匯入的錯誤在被拒之後才回來，恢復後不顯示', async () => {
    const x = caseOf('模組清單');
    await mountAt(x);
    const late = hold(() => new HttpFail(400, { errors: { template: ['格式不符'] } }));
    replies['post /templates/import'] = late.reply;
    await click(pickFile('import-template-input'));
    await vi.waitFor(() => expect(sent('post', '/templates/import')).toHaveLength(1));
    replies[x.guard] = () => DENIED;
    await refetch();
    late.release();
    await flushPromises();
    replies[x.guard] = undefined;
    await refetch();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('流程設計：發布前檢查在換到另一條流程之後才回來，不開發布的對話框', async () => {
    const x = caseOf('流程設計');
    await mountAt(x);
    const late = hold(() => ({ errors: {}, warnings: [], newVersion: true, nextVersion: 2, pendingCount: 0 }));
    replies['/approval-flows/validate'] = late.reply;
    await click(() => component('DesignerToolbar').vm.$emit('publish'));
    await vi.waitFor(() => expect(calls.some((c) => c.url === '/approval-flows/validate')).toBe(true));
    await router.push(x.other!);
    late.release();
    await settle();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('積木包清單：開啟前的預覽在被拒之後才回來，恢復後不顯示', async () => {
    const x = caseOf('積木包清單');
    await mountAt(x);
    const late = hold(() => x.data['/apps/packages/mes/preview']);
    replies['/apps/packages/mes/preview'] = late.reply;
    await click('app-open');
    replies[x.guard] = () => DENIED;
    await client.refetchQueries({ queryKey: ['app-packages'] });
    await flushPromises();
    late.release();
    await flushPromises();
    replies[x.guard] = undefined;
    await refetch();
    await flushPromises();
    expect(dialogs()).toEqual([]);
  });

  it('已刪除的記錄：還原的結果在換到另一個模組之後才回來，不標到那個模組上', async () => {
    const x = caseOf('已刪除的記錄');
    await mountAt(x);
    const late = hold(() => new HttpFail(409, { message: '缺少參照' }));
    replies['post /deleted-batches/1/restore'] = late.reply;
    await click('restore-1');
    await vi.waitFor(() => expect(sent('post', '/deleted-batches/1/restore')).toHaveLength(1));
    await router.push(x.other!);
    await flushPromises();
    late.release();
    await settle();
    await flushPromises();
    expect(find('restore-blocked')).toBeNull();
  });

  it('報表：刪除的結果在換到另一份報表之後才回來，不離開正在看的那一份', async () => {
    const x = caseOf('報表');
    await mountAt(x);
    const late = hold(() => null);
    replies['delete /reports/7'] = late.reply;
    await run(['report-delete', 'delete-confirm']);
    await vi.waitFor(() => expect(sent('delete', '/reports/7')).toHaveLength(1));
    await router.push(x.other!);
    late.release();
    await settle();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe('/reports/8');
  });
});
