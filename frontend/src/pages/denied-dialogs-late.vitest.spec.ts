import { flushPromises } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { defineComponent, h } from 'vue';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { taskDetailWire, taskWire } from 'src/presentation/dynamic/tasks/task-fixtures';
import { boardWire, cardWire, columnWire, viewDetailWire, viewSummaryWire } from 'src/presentation/tasks/board/board-fixtures';
import { endSessionNotices } from 'src/stores/session-notices';
import { HttpFail } from 'src/test-utils/mock-http';
import {
  appOf, calls, caseOf, click, component, fail, field, find, flowOf, groupOf, hold, moduleOf, mountAt, page, recordOf, recover, replies, reportOf, router, run, S, schemaOf, settle, tabModule, TASK_RULE, text, userOf, zh, wrapper, type Step,
} from './denied-dialogs-fixtures';
import { cancel, GONE, input, notices, RECORD, SUBMIT, TASKS, withData, type Page } from './denied-dialogs-steps';

// #634 第三輪（必修 5、6）：結果回來時人已經離開、換了對象，或來源被收回，只用通知說。
// 送出之後來源曾經讀不到（403，或讀到過又 404，恢復了也算）：通知不帶名稱，也不帶伺服器的內容；登入換過就什麼都不說。
vi.setConfig({ testTimeout: 20_000 });
// 收掉的通知有離場動畫，等真的不見才開始下一個
beforeEach(async () => { endSessionNotices(); await vi.waitFor(() => expect(notices()).toBe('')); });

