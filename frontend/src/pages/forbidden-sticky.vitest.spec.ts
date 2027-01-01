import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { h, type Component } from 'vue';
import { createI18n } from 'vue-i18n';
import { createMemoryHistory, createRouter, RouterView, type Router } from 'vue-router';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { noSystemPrivileges } from 'src/domain/dynamic/system-privileges';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import { boardWire, cardWire, columnWire } from 'src/presentation/tasks/board/board-fixtures';

// #630：看過內容之後收到 403，再遇到 500、503 或斷線，不能把先前載入的內容放回來；離開再回來也一樣，同一個查詢再次成功才恢復。
// 每一頁的假資料都帶「機密」兩個字，畫面上（含輸入框）出現就是內容外露。
vi.mock('src/presentation/reports/ReportChart.vue', () => ({ default: { template: '<i />' } }));

const S = '機密';
const zh = (s = S) => ({ 'zh-TW': s });
const PRIV = { read: true, add: true, edit: true, delete: true };
const ME = { userId: 'amy', displayName: 'amy', isSystemAdmin: true, designer: PRIV, permissionAdmin: true, groups: [] };
const page = (items: unknown[]) => ({ items, totalCount: items.length, currentPage: 1, pagesSize: 20, pageCount: 1 });
// 單據打不開時的說明本來就寫模組名稱（看過一次的名稱，不是單據內容），所以模組名稱不算機密
const SCHEMA = {
  key: 'm', name: zh('報修單'), titleFieldKey: 'f_1', kind: 'standalone', version: 1, permissions: { ...PRIV, printExport: false, pricing: true }, rules: [], details: [],
  blocks: [{ id: 1, label: zh('區塊'), collapsed: false, columns: 2, fields: [
    { id: 1, key: 'f_1', type: 'text', label: zh(), options: [], config: { required: false, readOnly: false, showInList: true, isFilterable: true, isSortable: true } },
  ] }],
};
const RECORD = { id: 5, moduleKey: 'm', title: S, values: { f_1: S }, ownerUserId: 'a', createdUserId: 'a', createdTime: '', modifiedUserId: 'a', modifiedTime: '', rowVersion: 'r', references: {}, hostKey: null };
const MODULE = { id: 1, key: 'm', programCode: 'P', name: zh(), status: 'Active', version: 1, blocks: [] };
const APP = {
  key: 'crm', name: zh(), kind: 'app', packageVersion: '1.0.0', formatVersion: 40, source: 'builtIn', status: 'Open', rowVersion: 'r', modules: [], dependents: [],
  unaffiliatedReferrers: [], warnings: [], integrations: [], upgrade: null, requires: { apps: [], masters: [], entities: [] },
};
const REPORT = {
  id: 7, name: zh(), ownerName: 'a', isOwner: true, sharedGroupIds: [], mainModuleKey: 'm', canExport: true,
  definition: { version: 1, mainModuleKey: 'm', child: null, columns: [], measures: [], groups: [], filters: [], primaryDateField: null, dateRange: null, sort: [], viz: 'table' },
};
const RESULT = { state: 'ok', rowMeaning: S, basisDate: '2026-11-05', dedupedNote: false, columns: [], groups: [], total: {} };
const reviewSection = { baseChanged: 0, paramsChanged: 0, runtimeFallback: 0, orphaned: 0, baseChangedKeys: [], paramsChangedKeys: [], runtimeFallbackKeys: [], orphanedKeys: [] };
const SP = noSystemPrivileges();
const INCIDENT = {
  id: 7, fingerprint: 'f', source: 'config', category: 'config', severity: 'warning', status: 'open', titleKey: 'ops.title.rulePaused', titleParams: { ruleKey: S, failures: 5 }, code: 'taskRule.autoPaused',
  occurrenceCount: 1, firstSeenUtc: '2026-11-19T01:00:00Z', lastSeenUtc: '2026-11-19T01:00:00Z', firstVersion: '1.0.0', lastVersion: '1.0.0', regression: false, reopenCount: 0, handler: 'designer', manualResolvable: false,
};
const DELETED = { id: 1, recordId: 5, title: S, alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' };

interface Case {
  name: string;
  file: string;
  load: () => Promise<{ default: Component }>;
  path: string;
  route: string;
  /** 判斷無權限的請求：這些路徑一起回 403，之後一起失敗。 */
  guard: string[];
  data: Record<string, unknown>;
  props?: Record<string, unknown>;
}
const c = (name: string, file: string, load: Case['load'], path: string, guard: string | string[], data: Record<string, unknown>, route = path, props: Record<string, unknown> = {}): Case =>
  ({ name, file, load, path, route, guard: [guard].flat(), data, props });

const DYNAMIC = { '/modules/m/schema': SCHEMA, '/records/5': RECORD, '/modules/m/views': [], '/records/5/approval': { current: null, previous: [], submitTargets: [] }, '/records/5/history': page([]), '/modules/m/records/paged': page([RECORD]) };
const FLOW = {
  key: 'po', name: zh(), toOptionId: 12, priority: 1, active: true, used: false, pendingCount: 0, moduleKey: 'm', version: 1, versionId: 3,
  definition: { shape: 'graph', stages: [], nodes: [{ id: 's', kind: 'start' }, { id: 'e', kind: 'end' }], edges: [{ id: 'e1', from: 's', to: 'e' }] },
  graph: { shape: 'graph', stages: [], nodes: [{ id: 's', kind: 'start' }, { id: 'e', kind: 'end' }], edges: [{ id: 'e1', from: 's', to: 'e' }] },
};

const CASES: Case[] = [
  c('儀表板', 'pages/dashboards/DashboardPage.vue', () => import('./dashboards/DashboardPage.vue'), '/dashboards/1', '/dashboards', {
    '/dashboards': { assigned: [{ id: 1, name: zh(), version: 1, adjusted: false, hasUpdate: false }], mine: [], sharedReports: [] },
    '/dashboards/1': { id: 1, name: zh(), kind: 'assigned', version: 1, adjusted: false, hasUpdate: false, layout: { cards: [] }, reportNames: {} },
  }, '/dashboards/:id(\\d+)?'),
  c('可用量', 'pages/dynamic/AvailabilityPage.vue', () => import('./dynamic/AvailabilityPage.vue'), '/dynamic/m/availability', '/allocations/m/availability', {
    '/allocations/m/availability': { allocationModuleKey: 'm', name: zh(), dimLabels: [zh()], rows: [], filters: [{ key: 'first', label: zh(), options: [{ value: '1', title: S }] }], totals: null },
  }, '/dynamic/:moduleKey/availability'),
  c('已刪除的記錄（清單被拒）', 'pages/dynamic/DeletedRecordsPage.vue', () => import('./dynamic/DeletedRecordsPage.vue'), '/dynamic/m/deleted', '/modules/m/deleted-batches', {
    ...DYNAMIC, '/modules/m/deleted-batches': page([{ id: 1, recordId: 5, title: S, alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' }]),
  }, '/dynamic/:moduleKey/deleted'),
  c('已刪除的記錄（模組被拒）', 'pages/dynamic/DeletedRecordsPage.vue', () => import('./dynamic/DeletedRecordsPage.vue'), '/dynamic/m/deleted', '/modules/m/schema', {
    ...DYNAMIC, '/modules/m/deleted-batches': page([{ id: 1, recordId: 5, title: S, alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' }]),
  }, '/dynamic/:moduleKey/deleted'),
  c('單據（記錄被拒）', 'pages/dynamic/DetailPage.vue', () => import('./dynamic/DetailPage.vue'), '/dynamic/m/5', '/records/5', DYNAMIC, '/dynamic/:moduleKey/:id(\\d+)'),
  c('單據（模組被拒）', 'pages/dynamic/DetailPage.vue', () => import('./dynamic/DetailPage.vue'), '/dynamic/m/5', '/modules/m/schema', DYNAMIC, '/dynamic/:moduleKey/:id(\\d+)'),
  c('編輯單據（記錄被拒）', 'pages/dynamic/FormPage.vue', () => import('./dynamic/FormPage.vue'), '/dynamic/m/5/edit', '/records/5', DYNAMIC, '/dynamic/:moduleKey/:id(\\d+)/edit'),
  c('編輯單據（模組被拒）', 'pages/dynamic/FormPage.vue', () => import('./dynamic/FormPage.vue'), '/dynamic/m/5/edit', '/modules/m/schema', DYNAMIC, '/dynamic/:moduleKey/:id(\\d+)/edit'),
  c('列表（記錄被拒）', 'pages/dynamic/ListPage.vue', () => import('./dynamic/ListPage.vue'), '/dynamic/m', '/modules/m/records/paged', DYNAMIC, '/dynamic/:moduleKey'),
  c('列表（模組被拒）', 'pages/dynamic/ListPage.vue', () => import('./dynamic/ListPage.vue'), '/dynamic/m', '/modules/m/schema', DYNAMIC, '/dynamic/:moduleKey'),
  c('列表看板', 'pages/dynamic/ListPage.vue', () => import('./dynamic/ListPage.vue'), '/dynamic/m', '/modules/m/board', {
    ...DYNAMIC,
    '/modules/m/schema': { ...SCHEMA, workflow: { statusFieldKey: 'f_2' }, blocks: [{ ...SCHEMA.blocks[0]!, fields: [...SCHEMA.blocks[0]!.fields, { ...SCHEMA.blocks[0]!.fields[0]!, id: 2, key: 'f_2', type: 'enum', label: zh('狀態') }] }] },
    '/modules/m/views': [{ id: 9, name: zh('看板'), shared: false, isOwner: true, columns: [], sort: [], isDefault: true, staleFieldIds: [], display: 'board', config: { groupBy: 2, cardFields: [] } }],
    '/modules/m/board': {
      groupBy: 2, groupByKey: 'f_2', cardFields: [], truncated: false, pageSize: 20, canEdit: true, transitions: [],
      columns: [{ key: 'a', kind: 'value', title: '新建', value: 'a', inactive: false, total: 1, cards: [{ canMove: true, record: RECORD }], droppable: true }],
    },
  }, '/dynamic/:moduleKey'),
  c('我的任務（預設看板）', 'pages/tasks/MyTasksPage.vue', () => import('./tasks/MyTasksPage.vue'), '/tasks?view=board', '/task-board/columns', {
    '/tasks': page([]), '/task-views': { mine: [], shared: [] }, '/task-board/columns': boardWire({ columns: [columnWire({ cards: [cardWire({ title: S })] })] }),
  }, '/tasks'),
  c('報表設計', 'pages/reports/ReportDesignerPage.vue', () => import('./reports/ReportDesignerPage.vue'), '/reports/7/edit', '/reports/7', {
    '/reports/7': REPORT, '/reports/catalog': [{ key: 'm', name: S }], '/reports/catalog/m': { fields: [], via: [], children: [] }, '/reports/datasets': [],
  }, '/reports/:id(\\d+)/edit'),
  c('報表清單', 'pages/reports/ReportListPage.vue', () => import('./reports/ReportListPage.vue'), '/reports', '/reports', { '/reports': [{ ...REPORT, updatedTime: '2026-11-01T00:00:00' }] }),
  c('報表', 'pages/reports/ReportViewPage.vue', () => import('./reports/ReportViewPage.vue'), '/reports/7', '/reports/7', { '/reports/7': REPORT, '/reports/7/run': RESULT }, '/reports/:id(\\d+)'),
  c('積木包詳細', 'pages/system/AppDetailPage.vue', () => import('./system/AppDetailPage.vue'), '/system/apps/crm', '/apps/crm', { '/apps/crm': APP }, '/system/apps/:key'),
  c('積木包更新', 'pages/system/AppUpgradePage.vue', () => import('./system/AppUpgradeRoute.vue'), '/system/apps/crm/upgrade', '/apps/crm/upgrade/preview', {
    '/apps/crm/upgrade/preview': { app: 'crm', name: zh(), fromVersion: '1', toVersion: '2', hasBaseline: true, token: 't', canApply: false, blockers: [], groups: [], keyConflicts: [], counts: {}, masters: [], warnings: [S], items: [] },
  }, '/system/apps/:key/upgrade'),
  c('積木包清單（目錄被拒）', 'pages/system/AppsPage.vue', () => import('./system/AppsPage.vue'), '/system/apps', '/apps/packages', {
    '/apps/packages': [{ id: 'crm', version: '1', name: zh(), source: 'imported', kind: 'app', requires: { apps: [] }, groups: [], modules: [], status: 'Open' }], '/apps': [APP],
  }),
  c('積木包清單（已開啟的被拒）', 'pages/system/AppsPage.vue', () => import('./system/AppsPage.vue'), '/system/apps', '/apps', {
    '/apps/packages': [{ id: 'crm', version: '1', name: zh(), source: 'imported', kind: 'app', requires: { apps: [] }, groups: [], modules: [], status: 'Open' }], '/apps': [APP],
  }),
  c('稽核', 'pages/system/AuditPage.vue', () => import('./system/AuditPage.vue'), '/system/audit', '/system/ops/audit', {
    '/system/ops/audit': { items: [{ id: 41, occurredUtc: '2026-11-19T02:00:00Z', actorUserId: 'a', actorName: S, actorKind: 'user', channel: 'ui', action: 'x', riskLevel: 'read', targetKind: 'channel', targetId: 's', result: 'success' }] },
  }),
  c('單據轉換', 'pages/system/ConversionsPage.vue', () => import('./system/ConversionsPage.vue'), '/system/conversions', '/conversions', {
    '/conversions': [{ key: 'q2o', name: zh(), sourceModuleKey: 'a', targetModuleKey: 'b', active: true, definition: { sourceStates: [], header: { sourceFieldId: 1, copy: [] } } }],
  }),
  c('儀表板管理', 'pages/system/DashboardsAdminPage.vue', () => import('./system/DashboardsAdminPage.vue'), '/system/dashboards', '/admin/dashboards', {
    '/admin/dashboards': [{ id: 1, name: zh(), cardCount: 0, groupIds: [], version: 1 }],
  }),
  c('外部資料來源', 'pages/system/DataFeedsPage.vue', () => import('./system/DataFeedsPage.vue'), '/system/data-feeds', '/ops/data-feeds', {
    '/ops/data-feeds': [{ key: 'k', appKey: 'a', code: 'c', provider: 'p', moduleKey: 'm', moduleName: S, enabled: true, runHour: 1, pick: 'x', lastStartedUtc: null, lastFinishedUtc: null, result: null, written: 0, skipped: 0, skipReasons: [], error: null, consecutiveFailures: 0 }],
  }),
  c('示範資料', 'pages/system/DemoDataPage.vue', () => import('./system/DemoDataPage.vue'), '/system/demo-data', '/demo-data', { '/demo-data': { state: 'conflict', conflicts: [S], done: 0, total: 0 } }),
  c('群組', 'pages/system/GroupsPage.vue', () => import('./system/GroupsPage.vue'), '/system/groups', '/admin/groups', { '/admin/groups': [{ id: 1, key: 'g', nameI18n: zh(), memberUserIds: [], systemPrivileges: SP }] }),
  c('語系', 'pages/system/LocalesPage.vue', () => import('./system/LocalesPage.vue'), '/system/locales', '/i18n/locales', {
    '/i18n/locales': { importEnabled: true, packMaxBytes: 100, defaultTemplateSource: 'zh-TW', defaultTemplateReference: 'en-US', locales: [{
      code: 'th', nativeName: S, origin: 'builtin', enabled: true, isDefault: false, required: false, overrides: { ui: 0, server: 0 }, current: null, hasPrevious: false, fallbackCode: null,
      completeness: { ui: { have: 1, total: 1 }, server: { have: 1, total: 1 }, topMissing: [] }, review: { ui: reviewSection, server: reviewSection }, builtFor: null }] },
  }),
  c('寄信設定', 'pages/system/MailSettingsPage.vue', () => import('./system/MailSettingsPage.vue'), '/system/mail', '/system/mail-settings', {
    '/system/mail-settings': { host: S, port: 587, security: 'startTls', userName: S, hasPassword: true, passwordUnreadable: false, fromAddress: 'ops@example.com', configured: true, editable: true, version: '1' },
  }),
  c('帳號信寄送紀錄', 'presentation/ops/MailOutboxSection.vue', () => import('src/presentation/ops/MailOutboxSection.vue'), '/outbox', '/system/mail-outbox', {
    '/system/mail-outbox': {
      items: [{ id: 1, createdUtc: '2026-11-24T01:00:00Z', kind: 'emailVerify', userId: 'floor02', toAddress: S, status: 'sent', attempts: 1 }],
      total: 120, page: 1, pageSize: 50, publicUrlMissing: false, demoInbox: false,
    },
  }),
  c('組織', 'pages/system/OrganizationPage.vue', () => import('./system/OrganizationPage.vue'), '/system/organization', '/departments/people', {
    '/departments': [{ id: 1, code: 'x', name: zh('業務部'), parentId: null, managerUserId: 'bob', sortOrder: 0, active: true, memberUserIds: [] }],
    '/departments/people': [{ userId: 'bob', displayName: S, isActive: true }],
  }),
  c('期間鎖定', 'pages/system/PeriodLocksPage.vue', () => import('./system/PeriodLocksPage.vue'), '/system/period-locks', '/period-locks', {
    '/period-locks': { canDefine: true, today: '2026-11-01', maxGroups: 5, groups: [{ code: 'g', name: zh(), fromApp: false, lockedThrough: null, members: [], recentHistory: [], canLock: true, canUnlock: false }] },
  }),
  c('系統政策', 'pages/system/PoliciesPage.vue', () => import('./system/PoliciesPage.vue'), '/a', '/system/policies', {
    '/system/policies': [{ code: 'locale.siteName', category: 'locale', kind: 'text', scope: 'system', value: S, factory: '', effective: S }],
  }),
  c('計畫與排程', 'pages/system/PlansPage.vue', () => import('./system/PlansPage.vue'), '/system/plans', '/plans/settings', {
    '/plans/settings': { users: [], plans: [{ key: 'p', appName: S, name: S, appOpen: true, schedulable: false, active: false }] },
  }),
  c('使用者', 'pages/system/UsersPage.vue', () => import('./system/UsersPage.vue'), '/system/users', '/admin/users', {
    '/admin/users': [{ userId: 'bob', displayName: S, isActive: true, isSystemAdmin: false, isDemoAccount: false, isLocked: false, groupIds: [], systemPrivileges: SP, effectiveSystemPrivileges: SP, systemPrivilegeSources: [] }],
  }),
  c('工作行事曆', 'pages/system/WorkCalendarPage.vue', () => import('./system/WorkCalendarPage.vue'), '/system/work-calendar', '/work-calendar', {
    '/work-calendar': { schedules: [], days: [{ date: '2026-11-05', kind: 'holiday', name: zh() }], maxBreaks: 3, today: '2026-11-01', weekStart: 'monday' },
  }),
  c('流程設計', 'pages/system/dynamic-modules/FlowDesignerPage.vue', () => import('./system/dynamic-modules/FlowDesignerPage.vue'), '/d/m/po', '/approval-flows/po', {
    '/modules/m': MODULE, '/modules/m/workflow': { statusFieldId: 5, initialOptionId: 11, states: [], transitions: [] }, '/approval-flows/po': FLOW, '/approval-flows': [FLOW],
  }, '/d/:moduleKey/:flowKey'),
  c('模組設計', 'pages/system/dynamic-modules/ModuleEditorPage.vue', () => import('./system/dynamic-modules/ModuleEditorPage.vue'), '/m/m', '/modules/m', { '/modules/m': MODULE }, '/m/:moduleKey'),
  c('模組清單', 'pages/system/dynamic-modules/ModuleListPage.vue', () => import('./system/dynamic-modules/ModuleListPage.vue'), '/system/dynamic-modules', '/modules', { '/modules': [{ ...MODULE, section: zh('區') }] }),
  c('維運告警通道', 'presentation/ops/OpsChannelTab.vue', () => import('src/presentation/ops/OpsChannelTab.vue'), '/channel', '/system/ops/channels/smtp', {
    '/system/ops/channels/smtp': { enabled: true, toAddresses: [`${S}@example.com`], mailLocale: { value: null, factory: 'zh-TW', options: ['zh-TW'] }, consecutiveFailures: 0, editable: true, mailConfigured: true, lastError: S },
  }),
  c('維運健康檢查', 'presentation/ops/OpsHealthTab.vue', () => import('src/presentation/ops/OpsHealthTab.vue'), '/health', '/system/ops/health-checks', {
    '/system/ops/health-checks': [{ code: S, category: 'database', runner: 'web', unit: 'percent', direction: 'higherIsWorse', applicable: true, canDisable: true, enabled: { value: null, factory: true }, intervalMinutes: { value: null, factory: 5 }, state: { status: 'ok' } }],
  }),
  c('維運事件', 'presentation/ops/OpsIncidentsTab.vue', () => import('src/presentation/ops/OpsIncidentsTab.vue'), '/incidents', '/system/ops/incidents', {
    '/system/ops/incidents': { items: [INCIDENT], nextCursor: 'c2' },
  }, '/incidents', { incidentId: null }),
  c('維運備份', 'presentation/ops/OpsBackupTab.vue', () => import('src/presentation/ops/OpsBackupTab.vue'), '/backup', '/system/ops/backups', {
    '/system/ops/backups': {
      configured: true, locationValid: true, locationStatus: 'ok', isolated: true, edition: 'OnPrem', storeKind: 'local', displayLocation: S, locationId: 'a', canDelete: true, includesKeys: false,
      schedule: { hour: 2, offsetMinutes: 480 }, retentionCount: 7, manualRetentionDays: 7, manualAllowed: true, nextCursor: 2,
      runs: [{ id: 3, runKey: 'k', trigger: 'manual', requestedUserId: S, locationId: 'a', status: 'succeeded', queuedUtc: '2026-11-22T00:00:00Z' }],
    },
  }),
];

/** 出錯就整頁換成錯誤畫面的頁：改之前就不會外露。 */
const FAILS_CLOSED = [
  'pages/dashboards/DashboardPage.vue',
  'pages/dynamic/DetailPage.vue',
  'pages/dynamic/FormPage.vue',
  'pages/reports/ReportDesignerPage.vue',
  'pages/reports/ReportListPage.vue',
  'pages/reports/ReportViewPage.vue',
  'pages/system/AppUpgradePage.vue',
  'pages/system/ConversionsPage.vue',
  'pages/system/DataFeedsPage.vue',
  'pages/system/PeriodLocksPage.vue',
  'pages/system/PlansPage.vue',
  'pages/system/WorkCalendarPage.vue',
  'pages/system/dynamic-modules/FlowDesignerPage.vue',
  'pages/system/dynamic-modules/ModuleEditorPage.vue',
];

const DENIED = new HttpFail(403, { message: '沒有權限' });
const LATER: [string, () => unknown][] = [
  ['500', () => new HttpFail(500, { message: 'boom' })],
  ['400', () => new HttpFail(400, { title: '條件不合' })],
  ['404', () => new HttpFail(404, { message: '找不到' })],
  ['503', () => new HttpFail(503, { code: 'databaseUnavailable' })],
  ['斷線', () => Promise.reject({ code: 'ERR_NETWORK', message: 'Network Error', config: {} })],
];

let reply: (() => unknown) | undefined;
let wrapper: ReturnType<typeof mount> | undefined;
let client: QueryClient;
let router: Router;
let calls: Call[];
let unknownUrls: string[];

const find = (id: string) => document.body.querySelector<HTMLElement>(`[data-testid="${id}"]`);
/** 畫面上第一處機密內容（連前後文），沒有就是空字串。 */
const exposed = () => {
  const inputs = [...document.body.querySelectorAll<HTMLInputElement | HTMLTextAreaElement>('input, textarea')].map((e) => e.value);
  return [document.body.textContent ?? '', ...inputs].map((t) => new RegExp(`.{0,40}${S}.{0,20}`, 's').exec(t)?.[0] ?? '').find((t) => t) ?? '';
};
async function settle() {
  await vi.waitFor(() => expect(client.isFetching()).toBe(0));
  await flushPromises();
}
function mountPage() {
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession('amy');
  wrapper = mount({ render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(RouterView))) }, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify } }], pinia, router,
        createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } }), [VueQueryPlugin, { queryClient: client }]],
      stubs: { DesignerCanvas: true },
    },
  });
}
async function open(x: Case, gcTime?: number) {
  reply = undefined;
  unknownUrls = [];
  client = new QueryClient({ defaultOptions: { queries: { retry: false, retryDelay: 0, ...(gcTime !== undefined && { gcTime }) } } });
  calls = mockHttp((call) => {
    if (reply && x.guard.includes(call.url)) return reply();
    if (call.url in x.data) { const v = x.data[call.url]; return typeof v === 'function' ? v(call) : v; }
    if (call.url === '/me') return ME;
    unknownUrls.push(call.url);
    return [];
  });
  router = createRouter({ history: createMemoryHistory(), routes: [
    { path: x.route, component: (await x.load()).default, ...(x.props && { props: x.props }) }, { path: '/away', component: { render: () => null } }, { path: '/:p(.*)*', component: { render: () => null } },
  ] });
  await router.push(x.path);
  mountPage();
  await settle();
  await vi.waitFor(() => expect(exposed(), `畫面要先有內容；沒給假資料的請求：${unknownUrls.join(' ')}；畫面：${document.body.textContent}`).not.toBe(''));
}
/** 所有查詢重抓一次（輪詢、存檔後重抓、切回分頁都會走到），判斷無權限的那個照 `next` 回。 */
async function refetch(next?: () => unknown) {
  reply = next;
  await client.refetchQueries();
  await settle();
}
const sentTo = (urls: string[]) => calls.filter((x) => urls.includes(x.url)).length;
/** 之後送到 `urls` 的請求先停著，`release` 才照 `next` 回。 */
function hold(next: () => unknown) {
  let release!: () => void;
  const gate = new Promise<void>((resolve) => { release = resolve; });
  return { reply: () => gate.then(next), release };
}
/** 沒有內容；會外露而改過的頁還要維持「無權限」，不能換成空清單或載入失敗。 */
function expectHidden(x: Case, when: string) {
  expect(exposed(), when).toBe('');
  if (!FAILS_CLOSED.includes(x.file)) expect(find('forbidden'), `${when}：維持無權限`).not.toBeNull();
}

beforeEach(() => {
  window.innerWidth = 1366;
  vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });
  localStorage.clear();
});
afterEach(() => {
  try { wrapper?.unmount(); } catch { /* 已卸載 */ }
  wrapper = undefined;
  document.body.innerHTML = '';
});

describe('#630：403 之後再失敗，不重新顯示先前的內容', () => {
  it.each(CASES.flatMap((x) => LATER.map(([how, later]) => ({ ...x, how, later }))))('$name：403 之後 $how', async (x) => {
    await open(x);
    await refetch(() => DENIED);
    expectHidden(x, '收到 403');
    await refetch(x.later);
    expectHidden(x, '403 之後又失敗');
    await router.push('/away');
    await flushPromises();
    const held = hold(x.later);
    reply = held.reply;
    const before = sentTo(x.guard);
    await router.push(x.path);
    await vi.waitFor(() => expect(sentTo(x.guard), '回來會重抓').toBeGreaterThan(before));
    expect(client.isFetching()).toBeGreaterThan(0);
    expectHidden(x, '離開再回來，還在重抓');
    held.release();
    await settle();
    expectHidden(x, '離開再回來，重抓失敗');
    const failed = sentTo(x.guard);
    await refetch();
    expect(sentTo(x.guard)).toBeGreaterThan(failed);
    await vi.waitFor(() => expect(exposed(), '同一個查詢成功就恢復').not.toBe(''));
    expect(find('forbidden')).toBeNull();
  });

  it.each(CASES.filter((x) => !FAILS_CLOSED.includes(x.file)))('$name：被拒後離開，快取已經回收才回來，讀取失敗仍是無權限', async (x) => {
    await open(x, 5);
    const guarded = client.getQueryCache().getAll().filter((q) => q.gcTime === 5).map((q) => q.queryHash);
    expect(guarded.length).toBeGreaterThan(0);
    await refetch(() => DENIED);
    await router.push('/away');
    await vi.waitFor(() => expect(guarded.filter((hash) => client.getQueryCache().get(hash)), '快取都回收了').toEqual([]));
    const held = hold(LATER[0]![1]);
    reply = held.reply;
    const before = sentTo(x.guard);
    await router.push(x.path);
    await vi.waitFor(() => expect(sentTo(x.guard)).toBeGreaterThan(before));
    expectHidden(x, '還在重抓');
    held.release();
    await settle();
    expectHidden(x, '重抓失敗');
  });

  const byName = (name: string) => CASES.find((x) => x.name === name)!;
  const other = (x: Case, path: string, data: Record<string, unknown>): Case => ({ ...x, data: { ...x.data, ...data }, path: x.path, route: x.route, name: path });

  // 換到另一筆、另一個模組時元件會沿用：不能把上一個的無權限帶過去，也不能在新的還沒回來前顯示上一個的內容
  it.each([
    ['積木包詳細', '/system/apps/erp', { '/apps/erp': { ...APP, key: 'erp', name: zh('進銷存') } }, '進銷存'],
    ['可用量', '/dynamic/n/availability', { '/allocations/n/availability': { allocationModuleKey: 'n', name: zh('預留'), dimLabels: [], rows: [], filters: [], totals: null } }, '預留'],
    ['已刪除的記錄（清單被拒）', '/dynamic/n/deleted', { '/modules/n/schema': { ...SCHEMA, key: 'n', name: zh('保養單') }, '/modules/n/deleted-batches': page([]) }, '保養單'],
    ['已刪除的記錄（模組被拒）', '/dynamic/n/deleted', { '/modules/n/schema': { ...SCHEMA, key: 'n', name: zh('保養單') }, '/modules/n/deleted-batches': page([]) }, '保養單'],
    ['列表（記錄被拒）', '/dynamic/n', { '/modules/n/schema': { ...SCHEMA, key: 'n', name: zh('保養單'), blocks: [] }, '/modules/n/views': [], '/modules/n/records/paged': page([]) }, '保養單'],
    ['列表（模組被拒）', '/dynamic/n', { '/modules/n/schema': { ...SCHEMA, key: 'n', name: zh('保養單'), blocks: [] }, '/modules/n/views': [], '/modules/n/records/paged': page([]) }, '保養單'],
  ] as [string, string, Record<string, unknown>, string][])('%s被拒後切到 %s：照新的結果顯示；切回來還是無權限', async (name, path, data, title) => {
    let release = () => {};
    const gate = new Promise<void>((resolve) => { release = resolve; });
    const held = Object.fromEntries(Object.entries(data).map(([url, v]) => [url, () => gate.then(() => v)]));
    const x = other(byName(name), path, held);
    await open(x);
    await refetch(() => DENIED);
    await refetch(LATER[0]![1]);
    await router.push(path);
    await flushPromises();
    expect(exposed(), '新的還沒回來').toBe('');
    release();
    await settle();
    await vi.waitFor(() => expect(document.body.textContent).toContain(title));
    expect(find('forbidden')).toBeNull();
    expect(exposed(), '新的已經回來').toBe('');
    await router.push(x.path);
    await settle();
    expectHidden(x, '切回被拒的那一個');
  });

  // 權限不分頁碼與篩選：換到某一頁、某個篩選被拒，離開再回來是原本那一頁，也不能拿先前快取的內容出來
  const clickPage = (id: string, label: string) => [...find(id)!.querySelectorAll('button')].find((b) => b.textContent === label)!.click();
  const many = (items: unknown[]) => ({ ...page(items), totalCount: 45, pageCount: 3 });
  interface Switching { name: string; path?: string; data: (first: (call: Call) => boolean) => Record<string, unknown>; first: (call: Call) => boolean; go: () => void }
  const SWITCHING: Switching[] = [
    {
      name: '稽核', path: '/system/audit?targetId=1', first: (call) => call.params?.targetId === '1', data: () => ({}),
      go: () => [...find('audit-target-filter')!.querySelectorAll('button')].at(-1)!.click(),
    },
    {
      name: '已刪除的記錄（清單被拒）', first: (call) => call.params?.currentPage === 1, data: () => ({ '/modules/m/deleted-batches': many([DELETED]) }),
      go: () => clickPage('deleted-pagination', '2'),
    },
    {
      name: '可用量', first: (call) => !call.params?.first, data: () => ({}),
      go: () => wrapper!.findAllComponents(quasar.QSelect).find((w) => (w.props('options') as { value: string }[])[0]?.value === '1')!.vm.$emit('update:modelValue', '1'),
    },
    {
      name: '列表（記錄被拒）', first: (call) => call.params?.currentPage === 1, data: () => ({ '/modules/m/records/paged': many([RECORD]) }),
      go: () => [...document.body.querySelectorAll<HTMLButtonElement>('.q-table__bottom button')].find((b) => b.textContent?.includes('chevron_right'))!.click(),
    },
  ];
  /** 打開第一頁；之後送到這份清單的請求由 `firstGets`、`otherGets` 決定怎麼回。 */
  async function openSwitching(k: Switching) {
    const base = byName(k.name);
    const url = base.guard[0]!;
    const answers: { first?: () => unknown; other?: () => unknown } = {};
    const x: Case = { ...base, path: k.path ?? base.path, data: { ...base.data, ...k.data(k.first) } };
    const ok = x.data[url];
    x.data = { ...x.data, [url]: (call: Call) => (k.first(call) ? answers.first : answers.other)?.() ?? ok };
    await open(x);
    const sent = (first: boolean) => calls.filter((call) => call.url === url && k.first(call) === first).length;
    /** 換過去，等請求真的送出。 */
    const go = async () => { k.go(); await vi.waitFor(() => expect(sent(false)).toBeGreaterThan(0)); };
    return { x, answers, sent, go };
  }

  it.each(SWITCHING)('$name：換頁或換篩選後被拒，離開再回到第一頁也不顯示先前的快取', async (k) => {
    const { x, answers, go, sent } = await openSwitching(k);
    answers.other = () => DENIED;
    await go();
    await settle();
    expectHidden(x, '另一頁被拒');
    await router.push('/away');
    await flushPromises();
    const held = hold(LATER[0]![1]);
    answers.first = held.reply;
    const before = sent(true);
    await router.push(x.path);
    await vi.waitFor(() => expect(sent(true)).toBeGreaterThan(before));
    expectHidden(x, '離開再回來，還在重抓');
    held.release();
    await settle();
    expectHidden(x, '離開再回來，重抓失敗');
  });

  it.each(SWITCHING)('$name：第一頁的請求還在路上就換頁，以較晚送出的為準', async (k) => {
    for (const deny of ['新的被拒、舊的晚到成功', '新的成功、舊的晚到 403'] as const) {
      const { x, answers, go } = await openSwitching(k);
      const older = hold(() => (deny === '新的被拒、舊的晚到成功' ? undefined : DENIED));
      answers.first = older.reply;
      void client.refetchQueries({ type: 'active' });
      await flushPromises();
      if (deny === '新的被拒、舊的晚到成功') answers.other = () => DENIED;
      await go();
      await flushPromises();
      older.release();
      await settle();
      if (deny === '新的被拒、舊的晚到成功') expectHidden(x, deny);
      else {
        expect(find('forbidden'), deny).toBeNull();
        expect(exposed(), deny).not.toBe('');
      }
      wrapper!.unmount();
      document.body.innerHTML = '';
    }
  });

  it.each(SWITCHING.filter((k) => k.name !== '稽核'))('$name：同一份清單換頁或換篩選時先墊舊的，墊著的期間來源被拒就立刻收掉', async (k) => {
    const { x, answers, go } = await openSwitching(k);
    const older = hold(() => DENIED);
    answers.first = older.reply;
    answers.other = () => new Promise(() => {});
    void client.refetchQueries({ type: 'active' });
    await flushPromises();
    await go();
    await flushPromises();
    expect(exposed(), '同一份清單照舊墊著').not.toBe('');
    older.release();
    await vi.waitFor(() => expect(find('forbidden')).not.toBeNull());
    expect(client.isFetching(), '新的還沒回來').toBeGreaterThan(0);
    expectHidden(x, '墊著的來源被拒');
  });

  it('可用量：換到另一份報表時不拿上一份墊著；上一份晚到的 403 不鎖新的', async () => {
    const x = byName('可用量');
    const next = hold(() => ({ allocationModuleKey: 'n', name: zh('預留'), dimLabels: [], rows: [], filters: [], totals: null }));
    await open({ ...x, data: { ...x.data, '/allocations/n/availability': next.reply } });
    const older = hold(() => DENIED);
    reply = older.reply;
    void client.refetchQueries({ type: 'active' });
    await flushPromises();
    await router.push('/dynamic/n/availability');
    await vi.waitFor(() => expect(sentTo(['/allocations/n/availability'])).toBe(1));
    expect(exposed(), '新的還沒回來').toBe('');
    older.release();
    await flushPromises();
    expect(exposed(), '上一份才被拒').toBe('');
    next.release();
    await settle();
    await vi.waitFor(() => expect(document.body.textContent).toContain('預留'));
    expect(find('forbidden')).toBeNull();
  });

  describe('看板', () => {
    const BOARD = '/modules/m/board';
    const MORE = `${BOARD}/columns/a/page`;
    const card = (id: number) => ({ canMove: true, record: { ...RECORD, id, title: `${S}${id}`, values: { f_1: `${S}${id}` } } });
    const withMore: Case = (() => {
      const x = byName('列表看板');
      const board = x.data[BOARD] as { columns: Record<string, unknown>[] };
      return { ...x, data: { ...x.data, [BOARD]: { ...board, columns: [{ ...board.columns[0]!, total: 2, next: 'n1' }] } } };
    })();

    it.each(LATER)('載入更多被拒就整份收掉，之後 %s 也不放回來；看板再次讀取成功才恢復', async (_how, later) => {
      let more: unknown = DENIED;
      await open({ ...withMore, data: { ...withMore.data, [MORE]: () => more } });
      find('record-board-load-more-a')!.click();
      await vi.waitFor(() => expect(sentTo([MORE])).toBe(1));
      await flushPromises();
      expectHidden(withMore, '載入更多被拒');
      await refetch(later);
      expectHidden(withMore, '之後又失敗');
      more = { key: 'a', total: 2, cards: [card(6)] };
      await refetch();
      await vi.waitFor(() => expect(exposed()).not.toBe(''));
      find('record-board-load-more-a')!.click();
      await vi.waitFor(() => expect(document.body.textContent).toContain(`${S}6`));
    });

    it('載入更多還在路上時看板重新讀取成功，晚到的 403 不鎖', async () => {
      const late = hold(() => DENIED);
      await open({ ...withMore, data: { ...withMore.data, [MORE]: late.reply } });
      find('record-board-load-more-a')!.click();
      await vi.waitFor(() => expect(sentTo([MORE])).toBe(1));
      await refetch();
      late.release();
      await flushPromises();
      expect(find('forbidden')).toBeNull();
      expect(exposed()).not.toBe('');
    });

    it.each([['被拒過', true], ['沒被拒', false]])('換到另一個也是看板的模組（上一個%s）：新的還沒回來時不顯示上一個的卡片', async (_n, denied) => {
      const held = hold(() => ({ ...(withMore.data[BOARD] as object), columns: [] }));
      const more = hold(() => DENIED);
      await open({ ...withMore, data: {
        ...withMore.data, [MORE]: more.reply, '/modules/n/board': held.reply,
        '/modules/n/schema': { ...(withMore.data['/modules/m/schema'] as object), key: 'n', name: zh('保養單') }, '/modules/n/views': withMore.data['/modules/m/views'],
      } });
      if (denied) await refetch(() => DENIED);
      else {
        find('record-board-load-more-a')!.click();
        await vi.waitFor(() => expect(sentTo([MORE])).toBe(1));
      }
      await router.push('/dynamic/n');
      await vi.waitFor(() => expect(sentTo(['/modules/n/board'])).toBe(1));
      // 檢視名稱本身帶標記，只看卡片
      expect(document.body.querySelector('[data-testid^="record-board-"]'), '新的還沒回來').toBeNull();
      more.release();
      await flushPromises();
      expect(find('forbidden'), '上一個模組晚到的 403 不鎖新的').toBeNull();
      held.release();
      await settle();
      expect(document.body.textContent).not.toContain(RECORD.title + '5');
      expect(find('forbidden')).toBeNull();
    });
  });

  it.each([
    ['維運事件', 'incident-more', (call: Call) => !!call.params?.cursor], ['維運備份', 'backup-load-more', (call: Call) => !!call.params?.cursor],
  ] as [string, string, (call: Call) => boolean][])('%s：載入更多被拒就整個分頁收掉，之後失敗也不放回來', async (name, button, isMore) => {
    const x = byName(name);
    const url = x.guard[0]!;
    const first = x.data[url];
    await open({ ...x, data: { [url]: (call: Call) => (isMore(call) ? DENIED : first) } });
    find(button)!.click();
    await vi.waitFor(() => expect(calls.filter(isMore)).toHaveLength(1));
    await flushPromises();
    expectHidden(x, '載入更多被拒');
    await refetch(LATER[0]![1]);
    expectHidden(x, '之後又失敗');
    await refetch();
    await vi.waitFor(() => expect(exposed()).not.toBe(''));
  });

  it('已刪除的記錄：還原被擋的說明帶著記錄標題，403 之後再失敗不放回來', async () => {
    const x = byName('已刪除的記錄（清單被拒）');
    await open({ ...x, data: { ...x.data, '/deleted-batches/1/restore': new HttpFail(409, { message: '缺少參照' }), '/deleted-batches/1': { batch: DELETED, record: RECORD } } });
    document.body.querySelector<HTMLElement>('[data-testid^="restore-1"], [data-testid="deleted-restore-1"]')!.click();
    await settle();
    await vi.waitFor(() => expect(find('restore-blocked')?.textContent).toContain(S));
    await refetch(() => DENIED);
    expectHidden(x, '收到 403');
    await refetch(LATER[0]![1]);
    expectHidden(x, '403 之後又失敗');
  });

  it.each(LATER.filter(([how]) => how !== '404'))('新增單據帶入的參照：目標被拒後再 %s，不重新顯示目標的標題', async (_how, later) => {
    const refField = { ...SCHEMA.blocks[0]!.fields[0]!, id: 2, key: 'f_2', type: 'reference', label: zh('客戶'), reference: { kind: 'module', targetKey: 't', lightUrl: '/modules/t/records/light' } };
    const schema = { ...SCHEMA, blocks: [{ ...SCHEMA.blocks[0]!, fields: [{ ...SCHEMA.blocks[0]!.fields[0]!, label: zh('標題') }, refField] }] };
    await open({
      name: '', file: '', load: () => import('./dynamic/FormPage.vue'), path: '/dynamic/m/new?prefill=f_2:9', route: '/dynamic/:moduleKey/new', guard: ['/records/9'],
      data: { '/modules/m/schema': schema, '/records/9': { ...RECORD, id: 9, moduleKey: 't' } },
    });
    await refetch(() => DENIED);
    expect(exposed(), '收到 403').toBe('');
    await refetch(later);
    expect(exposed(), '403 之後又失敗').toBe('');
    await refetch();
    await vi.waitFor(() => expect(exposed(), '目標再次讀到就恢復').not.toBe(''));
  });

  describe('簽核中心', () => {
    const ITEM = {
      taskId: 1, instanceId: 1, recordId: 5, moduleKey: 'm', moduleName: zh('報修單'), titleSnapshot: S, stageName: null, initiatorUserId: 'a', initiatorName: 'a',
      submittedTime: '2026-11-01T00:00:00', dueTime: null, overdue: false, moduleClosed: false, status: 'pending',
    };
    /** 「全部」分頁有沒有資格由探測請求（一筆一頁）決定，清單是另一個請求。 */
    async function openAll() {
      let probe: (() => unknown) | undefined;
      let list: (() => unknown) | undefined;
      let second: (() => unknown) | undefined;
      let todo: (() => unknown) | undefined;
      await open({
        name: '', file: '', load: () => import('./approvals/ApprovalCenterPage.vue'), path: '/approvals?tab=all', route: '/approvals', guard: [],
        data: { '/approval-tasks': (call: Call) => {
          const { box, pagesSize, module, currentPage } = call.params as { box: string; pagesSize: number; module?: string; currentPage: number };
          if (box !== 'all') return todo?.() ?? page([]);
          if (pagesSize === 1) return probe?.() ?? page([ITEM]);
          if (module === 'other') return new Promise(() => {});
          return (currentPage === 1 ? list : second)?.() ?? { ...page([ITEM]), totalCount: 45, pageCount: 3 };
        } },
      });
      return { failProbe: (f?: () => unknown) => { probe = f; }, failList: (f?: () => unknown) => { list = f; }, failSecond: (f?: () => unknown) => { second = f; }, holdTodo: () => { todo = () => new Promise(() => {}); } };
    }

    it.each(LATER)('「全部」的資格被收回後再 %s：分頁不回來，內容也不顯示；探測成功才恢復', async (_how, later) => {
      const { failProbe } = await openAll();
      failProbe(() => DENIED);
      await refetch();
      expect(find('approval-tab-all')).toBeNull();
      expect(exposed(), '收到 403').toBe('');
      failProbe(later);
      await refetch();
      expect(find('approval-tab-all')).toBeNull();
      expect(exposed(), '403 之後又失敗').toBe('');
      failProbe();
      await refetch();
      await vi.waitFor(() => expect(exposed()).not.toBe(''));
    });

    it.each(LATER)('清單被拒後再 %s：不顯示先前的清單', async (_how, later) => {
      const { failList } = await openAll();
      failList(() => DENIED);
      await refetch();
      expect(exposed(), '收到 403').toBe('');
      failList(later);
      await refetch();
      expect(exposed(), '403 之後又失敗').toBe('');
      failList();
      await refetch();
      await vi.waitFor(() => expect(exposed()).not.toBe(''));
    });

    const listCalls = (p: number) => calls.filter((call) => call.url === '/approval-tasks' && call.params?.box === 'all' && call.params.pagesSize !== 1 && call.params.currentPage === p).length;
    const pager = () => find('approval-pagination');

    it('第一頁重抓被拒：頁數也收掉', async () => {
      const { failList } = await openAll();
      expect(pager()).not.toBeNull();
      failList(() => DENIED);
      await refetch();
      expect(pager()).toBeNull();
      failList(LATER[0]![1]);
      await refetch();
      expect(pager()).toBeNull();
    });

    it('換到第二頁被拒：不自動跳回第一頁、不顯示第一頁的內容與頁數；第二頁再次成功才恢復', async () => {
      const { failSecond } = await openAll();
      failSecond(() => DENIED);
      const before = listCalls(1);
      clickPage('approval-pagination', '2');
      await vi.waitFor(() => expect(listCalls(2)).toBe(1));
      await settle();
      expect(exposed(), '第二頁被拒').toBe('');
      expect(pager()).toBeNull();
      failSecond(LATER[0]![1]);
      await client.refetchQueries({ type: 'active' });
      await settle();
      expect(exposed(), '之後又失敗').toBe('');
      expect(pager()).toBeNull();
      expect(listCalls(1), '沒有回頭去讀第一頁').toBe(before);
      failSecond();
      await client.refetchQueries({ type: 'active' });
      await settle();
      await vi.waitFor(() => expect(exposed()).not.toBe(''));
      expect(pager()).not.toBeNull();
    });

    it('第一頁的請求還在路上就換到第二頁：以較晚送出的為準', async () => {
      const { failList, failSecond } = await openAll();
      const older = hold(() => undefined);
      failList(older.reply);
      void client.refetchQueries({ type: 'active' });
      await flushPromises();
      failSecond(() => DENIED);
      clickPage('approval-pagination', '2');
      await vi.waitFor(() => expect(listCalls(2)).toBe(1));
      await flushPromises();
      older.release();
      await settle();
      expect(exposed()).toBe('');
      expect(pager()).toBeNull();
    });

    it.each([['被拒過', true], ['沒被拒', false]])('改篩選（原本的清單%s）：新的還沒回來前，不拿原本的清單墊著', async (_n, denied) => {
      const { failList } = await openAll();
      if (denied) {
        failList(() => DENIED);
        await refetch();
      }
      await router.push('/approvals?tab=all&module=other');
      await flushPromises();
      expect(client.isFetching()).toBeGreaterThan(0);
      expect(exposed()).toBe('');
      expect(pager()).toBeNull();
    });

    it('「全部」的資格被收回、自動切到待簽核而待簽核還沒回來：不拿「全部」的清單墊著', async () => {
      const { failProbe, holdTodo } = await openAll();
      holdTodo();
      failProbe(() => DENIED);
      await client.refetchQueries({ queryKey: ['approval-inbox', 'all-probe'] });
      await vi.waitFor(() => expect(calls.some((call) => call.params?.box === 'todo')).toBe(true));
      expect(find('approval-tab-all')).toBeNull();
      expect(exposed()).toBe('');
      expect(pager()).toBeNull();
    });
  });

  it.each(LATER)('維運事件詳細：被拒後標題與內容都收掉，之後 %s 也不放回來', async (_how, later) => {
    const url = '/system/ops/incidents/7';
    const x: Case = {
      name: '', file: '', load: () => import('src/presentation/ops/IncidentDetailDialog.vue'), path: '/incident', route: '/incident', guard: [url], props: { incidentId: 7 },
      data: { [url]: { ...INCIDENT, normalizedMessage: S, samples: [], history: [], historyTruncated: false } },
    };
    await open(x);
    await refetch(() => DENIED);
    expect(exposed(), '收到 403').toBe('');
    await refetch(later);
    expect(exposed(), '403 之後又失敗').toBe('');
    await refetch();
    await vi.waitFor(() => expect(exposed()).not.toBe(''));
  });

  it('每一個用查詢錯誤判斷無權限的畫面都在上面的清單裡', () => {
    const sources = import.meta.glob<string>('/src/**/*.vue', { query: '?raw', import: 'default', eager: true });
    const files = Object.entries(sources).filter(([, text]) => text.includes('<ForbiddenNotice') && /isForbidden\(|\.forbidden\b/.test(text)).map(([path]) => path.replace('/src/', ''));
    // 維運頁自己的測試（OpsPage.vitest.spec.ts，#624）已經涵蓋
    const covered = new Set(CASES.map((x) => x.file));
    expect(files.filter((f) => !covered.has(f))).toEqual(['pages/system/OpsPage.vue']);
  });
});