const BAD = new HttpFail(500, { message: `不能處理${S}` });
/** 沒有回應：不知道伺服器存了沒。 */
const TIMEOUT = { code: 'ETIMEDOUT', message: 'timeout' };
interface Late {
  name: string; page: Page; act: Step[];
  /** 送出的請求與它讀自哪個查詢。 */
  url: string; source: string;
  /** 成功的回應；沒填是成功時本來就不帶名稱、或不另外通知。 */
  ok?: unknown;
  /** 失敗的回應；預設是帶名稱的 500。null 是不測失敗。 */
  bad?: HttpFail | typeof TIMEOUT | null;
  /** 這次就是把它刪掉：成功後來源的 404 是正常結果，照常說名稱。 */
  deletes?: true;
  /** 來源讀不到時的通用句；預設照成功、失敗。逾時是「不確定」，不說成失敗。 */
  generic?: string;
  /** 失敗時本來就不帶名稱的固定句。 */
  plain?: string;
  /** 怎麼離開；預設換頁。mutate 的回呼跟著頁面卸載，這幾個改成關框；null 是等待中關不掉，只有讀不到才會收掉。 */
  leave?: Step | null;
}
const report = { ...reportOf(7, S), isOwner: false };
const taskPage = withData(RECORD, { ...TASKS.data, '/records/5/tasks': { canAdd: true, items: [taskWire({ id: 7, title: S })], manualRules: [] } });
const openTask = () => find('task-row-7')!.querySelector<HTMLElement>('.q-item__section.cursor-pointer')!.click();
const batch = { id: 1, recordId: 5, title: S, alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' };
const SECRET = { ...recordOf(5, 'm', S), catchUp: [{ event: 'e', name: zh('補扣庫存') }], actions: [{ event: 'act', name: zh('配貨') }] };
const secretRecord = withData(RECORD, { '/records/5': SECRET });
const form: Page = { name: '', load: () => import('./dynamic/FormPage.vue'), path: '/f/m/5', route: '/f/:moduleKey/:id', data: { '/modules/m/schema': schemaOf('m', '報修單'), '/records/5': SECRET } };
const template = { key: 't', name: zh(S), modules: [{ code: 'a', key: 'abc', name: zh('範本模組'), fields: [] }] };
const upgrade = caseOf('積木包更新');
const users = withData(caseOf('使用者'), { '/admin/users': [userOf('bob', S)] });
const secretBoard = withData(TASKS, {
  '/task-views': { mine: [viewSummaryWire({ name: zh(S) }), viewSummaryWire({ id: 6, name: zh('另一張') })], shared: [] }, '/task-views/5': viewDetailWire({ name: zh(S) }),
  '/task-board/columns': boardWire({ columns: [columnWire({ cards: [cardWire({ id: 1, title: S })] }), columnWire({ key: 'done', total: 0, cards: [] })] }),
});

const ruleTab = async () => {
  const inner = (await import('src/presentation/dynamic/tasks/TaskRulesTab.vue')).default;
  const block = { ...tabModule.blocks[0]!, fields: [{ ...field(1, 'user', '負責人'), status: 'Active' }] };
  return { default: defineComponent(() => () => h(inner, { module: { ...tabModule, blocks: [block] } as never })) };
};

const LATE: Late[] = [
  { name: '報表複製', page: withData(caseOf('報表'), { '/reports/7': report }), act: ['report-copy'], url: 'post /reports/7/copy', source: '/reports/7', ok: { ...report, id: 8 } },
  { name: '報表刪除', page: withData(caseOf('報表'), { '/reports/7': { ...report, isOwner: true } }), act: ['report-delete', 'delete-confirm'], url: 'delete /reports/7', source: '/reports/7', ok: null, deletes: true },
  { name: '報表分享', page: withData(caseOf('報表'), { '/reports/share-targets': [{ id: 1, name: zh('業務') }] }), act: ['report-share', 'share-group-1', 'share-save'], url: 'put /reports/7/shares', source: '/reports/7' },
  { name: '任務儲存', page: taskPage, act: [openTask, () => input('task-title', '改過'), 'task-save'], url: 'patch /tasks/7', source: '/tasks/7' },
  { name: '任務刪除', page: taskPage, act: [openTask, 'task-delete', 'task-delete-confirm'], url: 'delete /tasks/7', source: '/tasks/7' },
  {
    name: '任務新增', page: withData(RECORD, { '/records/5/tasks': { canAdd: true, items: [], manualRules: [] } }), act: ['task-add', () => input('task-form-title', '新任務'), 'task-form-submit'],
    url: 'post /records/5/tasks', source: '/records/5',
  },
  { name: '任務規則儲存', page: withData({ ...caseOf('任務規則分頁'), load: ruleTab }, { '/modules/m/task-rules': [{ ...TASK_RULE, name: zh(S) }] }), act: [() => find('task-rule-row-follow')!.querySelector<HTMLElement>('.q-item__section')!.click(), 'task-rule-save'], url: 'put /modules/m/task-rules/follow', source: '/modules/m/task-rules' },
  {
    name: '積木包刪除', act: ['app-delete', 'app-delete-confirm', 'app-delete-submit'], url: 'delete /apps/crm', source: '/apps/crm', ok: { warnings: [`${S}的欄位`] }, deletes: true,
    page: withData(caseOf('積木包詳細（已關閉）'), { '/apps/crm': appOf('crm', S, { status: 'Closed' }), '/apps/crm/delete-check': { canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 }, clearedValues: 0, purgedTotal: 0, cleared: [], orphaned: [], reports: [] } }),
  },
  { name: '積木包關閉', page: withData(caseOf('積木包詳細'), { '/apps/crm': appOf('crm', S) }), act: ['app-close', 'close-confirm'], url: 'post /apps/crm/close', source: '/apps/crm', ok: { closed: ['crm'], warnings: [`${S}的欄位`] } },
  {
    name: '積木包更新', page: withData(upgrade, { '/apps/crm/upgrade/preview': { ...(upgrade.data['/apps/crm/upgrade/preview'] as object), name: zh(S) } }), act: ['upgrade-apply', 'upgrade-confirm-ok'],
    url: 'post /apps/crm/upgrade', source: '/apps/crm/upgrade/preview', ok: { ...appOf('crm', S), warnings: [] },
  },
  { name: '已刪除記錄還原', page: withData(caseOf('已刪除的記錄'), { '/modules/m/deleted-batches': page([batch]) }), act: ['restore-1'], url: 'post /deleted-batches/1/restore', source: '/modules/m/deleted-batches', ok: { recordId: 5, moduleKey: 'm', skippedRelinks: [], hiddenSkipped: 0 } },
  { name: '單據刪除', page: secretRecord, act: ['record-delete', () => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].at(-1)!.click()], url: 'delete /records/5', source: '/records/5', ok: null, deletes: true },
  { name: '單據複製', page: withData(secretRecord, { '/modules/m/schema': { ...schemaOf('m', '報修單'), canCopy: true } }), act: ['record-copy'], url: 'post /records/5/copy', source: '/records/5', ok: recordOf(9, 'm', `${S}的副本`) },
  { name: '單據補連動', page: secretRecord, act: ['catch-up-e', 'catch-up-run'], url: 'post /records/5/catch-up', source: '/records/5' },
  { name: '單據動作', page: secretRecord, act: ['record-action-act'], url: 'post /records/5/actions/act', source: '/records/5' },
  { name: '單據轉單', page: withData(secretRecord, { '/records/5/conversions': [{ key: 'q2o', name: zh('轉訂單'), targetName: zh('訂單'), targetModuleKey: 'o', allowed: true, targets: [] }] }), act: ['convert-open-q2o', 'convert-submit'], url: 'post /records/5/conversions/q2o/convert', source: '/records/5', ok: recordOf(9, 'o', '訂單9') },
  { name: '單據儲存', page: form, act: [() => component('DynamicForm').vm.$emit('submit', { f_1: '改過' }, {})], url: 'put /records/5', source: '/records/5', ok: recordOf(5, 'm', S) },
  { name: '送簽', page: withData(SUBMIT, { '/records/5/approval/preview': { outcome: 'direct', picks: [], stages: [] } }), act: ['submit-approval-12', 'submit-approval-send'], url: 'post /records/5/approval/submit', source: '/records/5' },
  { name: '模組設計儲存', page: withData(caseOf('模組設計'), { '/modules/m': moduleOf('m', S) }), act: ['add-block', () => wrapper!.findAllComponents({ name: 'I18nTextInput' }).at(-1)!.vm.$emit('update:modelValue', zh('新區塊')), 'block-save'], url: 'post /modules/m/blocks', source: '/modules/m', ok: {} },
  {
    name: '模組刪除', page: withData(caseOf('模組設計'), { '/modules/m': moduleOf('m', S), '/modules/m/delete-check': { canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 } } }),
    act: ['delete-module', async () => { await vi.waitFor(() => expect(find('delete-confirm-input')).not.toBeNull()); await input('delete-confirm-input', 'm'); }, 'delete-submit'], url: 'delete /modules/m', source: '/modules/m', ok: null, deletes: true,
  },
  { name: '模組存檔逾時', page: withData(caseOf('模組設計'), { '/modules/m': moduleOf('m', S) }), act: [() => component('IconSelect').vm.$emit('update:modelValue', 'home')], url: 'patch /modules/m', source: '/modules/m', bad: TIMEOUT, generic: zhTW.designer.saveUncertain },
  {
    name: '積木包開啟', page: withData(caseOf('積木包清單'), { '/apps/packages/mes/preview': { ...(caseOf('積木包清單').data['/apps/packages/mes/preview'] as object) } }), act: ['app-open', 'open-confirm'],
    url: 'post /apps/packages/mes/open', source: '/apps/packages', leave: null,
  },
  { name: '積木包重新開啟（清單）', page: caseOf('積木包清單'), act: ['app-reopen'], url: 'post /apps/erp/reopen', source: '/apps/packages', ok: { warnings: [`${S}的欄位`] }, leave: null },
  { name: '積木包重新開啟（詳細）', page: caseOf('積木包詳細（已關閉）'), act: ['app-reopen'], url: 'post /apps/crm/reopen', source: '/apps/crm', ok: { warnings: [`${S}的欄位`] }, leave: null },
  { name: '從範本建立', page: withData(caseOf('模組清單'), { '/templates': [template] }), act: ['from-template', 'template-t', 'template-create'], url: 'post /templates/t/instantiate', source: '/templates', ok: { modules: [moduleOf('abc', '範本模組')], warnings: [] } },
  { name: '流程設計存草稿', page: withData(caseOf('流程設計'), { '/approval-flows/po': flowOf('po', S) }), act: [() => component('DesignerToolbar').vm.$emit('save')], url: 'put /approval-flows/po/draft', source: '/approval-flows/po' },
  {
    name: '看板移動', page: secretBoard, act: [() => component('TaskBoardColumn').vm.$emit('move', component('TaskBoardColumn').props('column').cards[0], 'done')], url: 'post /tasks/1/move', source: '/task-board/columns',
    bad: new HttpFail(409, { code: 'subtasksOpen', openCount: 1, message: '還有子任務' }),
  },
  { name: '看板設定儲存', page: secretBoard, act: ['board-settings', 'settings-save'], url: 'put /task-views/5', source: '/task-views/5' },
  { name: '看板刪除', page: secretBoard, act: ['board-picker', 'picker-delete-5', 'picker-delete-ok'], url: 'delete /task-views/5', source: '/task-views' },
  { name: '使用者儲存', page: users, act: ['user-row-bob', () => input('user-name', '改過'), 'user-save'], url: 'put /admin/users/bob', source: '/admin/users', leave: null },
  { name: '使用者寄重設信', page: users, act: ['user-more-bob', 'user-email-bob', 'user-email-save'], url: 'put /admin/users/bob/email', source: '/admin/users', leave: cancel },
  { name: '群組刪除', page: withData(caseOf('群組'), { '/admin/groups': [groupOf(1, S)] }), act: ['group-delete-1', 'group-delete-confirm'], url: 'delete /admin/groups/1', source: '/admin/groups', leave: 'group-delete-cancel' },
];

// 系統管理的清單端點不會回 404，那幾個只測被拒
const LOSSES = [
  { how: '被拒', lose: (url: string) => fail(url), gone: false },
  { how: '被拒又恢復', lose: async (url: string) => { await fail(url); await recover(url); }, gone: false },
  { how: '讀到過又 404', lose: (url: string) => fail(url, GONE), gone: true },
];
const RESULTS = LATE.flatMap((x) => [
  ...('ok' in x ? [{ ...x, ends: '成功', reply: x.ok, generic: zhTW.common.lateDone, positive: true }] : []),
  ...(x.bad === null ? [] : [{ ...x, ends: '失敗', reply: x.bad ?? BAD, generic: x.generic ?? zhTW.common.lateFailed, positive: false }]),
]);

const leave = (x: Late) => (x.leave ? click(x.leave) : router.push('/elsewhere'));

async function start(x: (typeof RESULTS)[number]) {
  await mountAt(x.page);
  const late = hold(() => { if (x.reply === TIMEOUT) throw TIMEOUT; return x.reply; });
  replies[x.url] = late.reply;
  await run(x.act);
  await vi.waitFor(() => expect(calls.some((c) => `${c.method} ${c.url}` === x.url), `沒有送出 ${x.url}；${calls.slice(-3).map((c) => `${c.method} ${c.url}`).join()}；畫面：${text().slice(-400)}`).toBe(true));
  return async () => { late.release(); await settle(); await flushPromises(); await settle(); };
}

describe('規則五：晚到的通知', () => {
  it.each(RESULTS.filter((x) => x.leave !== null))('$name（$ends）：只是離開，照常說是哪一個', async (x) => {
    const finish = await start(x);
    await leave(x);
    await finish();
    await vi.waitFor(() => expect(notices()).toContain(x.plain ?? S));
  });

  it.each(RESULTS.flatMap((x) => LOSSES.filter((l) => !l.gone || x.leave === undefined).map((l) => ({ ...x, ...l }))))('$name（$ends）：來源$how，不說名稱與伺服器的內容', async (x) => {
    const finish = await start(x);
    await x.lose(x.source);
    if (x.leave === undefined) await leave(x);
    await finish();
    if (x.deletes && x.positive && x.gone) {
      await vi.waitFor(() => expect(notices()).toContain(S));
      return;
    }
    await vi.waitFor(() => expect(notices()).toContain(x.generic));
    expect(notices()).not.toContain(S);
  });

  it.each(RESULTS.flatMap((x) => [false, true].map((left) => ({ ...x, left, where: left ? '離開後' : '還在原頁' }))))('$name（$ends）：$where，換了一次登入，什麼都不說', async (x) => {
    const finish = await start(x);
    if (x.left) await leave(x);
    endSessionNotices();
    await finish();
    expect(notices()).toBe('');
  });

  // 框關掉、換了任務之後才成功：說一句做完了，不帶名稱；框還在時照原本的方式，不多說這一句
  const openTaskOf = (id: number) => () => component('TaskDialog').vm.$emit('update:taskId', id);
  it.each([
    { name: '新增模組', page: caseOf('模組清單'), act: ['new-module', () => vi.waitFor(() => expect(component('ModuleListPage').findAllComponents({ name: 'QInput' }).length).toBeGreaterThan(0)), ...[() => component('ModuleListPage').findAllComponents({ name: 'QInput' }).find((c) => c.props('label')?.startsWith(zhTW.designer.key))!.vm.$emit('update:modelValue', 'abc'), () => component('I18nTextInput').vm.$emit('update:modelValue', zh('新的')), () => [...document.querySelectorAll<HTMLElement>('.q-dialog .q-btn')].at(-1)!.click()]], url: 'post /modules', reply: moduleOf('abc', S), away: () => [...document.querySelectorAll<HTMLElement>('.q-dialog .q-btn')].at(-2)!.click() },
    { name: '任務儲存', page: taskPage, act: [openTask, () => input('task-title', '改過'), 'task-save'], url: 'patch /tasks/7', reply: { task: taskDetailWire({ id: 7, title: S }) }, away: openTaskOf(8) },
    { name: '任務刪除', page: taskPage, act: [openTask, 'task-delete', 'task-delete-confirm'], url: 'delete /tasks/7', reply: {}, away: openTaskOf(8) },
  ].flatMap((x) => [true, false].map((moved) => ({ ...x, moved, how: moved ? '離開後才成功：通知一次，不帶名稱' : '沒離開就成功：不多說這一句' }))) as (Omit<Late, 'source'> & { reply: unknown; away: Step; moved: boolean; how: string })[])('$name，$how', async (x) => {
    const finish = await start({ ...x, source: '', ends: '成功', generic: '', positive: true });
    if (x.moved) await click(x.away);
    await finish();
    expect(notices().split(zhTW.common.lateDone).length - 1).toBe(x.moved ? 1 : 0);
    expect(notices()).not.toContain(S);
  });
});
