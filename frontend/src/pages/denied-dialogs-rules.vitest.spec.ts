import { flushPromises } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { shareTargetsWire, boardWire, cardWire, columnWire, viewDetailWire, viewSummaryWire } from 'src/presentation/tasks/board/board-fixtures';
import { ganttWire } from 'src/presentation/tasks/gantt/gantt-fixtures';
import { taskDetailWire, taskWire } from 'src/presentation/dynamic/tasks/task-fixtures';
import { endSessionNotices } from 'src/stores/session-notices';
import { bodyOf, HttpFail } from 'src/test-utils/mock-http';
import {
  appOf, BOOM, boardOf, calls, caseOf, clearBody, click, client, component, DENIED, denySecondary, dialogs, disabled, fail, field, find, groupOf, hold, LIST, moduleOf, mountAt, moveCard, noDialog, recordOf,
  recover, refetch, replies, router, run, S, schemaOf, sent, settle, shown, tabModule, text, userOf, wrapper, zh, type Case, type Step,
} from './denied-dialogs-fixtures';

// #634 第二輪：對話框與名稱的四條規則，每條一張案例表。頁面本身的無權限與換對象在 denied-dialogs.vitest.spec.ts。
// 逐頁動態載入，第一案要等那一頁編譯完；等待本身都看畫面與請求，不靠時間
vi.setConfig({ testTimeout: 20_000 });
vi.mock('src/presentation/reports/ReportChart.vue', () => ({ default: { template: '<i />' } }));

type Page = Omit<Case, 'dialogs' | 'guard' | 'other'>;
const GONE = new HttpFail(404, { message: '找不到' });
const notices = () => document.body.querySelector('.q-notifications')?.textContent ?? '';
beforeEach(() => endSessionNotices());
const withData = (x: Page, data: Record<string, unknown>): Page => ({ ...x, data: { ...x.data, ...data } });
const isOpen = (why = '對話框應該開著') => vi.waitFor(() => expect(dialogs(), `${why}；畫面：${text()}`).not.toEqual([]));
const input = async (id: string, value: string) => {
  const el = find(id)!;
  const box = (el.matches('input, textarea') ? el : el.querySelector('input, textarea') ?? el.closest('.q-field')!.querySelector('input, textarea')) as HTMLInputElement;
  box.value = value;
  box.dispatchEvent(new Event('input'));
  await flushPromises();
};
/** 下拉選單直接選：jsdom 不好點開虛擬清單。 */
const pick = (id: string, value: unknown) => async () => {
  await vi.waitFor(() => expect(find(id), `找不到 ${id}；畫面：${text()}`).not.toBeNull());
  const select = wrapper!.findAllComponents({ name: 'QSelect' }).find((c) => c.attributes('data-testid') === id || c.element.querySelector?.(`[data-testid="${id}"]`) || c.element === find(id)?.closest('.q-field') || find(id)!.contains(c.element));
  expect(select, `找不到下拉 ${id}`).toBeDefined();
  select!.vm.$emit('update:modelValue', value);
};
/** 離開這一頁再回來：元件重新掛上，查詢快取還在。 */
async function leaveAndReturn(path: string) {
  await router.push('/elsewhere');
  await settle();
  await router.push(path);
  await settle();
}

const ENUM = { ...field(2, 'enum', '狀態'), options: [11, 12].map((n) => ({ id: n, value: `opt_${n}`, label: zh(`狀態${n}`), sequence: n, active: true, isActive: true })) };
const RECORD = caseOf('單據');
const SUBMIT = withData(RECORD, {
  '/modules/m/schema': { ...schemaOf('m', '報修單', [field(1), ENUM as never]), workflow: { statusFieldKey: 'f_2', states: [], transitions: [] } },
  '/records/5': { ...recordOf(5), approval: { status: 'none', canSubmit: true } }, '/records/5/approval': { current: null, previous: [], submitTargets: [12] },
  '/records/5/approval/preview': { outcome: 'flow', flowName: zh('採購簽核'), picks: [{ stageCode: 's', name: zh('複核'), min: 1, max: 1, candidates: [{ userId: 'bob', displayName: S }] }], stages: [{ code: 's', name: zh('複核'), status: 'pick', approvers: [], usesFallback: false }] },
});
const TASKS: Page = {
  name: '我的任務', load: () => import('./tasks/MyTasksPage.vue'), path: '/tasks?view=board&board=5', route: '/tasks',
  data: {
    '/task-views': { mine: [viewSummaryWire(), viewSummaryWire({ id: 6, name: zh('另一張') })], shared: [] }, '/task-board/columns': boardWire({ columns: [columnWire({ cards: [cardWire()] })] }), '/tasks/gantt': ganttWire(),
    '/task-views/5': viewDetailWire({ shares: [{ kind: 'user', id: 'sales02', displayName: S, nameI18n: null }] }), '/task-views/6': viewDetailWire({ id: 6, name: zh('另一張') }), '/task-views/share-targets': shareTargetsWire(),
    '/tasks/capabilities': { subordinates: false }, '/attachments/settings': { uploadEnabled: true, maxBytes: 1, allowedExtensions: [], maxFilesPerField: 1 }, '/tasks/7': taskDetailWire({ id: 7, title: S }), '/tasks/8': taskDetailWire({ id: 8, title: '任務乙' }), 'get /tasks': { items: [], totalCount: 0, currentPage: 1, pagesSize: 20 },
  },
};
const RESULT = { state: 'ok', rowMeaning: '', basisDate: '2026-11-05', dedupedNote: false, columns: [], groups: [], total: {} };
const DRILL = { ...RESULT, truncated: false, columns: [{ key: 'a', label: '單號', role: 'field', valueType: 'text' }], detailRows: [[S]] };
const CARD = { id: 'c', reportId: 3, viz: 'bar', x: 0, y: 0, w: 6, h: 4, options: {}, title: null };
const DASH: Page = withData(caseOf('儀表板（單張被拒）'), {
  '/dashboards/1': { id: 1, name: zh('甲'), kind: 'mine', version: 1, adjusted: false, hasUpdate: false, layout: { cards: [CARD] }, reportNames: { 3: zh('銷售') } },
  '/dashboards/1/cards/c/run': RESULT, '/dashboards/1/cards/c/drill': DRILL,
});
const REPORT: Page = withData(caseOf('報表'), { '/reports/7/drill': DRILL, '/reports/7/copy': { id: 9 } });
const drill = () => component('ReportResultView').vm.$emit('drill', ['k']);

// ─────────────────────────── 規則一：對話框只跟自己依賴的查詢走 ───────────────────────────
interface Side { name: string; page: Page; open: Step[]; url: string; secret?: string; reply?: HttpFail; stays?: string }
const SIDES: Side[] = [
  { name: '單據轉換', page: withData(RECORD, { '/records/5/conversions': [{ key: 'q2o', name: zh('轉單'), targetName: zh(S), targetModuleKey: 'o', allowed: true, lines: [], targets: [] }] }), open: ['convert-open-q2o'], url: '/records/5/conversions', secret: S, stays: 'record-title' },
  { name: '列印預覽', page: withData(RECORD, { '/modules/m/print-templates': [{ key: 'sheet', name: zh(S) }], '/records/5/print/sheet': '<p>內容</p>' }), open: ['print-menu', () => { if (!dialogs().length) find('print-sheet')?.click(); }], url: '/modules/m/print-templates', secret: S, stays: 'record-title' },
  { name: '送簽', page: SUBMIT, open: ['submit-approval-12'], url: '/records/5/approval', stays: 'record-title' },
  { name: '看板設定', page: TASKS, open: ['board-settings'], url: '/task-views/5', stays: 'board-picker' },
  { name: '看板設定（有未儲存的草稿）', page: TASKS, open: ['board-settings', 'settings-apply', 'board-settings'], url: '/task-views/5', stays: 'board-picker' },
  { name: '預設看板設定', page: { ...TASKS, path: '/tasks?view=board' }, open: ['board-settings'], url: '/task-board/columns', stays: 'board-picker' },
  { name: '預設甘特圖設定', page: { ...TASKS, path: '/tasks?view=gantt' }, open: ['board-settings'], url: '/tasks/gantt', stays: 'board-picker' },
  { name: '看板分享', page: TASKS, open: ['board-share'], url: '/task-views/5', stays: 'board-picker' },
  ...(['403', '404'] as const).flatMap((code): Side[] => {
    const reply = code === '403' ? DENIED : GONE;
    return [
      { name: `維運事件詳細 ${code}`, page: caseOf('維運事件'), open: [() => router.replace({ query: { incident: '7' } })], url: '/system/ops/incidents/7', reply, stays: 'incident-row-7' },
      { name: `稽核詳細 ${code}`, page: caseOf('稽核'), open: [() => router.replace({ query: { id: '41' } })], url: '/system/ops/audit/41', reply },
      { name: `備份詳細 ${code}`, page: caseOf('維運備份'), open: ['backup-row-3'], url: '/system/ops/backups/3', reply, stays: 'backup-row-3' },
      { name: `送出內容 ${code}`, page: caseOf('維運中心'), open: ['center-sent-5'], url: '/system/ops/center/sent/5', reply, stays: 'center-sent-5' },
      { name: `儀表板卡片下鑽 ${code}`, page: DASH, open: [drill], url: '/dashboards/1/cards/c/drill', secret: S, reply, stays: 'card-c' },
      { name: `報表下鑽 ${code}`, page: REPORT, open: [drill], url: '/reports/7/drill', secret: S, reply, stays: 'report-name' },
      { name: `已刪除記錄的預覽 ${code}`, page: caseOf('已刪除的記錄'), open: ['deleted-open-1'], url: '/deleted-batches/1', reply, stays: 'deleted-open-1' },
      { name: `看板移動表單 ${code}`, page: LIST, open: [moveCard], url: '/records/5', reply, stays: 'view-btn' },
    ];
  }),
  { name: '儀表板卡片結果', page: DASH, open: [drill], url: '/dashboards/1/cards/c/run', secret: S, stays: 'card-c' },
  { name: '報表結果', page: REPORT, open: [drill], url: '/reports/7/run', secret: S, stays: 'report-name' },
  { name: '期間鎖定歷程', page: caseOf('期間鎖定'), open: ['period-lock-history-g'], url: '/period-locks/g/history', stays: 'period-lock-history-g' },
];

describe('規則一：自己依賴的查詢被拒就收掉，其他照常；恢復後不自己打開，使用者重開會留著', () => {
  it.each(SIDES.flatMap((x) => [{ ...x, how: '直接恢復', boom: false }, { ...x, how: '之後 500 再恢復', boom: true }]))('$name：$how', async (x) => {
    await denySecondary(x.page, x.open, x.url, x.secret, x.reply);
    await noDialog('被拒');
    if (x.secret) expect(shown()).not.toContain(x.secret);
    if (x.stays) expect(find(x.stays), `頁面其他內容要留著；畫面：${text()}`).not.toBeNull();
    if (x.boom) {
      replies[x.url] = () => BOOM;
      await refetch();
      await noDialog('之後又失敗');
    }
    replies[x.url] = undefined;
    await refetch();
    await noDialog('恢復');
    await run(x.open);
    await settle();
    await isOpen('恢復後重開要留著');
    if (x.secret) await vi.waitFor(() => expect(shown()).toContain(x.secret));
  });

  it('儀表板管理：選取的那一張還在載入時打開「新增」，那一張被拒，新增的草稿不受影響', async () => {
    const x = caseOf('儀表板管理');
    await mountAt({ ...x, before: [] });
    const late = hold(() => DENIED);
    replies['/admin/dashboards/1'] = late.reply;
    await run(['admin-dashboard-1', 'admin-dashboard-create']);
    await isOpen();
    await input('admin-new-name', '新的一張');
    late.release();
    await settle();
    expect(find('admin-add-card')).toBeNull();
    expect(dialogs()).toHaveLength(1);
    expect(shown()).toContain('新的一張');
    await fail('/admin/dashboards/1', BOOM);
    await recover('/admin/dashboards/1');
    expect(shown()).toContain('新的一張');
  });

  it('維運事件：從詳細打開結案確認後網址換成另一筆，確認框收掉，不會結到原來那一筆', async () => {
    const x = caseOf('維運事件');
    const other = { ...(x.data['/system/ops/incidents/7'] as object), id: 8 };
    await mountAt(withData(x, { '/system/ops/incidents/8': other }));
    await run([() => router.replace({ query: { incident: '7' } }), 'incident-detail-resolve']);
    await vi.waitFor(() => expect(find('incident-resolve-confirm')).not.toBeNull());
    await router.replace({ query: { incident: '8' } });
    await settle();
    await vi.waitFor(() => expect(find('incident-resolve-confirm')).toBeNull());
    expect(sent('post', '/system/ops/incidents/7/resolve')).toEqual([]);
  });

  it.each([['成功', {}], ['失敗', BOOM]])('維運事件甲的結案%s晚到：已經打開乙的結案框，不收掉乙的', async (_how, reply) => {
    const x = caseOf('維運事件');
    const { items } = x.data['/system/ops/incidents'] as { items: { id: number }[] };
    await mountAt(withData(x, { '/system/ops/incidents': { items: [items[0], { ...items[0], id: 8 }], nextCursor: null } }));
    const openResolve = (id: number): Step[] => [() => { if (!find(`incident-resolve-${id}`)) find(`incident-more-${id}`)!.click(); }, `incident-resolve-${id}`];
    const late = hold(() => reply);
    replies['post /system/ops/incidents/7/resolve'] = late.reply;
    await run([...openResolve(7), 'incident-resolve-confirm']);
    await vi.waitFor(() => expect(sent('post', '/system/ops/incidents/7/resolve')).toHaveLength(1));
    wrapper!.findAllComponents({ name: 'QDialog' }).find((d) => d.props('modelValue'))!.vm.$emit('update:modelValue', false);
    await settle();
    await run(openResolve(8));
    await isOpen();
    await input('incident-resolve-note', '乙的說明');
    late.release();
    await settle();
    await flushPromises();
    expect(wrapper!.findAllComponents({ name: 'QDialog' }).filter((d) => d.props('modelValue'))).toHaveLength(1);
    expect(shown()).toContain('乙的說明');
  });

  it('看板分享：被拒後別人改了名單，重開時照新的名單起算，不會把舊名單整批送回去', async () => {
    await mountAt(TASKS);
    await run(['board-share']);
    await vi.waitFor(() => expect(find('task-share-user-sales02')?.getAttribute('aria-checked')).toBe('true'));
    await fail('/task-views/5');
    await noDialog('被拒');
    replies['/task-views/5'] = () => viewDetailWire({ shares: [{ kind: 'user', id: 'sales03', displayName: '業務三', nameI18n: null }] });
    await refetch();
    await run(['board-share']);
    await vi.waitFor(() => expect(find('task-share-user-sales03')?.getAttribute('aria-checked')).toBe('true'));
    await run(['task-share-save']);
    await vi.waitFor(() => expect(sent('put', '/task-views/5/shares')).toHaveLength(1));
    expect(bodyOf(sent('put', '/task-views/5/shares')[0])).toEqual([{ kind: 'user', id: 'sales03' }]);
  });
});

// ─────────────────────────── 規則二：每次操作記住自己的對象 ───────────────────────────
describe('規則二：結果晚到，不動已經換掉的對象', () => {
  it('同一個模組換看板（分欄欄位不同）：移動失敗晚到，不在新看板打開補填表單', async () => {
    const views = [{ ...(LIST.data['/modules/m/views'] as object[])[0]!, id: 9 }, { ...(LIST.data['/modules/m/views'] as object[])[0]!, id: 10, name: zh('看板二'), isDefault: false, config: { groupBy: 3, cardFields: [] } }];
    const schema = { ...(LIST.data['/modules/m/schema'] as object), blocks: [{ id: 1, label: zh('區塊'), collapsed: false, columns: 2, fields: [field(1), field(2, 'enum', '狀態'), field(3, 'enum', '等級')] }] };
    await mountAt(withData(LIST, { '/modules/m/views': views, '/modules/m/schema': schema }));
    const late = hold(() => new HttpFail(400, { errors: { f_1: ['必填'] } }));
    replies['put /modules/m/records/5'] = replies['put /records/5'] = late.reply;
    await click(moveCard);
    expect(calls.some((c) => c.method === 'put')).toBe(true);
    replies['/modules/m/board'] = () => ({ ...boardOf(recordOf(5)), groupBy: 3, groupByKey: 'f_3' });
    await run(['view-btn', () => [...document.querySelectorAll<HTMLElement>('.q-menu .q-item')].find((e) => e.textContent!.includes('看板二'))!.click()]);
    await settle();
    late.release();
    await settle();
    expect(dialogs()).toEqual([]);
  });

  const late409 = new HttpFail(409, { code: 'subtasksOpen', message: '還有子任務', params: { count: 2 } });
  it.each([
    ['儲存回 409（還有子任務）', async () => { await input('task-title', '改過'); await click('task-save'); }, 'patch /tasks/7', late409],
    ['儲存失敗', async () => { await input('task-title', '改過'); await click('task-save'); }, 'patch /tasks/7', BOOM],
    ['刪除成功', async () => { await run(['task-delete', 'task-delete-confirm']); }, 'delete /tasks/7', null],
    ['刪除失敗', async () => { await run(['task-delete', 'task-delete-confirm']); }, 'delete /tasks/7', BOOM],
  ] as const)('任務甲的%s晚到：同一個框已經換成任務乙，不開確認框、不寫錯誤、不關掉', async (_how, act, url, reply) => {
    // 單據的任務區：點父任務、子任務的連結時同一個框直接換成那一個任務
    const list = { canAdd: true, items: [taskWire({ id: 7, title: S }), taskWire({ id: 8, title: '任務乙' })], manualRules: [] };
    await mountAt(withData(RECORD, { ...TASKS.data, '/records/5/tasks': list }));
    const dialog = () => find('task-dialog')!.textContent! + [...find('task-dialog')!.querySelectorAll<HTMLInputElement>('input, textarea')].map((e) => e.value).join();
    await run([() => find('task-row-7')!.querySelector<HTMLElement>('.q-item__section.cursor-pointer')!.click()]);
    await vi.waitFor(() => expect(dialog()).toContain(S));
    const late = hold(() => reply);
    replies[url] = late.reply;
    await act();
    await vi.waitFor(() => expect(calls.some((c) => `${c.method} ${c.url}` === url)).toBe(true));
    component('TaskDialog').vm.$emit('update:taskId', 8);
    await vi.waitFor(() => expect(dialog()).toContain('任務乙'));
    late.release();
    await settle();
    await flushPromises();
    expect(component('TaskDialog').props('taskId')).toBe(8);
    expect(find('subtasks-open')).toBeNull();
    expect(find('task-error')).toBeNull();
    expect(calls.filter((c) => c.method !== 'get' && c.url === '/tasks/8')).toEqual([]);
    if (reply) await vi.waitFor(() => expect(notices()).toContain(S));
  });

  const board6 = async () => { await router.push('/tasks?view=board&board=6'); await vi.waitFor(() => expect(find('board-picker')!.textContent).toContain('另一張')); };
  const SUBTASKS = new HttpFail(409, { code: 'subtasksOpen', openCount: 1, message: '還有子任務' });
  it.each<{ name: string; url: string; reply: unknown; act: Step[]; then: Step[]; check: () => void; told?: string }>([
    {
      name: '刪除看板甲', url: 'delete /task-views/5', reply: null, act: ['board-picker', 'picker-delete-5', 'picker-delete-ok'], then: ['picker-delete-cancel', board6, 'board-picker', 'picker-delete-6'],
      check: () => expect(find('picker-delete-ok')!.closest('.q-dialog')!.textContent).toContain('另一張'), told: zhTW.taskBoard.picker.deleted,
    },
    {
      name: '刪除看板甲失敗', url: 'delete /task-views/5', reply: BOOM, act: ['board-picker', 'picker-delete-5', 'picker-delete-ok'], then: ['picker-delete-cancel', board6, 'board-picker', 'picker-delete-6'],
      check: () => expect(find('picker-delete-ok')!.closest('.q-dialog')!.textContent).not.toContain(zhTW.taskBoard.picker.deleteFailed), told: `我的到期：${zhTW.taskBoard.picker.deleteFailed}`,
    },
    {
      name: '從看板甲另存', url: 'post /task-views', reply: viewDetailWire({ id: 9, name: zh('新的') }), act: ['board-picker', 'picker-save-as', () => input('picker-name', '新的'), 'picker-name-ok'], then: ['picker-name-cancel', board6],
      check: () => expect(router.currentRoute.value.query.board).toBe('6'), told: '新的',
    },
    {
      name: '看板甲的設定儲存', url: 'put /task-views/5', reply: viewDetailWire(), act: ['board-settings', 'settings-save'], then: [() => component('BoardSettingsDialog').vm.$emit('update:modelValue', false), board6, 'board-settings'],
      check: () => expect(component('BoardSettingsDialog').props('modelValue')).toBe(true), told: zhTW.taskBoard.settings.saved,
    },
    {
      name: '看板甲的設定另存', url: 'post /task-views', reply: viewDetailWire({ id: 9, name: zh('第二份') }), act: ['board-settings', 'settings-save-as'], then: [() => component('BoardSettingsDialog').vm.$emit('update:modelValue', false), board6, 'board-settings'],
      check: () => { expect(router.currentRoute.value.query.board).toBe('6'); expect(component('BoardSettingsDialog').props('modelValue')).toBe(true); }, told: '第二份',
    },
    {
      name: '任務甲的新增', url: 'post /tasks', reply: taskDetailWire({ id: 9 }), act: ['my-task-add', () => input('task-form-title', '甲'), 'task-form-submit'],
      then: [() => component('TaskFormDialog').vm.$emit('update:modelValue', false), 'my-task-add', () => input('task-form-title', '乙的草稿')],
      check: () => { expect(component('TaskFormDialog').props('modelValue')).toBe(true); expect(shown()).toContain('乙的草稿'); },
    },
    {
      name: '任務甲的新增失敗', url: 'post /tasks', reply: BOOM, act: ['my-task-add', () => input('task-form-title', '甲'), 'task-form-submit'],
      then: [() => component('TaskFormDialog').vm.$emit('update:modelValue', false), 'my-task-add', () => input('task-form-title', '乙的草稿')],
      check: () => expect(find('task-form')!.textContent).not.toContain(zhTW.tasks.saveFailed), told: '甲：',
    },
    {
      name: '看板甲的移動（還有子任務）', url: 'post /tasks/1/move', reply: SUBTASKS, act: [() => component('TaskBoardColumn').vm.$emit('move', component('TaskBoardColumn').props('column').cards[0], 'done')], then: [board6],
      check: () => expect(find('subtasks-open')).toBeNull(), told: zhTW.taskBoard.moveFailed,
    },
  ])('$name，晚到：已經打開別的，不關掉、不帶走、不再開框，只通知', async (x) => {
    await mountAt(withData(TASKS, { '/task-board/columns': boardWire({ columns: [columnWire({ cards: [cardWire({ id: 1 })] }), columnWire({ key: 'done', total: 0, cards: [] })] }) }));
    const late = hold(() => x.reply);
    replies[x.url] = late.reply;
    await run(x.act);
    await vi.waitFor(() => expect(calls.some((c) => `${c.method} ${c.url}` === x.url), `沒有送出 ${x.url}；畫面：${text()}`).toBe(true));
    await run(x.then);
    await settle();
    late.release();
    await settle();
    await flushPromises();
    x.check();
    if (x.told) await vi.waitFor(() => expect(notices()).toContain(x.told));
  });

  // 同一個框關掉再開就是另一次：上一次的結果不能關掉它、也不能把錯誤寫進去
  const USERS = caseOf('使用者');
  const shut = () => { for (const d of wrapper!.findAllComponents({ name: 'QDialog' })) if (d.props('modelValue')) d.vm.$emit('update:modelValue', false); };
  const CONVERSIONS: Page = { name: '', load: () => import('./system/ConversionsPage.vue'), path: '/a', route: '/a', data: { '/conversions': [{ key: 'q2o', name: zh('轉單'), sourceModuleKey: 'm', targetModuleKey: 'o', active: true, definition: { sourceStates: [], header: { sourceFieldId: 1, copy: [] } } }], '/modules': [] } };
  const openRow = (name: string) => () => [...document.querySelectorAll<HTMLElement>('.q-item, tr')].find((e) => e.textContent!.includes(name))!.click();
  const JA = { code: 'ja', nativeName: '日本語', origin: 'installed', enabled: false, fallbackCode: 'en-US', overrides: { ui: 1, server: 1 }, completeness: { ui: { have: 1, total: 2 }, server: { have: 1, total: 2 }, topMissing: [] }, review: Object.fromEntries(['ui', 'server'].map((k) => [k, { baseChanged: 0, paramsChanged: 0, runtimeFallback: 0, orphaned: 0 }])) };
  const opened = () => wrapper!.findAllComponents({ name: 'QDialog' }).filter((d) => d.props('modelValue')).length;
  const REOPENED: { name: string; page: Page & { before?: Step[] }; open: Step[]; submit: Step[]; url: string }[] = [
    { name: '重設密碼', page: USERS, open: ['user-more-bob', 'user-reset-bob'], submit: [() => input('user-reset-password', 'Aa123456789!'), 'user-reset-submit'], url: 'post /admin/users/bob/reset-password' },
    { name: '設定 Email', page: USERS, open: ['user-more-bob', 'user-email-bob'], submit: ['user-email-save'], url: 'put /admin/users/bob/email' },
    { name: '重設雙因素', page: USERS, open: ['user-more-bob', 'user-reset-2fa-bob'], submit: ['user-2fa-confirm-ok'], url: 'post /admin/users/bob/reset-two-factor' },
    { name: '停用使用者', page: USERS, open: ['user-more-bob', 'user-toggle-bob'], submit: ['user-confirm-ok'], url: 'post /admin/users/bob/deactivate' },
    { name: '刪除群組', page: caseOf('群組'), open: ['group-delete-1'], submit: ['group-delete-confirm'], url: 'delete /admin/groups/1' },
    { name: '新增儀表板', page: caseOf('儀表板'), open: ['dashboard-create'], submit: [() => input('dashboard-new-name', '新的'), 'dashboard-new-confirm'], url: 'post /dashboards' },
    { name: '刪除儀表板', page: caseOf('儀表板'), open: ['dashboard-delete-1'], submit: ['dashboard-delete-confirm'], url: 'delete /dashboards/1' },
    { name: '儀表板恢復原版', page: caseOf('儀表板（單張被拒）'), open: ['dashboard-restore'], submit: ['restore-confirm'], url: 'post /dashboards/1/restore' },
    { name: '儀表板管理新增', page: caseOf('儀表板管理'), open: ['admin-dashboard-create'], submit: [() => input('admin-new-name', '新的'), 'admin-new-confirm'], url: 'post /admin/dashboards' },
    { name: '新增模組', page: caseOf('模組清單'), open: ['new-module'], submit: [() => component('ModuleListPage').findAllComponents({ name: 'QInput' }).find((c) => c.props('label')?.startsWith(zhTW.designer.key))!.vm.$emit('update:modelValue', 'abc'), () => component('I18nTextInput').vm.$emit('update:modelValue', zh('新的')), () => [...document.querySelectorAll<HTMLElement>('.q-dialog .q-btn')].at(-1)!.click()], url: 'post /modules' },
    { name: '開啟積木包', page: caseOf('積木包清單'), open: ['app-open'], submit: ['open-confirm'], url: 'post /apps/packages/mes/open' },
    { name: '移除語系', page: withData(caseOf('語系'), { '/i18n/locales': { importEnabled: true, packMaxBytes: 100, defaultTemplateSource: 'zh-TW', defaultTemplateReference: 'en-US', locales: [JA] } }), open: [() => wrapper!.findComponent({ name: 'LocaleCard' }).vm.$emit('action', 'remove')], submit: ['locale-confirm-ok'], url: 'delete /i18n/locales/ja' },
    { name: '刪除檢查', page: caseOf('檢查分頁'), open: ['check-delete-stock'], submit: ['check-delete-confirm'], url: 'delete /checks/stock' },
    { name: '修改檢查', page: caseOf('檢查分頁'), open: [openRow('庫存')], submit: ['check-save'], url: 'put /checks/stock' },
    { name: '修改事件', page: caseOf('事件分頁'), open: [openRow('過帳')], submit: ['event-save'], url: 'put /events/post' },
    { name: '新增欄位', page: caseOf('模組設計'), open: ['add-field'], submit: [() => component('FieldEditorDialog').findComponent({ name: 'I18nTextInput' }).vm.$emit('update:modelValue', zh('新欄')), 'field-save'], url: 'post /modules/m/fields' },
    { name: '刪除事件', page: caseOf('事件分頁'), open: ['event-delete-post'], submit: ['event-delete-confirm'], url: 'delete /events/post' },
    { name: '單據補連動', page: RECORD, open: ['catch-up-e'], submit: ['catch-up-run'], url: 'post /records/5/catch-up' },
    { name: '維運事件結案', page: caseOf('維運事件'), open: [() => find('incident-resolve-7') ?? find('incident-more-7')!.click(), 'incident-resolve-7'], submit: ['incident-resolve-confirm'], url: 'post /system/ops/incidents/7/resolve' },
    { name: '刪除轉換', page: CONVERSIONS, open: ['conversion-delete-q2o'], submit: ['conversion-delete-confirm'], url: 'delete /conversions/q2o' },
  ];
  it.each(REOPENED.flatMap((x) => [{ ...x, how: '成功', reply: { id: 9, groupIds: [], version: 1 } as unknown }, { ...x, how: '失敗', reply: BOOM as unknown }]))('$name，$how ，晚到：框已經關掉再開，不關掉新的、不寫錯誤、不導頁', async (x) => {
    await mountAt(x.page);
    if (x.page.before) await run(x.page.before);
    const late = hold(() => x.reply);
    replies[x.url] = late.reply;
    await run(x.open);
    await isOpen();
    await run(x.submit);
    await vi.waitFor(() => expect(calls.some((c) => `${c.method} ${c.url}` === x.url), `沒有送出 ${x.url}；${calls.slice(-3).map((c) => `${c.method} ${c.url}`).join()}；畫面：${text().slice(-300)}`).toBe(true));
    await run([shut]);
    await settle();
    await run(x.open);
    await isOpen();
    const { fullPath } = router.currentRoute.value;
    expect(opened()).toBe(1);
    late.release();
    await settle();
    await flushPromises();
    expect(opened(), '新開的框被關掉').toBe(1);
    expect([...document.body.querySelectorAll('.q-dialog')].map((d) => d.textContent).join()).not.toContain('boom');
    expect(router.currentRoute.value.fullPath).toBe(fullPath);
    if (x.reply === BOOM) await vi.waitFor(() => expect(notices()).not.toBe(''));
  });

  it.each([['儲存失敗', 'print-save', 'put', BOOM], ['移除成功', 'print-remove', 'delete', {}]] as const)('列印範本甲的%s晚到：已經選了乙，乙的編輯留著、不寫上甲的錯誤', async (_how, button, method, reply) => {
    const defs = ['甲範本', '乙範本'].map((n, i) => ({ key: `t${i}`, name: zh(n), body: '<p></p>', active: true }));
    await mountAt(withData(caseOf('列印分頁'), { '/modules/m/print-templates/definitions': defs }));
    const late = hold(() => reply);
    const url = `${method} /modules/m/print-templates/t0`;
    replies[url] = late.reply;
    await run(['print-item-t0', button]);
    if (button === 'print-remove') await run([() => [...document.querySelectorAll<HTMLElement>('.q-dialog .q-btn')].at(-1)!.click()]);
    await vi.waitFor(() => expect(calls.map((c) => `${c.method} ${c.url}`)).toContain(url));
    await run(['print-item-t1']);
    late.release();
    await settle();
    await flushPromises();
    expect(shown()).toContain('乙範本');
    expect(find('print-editor')).not.toBeNull();
    expect(find('print-errors')).toBeNull();
  });

  it('已刪除的記錄：還原甲的結果晚到，已經打開乙的預覽，不關掉', async () => {
    const batch = (id: number, title: string) => ({ id, recordId: id, title, alsoDeleted: 0, deletedBy: 'a', deletedUtc: '2026-11-01T00:00:00Z', daysLeft: 3, rowVersion: 'r' });
    const two = [batch(1, '單據甲'), batch(2, '單據乙')];
    await mountAt(withData(caseOf('已刪除的記錄'), { '/modules/m/deleted-batches': { items: two, totalCount: 2, currentPage: 1, pagesSize: 20 }, '/deleted-batches/2': { batch: two[1], record: recordOf(2) } }));
    const late = hold(() => ({ recordId: 1, moduleKey: 'm', skippedRelinks: [], hiddenSkipped: 0 }));
    replies['post /deleted-batches/1/restore'] = late.reply;
    await run(['restore-1']);
    await vi.waitFor(() => expect(calls.map((c) => `${c.method} ${c.url}`)).toContain('post /deleted-batches/1/restore'));
    await run(['deleted-open-2']);
    await isOpen();
    late.release();
    await settle();
    expect(wrapper!.findAllComponents({ name: 'QDialog' }).some((d) => d.props('modelValue'))).toBe(true);
  });

  it('積木包刪除成功晚到：已經在看另一個積木包，不離開那一頁', async () => {
    const x = caseOf('積木包詳細（已關閉）');
    await mountAt(withData(x, { '/apps/crm/delete-check': { canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 }, clearedValues: 0, purgedTotal: 0, cleared: [], orphaned: [], reports: [] } }));
    const late = hold(() => ({ warnings: [] }));
    replies['delete /apps/crm'] = late.reply;
    await run(['app-delete']);
    await vi.waitFor(() => expect(find('app-delete-confirm')).not.toBeNull());
    await run(['app-delete-confirm', 'app-delete-submit']);
    await vi.waitFor(() => expect(sent('delete', '/apps/crm')).toHaveLength(1));
    await router.push(x.other!);
    await settle();
    late.release();
    await settle();
    await flushPromises();
    expect(router.currentRoute.value.path).toBe(x.other);
    await vi.waitFor(() => expect(notices()).toContain('客戶管理'));
  });

  it('流程刪除成功晚到：已經在看另一條流程、或離開整頁，都不帶走；還在同一條就回清單', async () => {
    const x = caseOf('流程設計');
    for (const leave of [x.other!, '/elsewhere', null]) {
      await mountAt(x);
      const late = hold(() => null);
      replies['delete /approval-flows/po'] = late.reply;
      await run([() => component('DesignerToolbar').vm.$emit('deleteFlow')]);
      await isOpen();
      await click(() => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].at(-1)!.click());
      await vi.waitFor(() => expect(sent('delete', '/approval-flows/po')).toHaveLength(1));
      if (leave) await router.push(leave);
      replies['/approval-flows/po'] = () => GONE; // 刪掉之後重抓這一條就是 404
      late.release();
      await settle();
      await flushPromises();
      if (leave) expect(router.currentRoute.value.path).toBe(leave);
      else await vi.waitFor(() => expect(router.currentRoute.value.path).not.toBe(x.path));
      wrapper!.unmount();
      clearBody();
    }
  });

  it.each([
    ['複製成功', 'report-copy', 'post /reports/7/copy', { id: 9 }, zhTW.reports.copiedAfterLeaving], ['複製失敗', 'report-copy', 'post /reports/7/copy', BOOM, `{name}：${zhTW.reports.saveFailed}`],
    ['刪除成功', 'report-delete', 'delete /reports/7', null, zhTW.reports.deletedAfterLeaving], ['刪除失敗', 'report-delete', 'delete /reports/7', BOOM, `{name}：${zhTW.reports.saveFailed}`],
  ] as const)('報表%s晚到：換到另一份、或離開整頁，都只說一句，不導頁', async (_how, button, url, reply, says) => {
    for (const to of ['/reports/8', '/elsewhere']) {
      endSessionNotices();
      await mountAt(button === 'report-copy' ? withData(REPORT, { '/reports/7': { ...(REPORT.data['/reports/7'] as object), isOwner: false } }) : REPORT);
      const late = hold(() => reply);
      replies[url] = late.reply;
      await run(button === 'report-delete' ? [button, 'delete-confirm'] : [button]);
      await vi.waitFor(() => expect(calls.some((c) => `${c.method} ${c.url}` === url)).toBe(true));
      await router.push(to);
      late.release();
      await settle();
      await flushPromises();
      expect(router.currentRoute.value.path).toBe(to);
      await vi.waitFor(() => expect(notices()).toContain(says.replace('{name}', '甲報表')));
      wrapper!.unmount();
      clearBody();
    }
  });

  it('系統政策：存到一半被收回，剩下的不送，說出存了哪些、哪些沒存', async () => {
    const policy = (code: string) => ({ code, category: 'form', kind: 'integer', scope: 'system', unit: 'count', value: null, factory: 4, effective: 4, min: 1, max: 9 });
    const codes = ['form.maxColumns', 'approval.maxCommentLength', 'task.maxTasksPerRule'];
    await mountAt(withData(caseOf('系統政策'), { '/system/policies': codes.map(policy) }));
    for (const code of codes) {
      const el = document.querySelector<HTMLInputElement>(`[data-testid="policy-row-${code}"] input`)!;
      el.value = '3';
      el.dispatchEvent(new Event('input'));
      await flushPromises();
    }
    replies[`put /system/policies/${codes[0]}`] = () => { replies['get /system/policies'] = () => DENIED; return { ...policy(codes[0]!), value: 3, effective: 3 }; };
    await click('policy-save-form');
    const name = (i: number) => codes[i]!.split('.').reduce((o: unknown, k) => (o as Record<string, unknown>)[k], zhTW.policies.items) as { name: string };
    await vi.waitFor(() => expect(notices()).toContain(`已儲存：${name(0).name}`));
    expect(notices()).toContain(`沒有儲存：${name(1).name}、${name(2).name}`);
    expect(calls.filter((c) => c.method === 'put').map((c) => c.url)).toEqual([`/system/policies/${codes[0]}`]);
  });
});

describe('規則二：名單這次開框被拒過，就不再送出那個欄位，重開才恢復（必修 1–3）', () => {
  const GROUP = withData(caseOf('群組'), { '/admin/groups': [groupOf(1, '業務', ['amy2'])], '/admin/users': [userOf('amy2', '甲'), userOf('bob', '乙')] });
  const USER = withData(caseOf('使用者'), { '/admin/users': [userOf('bob', '鮑伯')], '/groups': [{ id: 1, key: 'g1', name: zh('業務') }, { id: 2, key: 'g2', name: zh(S) }] });
  const SHARE = withData(REPORT, { '/reports/share-targets': [{ id: 1, name: zh(S) }] });
  const privilege = () => {
    const editor = wrapper!.findComponent({ name: 'SystemPrivilegesEditor' });
    editor.vm.$emit('update:modelValue', { ...editor.props('modelValue'), permissionAdmin: true });
  };
  const bodies = (method: string, url: string) => calls.filter((c) => c.method === method && c.url === url).map(bodyOf);
  interface List {
    name: string; page: Page;
    /** 打開框、改名單、改一個排在名單後面才送的欄位。 */
    open: Step[]; change: Step[]; later: Step[];
    /** 名單的查詢；名單欄位被拒前後的元件；送出名單與後段的請求。 */
    list: string; field: string; put: string; after: string; save: string; error: string;
    /** 送出的名單；改之前與改之後。 */
    ids: (body: unknown) => unknown; changed: unknown; notSaved: string;
  }
  const LISTS: List[] = [
    { name: '群組的成員', page: GROUP, open: ['group-row-1'], change: ['member-amy2', 'member-bob'], later: [privilege], list: '/admin/users', field: 'member-bob', put: '/admin/groups/1/members', after: '/admin/groups/1/system-privileges', save: 'group-save', error: 'group-error', ids: (b) => (b as { userIds: string[] }).userIds, changed: ['bob'], notSaved: zhTW.groups.membersNotSaved },
    { name: '使用者的群組', page: USER, open: ['user-row-bob'], change: [pick('user-groups', [2])], later: [privilege], list: '/groups', field: 'user-groups', put: '/admin/users/bob', after: '/admin/users/bob/system-privileges', save: 'user-save', error: 'user-error', ids: (b) => (b as { groupIds: number[] }).groupIds, changed: [2], notSaved: zhTW.users.groupsNotSaved },
  ];
  const puts = (x: List) => bodies('put', x.put).map(x.ids);
  /** 名單欄位停用，並說明要重開。 */
  const locked = (x: List, when: string) => {
    expect(find(x.field), when).toBeNull();
    expect(text(), when).toContain(zhTW.dynamic.reopenToEdit);
  };
  const deny = async (url: string) => { replies[url] = () => DENIED; await client.refetchQueries({ predicate: (q) => q.isActive() }); await flushPromises(); };
  const allow = async (url: string) => { replies[url] = undefined; await client.refetchQueries({ predicate: (q) => q.isActive() }); await flushPromises(); };

  it.each(LISTS.flatMap((x) => (['送出後還沒回來時', '存好之後重抓時'] as const).flatMap((at) => [true, false].map((recovered) => ({ x, at, recovered, name: x.name })))))(
    '$name：$at 名單被拒（後段失敗前恢復：$recovered）→ 後段失敗 → 重試，名單只送過使用者改的那一次', async ({ x, at, recovered }) => {
      await mountAt(x.page);
      await run([...x.open, ...x.change, ...x.later]);
      const late = hold(() => null);
      replies[`put ${x.put}`] = at === '送出後還沒回來時' ? late.reply : () => { replies[x.list] = () => DENIED; return null; };
      const held = hold(() => BOOM);
      replies[`put ${x.after}`] = held.reply;
      await click(x.save);
      await vi.waitFor(() => expect(puts(x)).toHaveLength(1));
      if (at === '送出後還沒回來時') {
        await deny(x.list);
        locked(x, '被拒');
        if (recovered) replies[x.list] = undefined;   // 存好之後的重抓就已經恢復：比呼叫端的成功回呼更早
        late.release();
      }
      await vi.waitFor(() => expect(bodies('put', x.after)).toHaveLength(1));
      if (recovered) await allow(x.list);
      held.release();
      await vi.waitFor(() => expect(find(x.error)).not.toBeNull());
      locked(x, '後段失敗');
      replies[`put ${x.after}`] = undefined;
      await click(x.save);
      await noDialog('重試成功');
      expect(puts(x)).toEqual([x.changed]);
      expect(bodies('put', x.after)).toHaveLength(2);
      await vi.waitFor(() => expect(notices()).not.toBe(''));
      expect(notices(), '名單其實存好了').not.toContain(x.notSaved);
    });

  it.each(LISTS.flatMap((x) => [true, false].map((recovered) => ({ x, recovered, name: x.name }))))(
    '$name：改了沒存 → 被拒（恢復：$recovered）→ 存，不送名單、說出沒存；重開後可以改、照改的送', async ({ x, recovered }) => {
      await mountAt(x.page);
      await run([...x.open, ...x.change, ...x.later]);
      await fail(x.list);
      locked(x, '被拒');
      expect(shown()).not.toContain(S);
      if (recovered) await recover(x.list);
      locked(x, recovered ? '恢復' : '還被拒');
      await click(x.save);
      await noDialog('存檔後');
      expect(puts(x)).toEqual([]);
      expect(bodies('put', x.after)).toHaveLength(1);
      await vi.waitFor(() => expect(notices()).toContain(x.notSaved));
      await recover(x.list);
      await run([...x.open, ...x.change]);
      await click(x.save);
      await noDialog('重開後存檔');
      expect(puts(x)).toEqual([x.changed]);
    });

  it.each(LISTS)('$name：開框之前就被拒，讀到之前鎖著；讀到之後可以改、照改的送；又被拒就鎖到重開', async (x) => {
    await mountAt(x.page);
    await fail(x.list);
    await run(x.open);
    await isOpen();
    locked(x, '開框時被拒');
    await recover(x.list);
    await run(x.change);
    await click(x.save);
    await noDialog('存檔後');
    expect(puts(x)).toEqual([x.changed]);
    await run(x.open);
    await fail(x.list);
    await recover(x.list);
    locked(x, '開著的時候又被拒過');
  });

  it.each(LISTS)('$name：名單沒存、後段又失敗，不能說名單已儲存', async (x) => {
    await mountAt(x.page);
    await run([...x.open, ...x.change, ...x.later]);
    await fail(x.list);
    replies[`put ${x.after}`] = () => BOOM;
    await click(x.save);
    await vi.waitFor(() => expect(find(x.error)).not.toBeNull());
    expect(find(x.error)!.textContent).not.toContain(zhTW.systemPrivileges.partialSaved.split('{')[0]);
  });

  describe('使用者：帳號資料要帶整份群組，只有使用者改過才送', () => {
    const others = (groupIds: number[]) => { replies['/admin/users'] = () => [{ ...userOf('bob', '鮑伯'), groupIds }]; return refetch(); };
    const admin = () => wrapper!.findAllComponents({ name: 'QToggle' }).find((c) => c.attributes('data-testid') === 'user-admin')!.vm.$emit('update:modelValue', true);

    it.each([false, true])('別人同時改了群組，這裡只改系統權限：不送帳號資料（群組名單被拒：%s）', async (denied) => {
      await mountAt(USER);
      await run(['user-row-bob', privilege]);
      await others([1, 2]);
      if (denied) await fail('/groups');
      await click('user-save');
      await noDialog('存檔後');
      expect(bodies('put', '/admin/users/bob')).toEqual([]);
      expect(bodies('put', '/admin/users/bob/system-privileges')).toHaveLength(1);
      expect(notices()).not.toContain(zhTW.users.groupsNotSaved);
    });

    it.each([false, true])('別人同時改了群組，這裡改名稱或系統管理員：帶最新讀到的群組（群組名單被拒：%s）', async (denied) => {
      for (const change of [() => input('user-name', '鮑伯二'), admin]) {
        await mountAt(USER);
        await run(['user-row-bob', change]);
        await others([1, 2]);
        if (denied) await fail('/groups');
        await click('user-save');
        await noDialog('存檔後');
        expect(bodies('put', '/admin/users/bob').map((b) => (b as { groupIds: number[] }).groupIds)).toEqual([[1, 2]]);
        wrapper!.unmount();
        clearBody();
      }
    });

    it('別人同時改了群組，這裡也改了群組：照使用者選的送', async () => {
      await mountAt(USER);
      await run(['user-row-bob', pick('user-groups', [2])]);
      await others([1, 3]);
      await click('user-save');
      await noDialog('存檔後');
      expect(bodies('put', '/admin/users/bob').map((b) => (b as { groupIds: number[] }).groupIds)).toEqual([[2]]);
    });

    it('讀不到最新的群組：帳號資料不送、說出來，其他資料照存；讀得到後重試只補帳號資料', async () => {
      await mountAt(USER);
      await run(['user-row-bob', () => input('user-name', '鮑伯二'), privilege]);
      await fail('/groups');
      await fail('/admin/users', BOOM);
      await click('user-save');
      await vi.waitFor(() => expect(find('user-error')?.textContent).toContain(zhTW.users.accountNotSaved));
      expect(bodies('put', '/admin/users/bob')).toEqual([]);
      expect(bodies('put', '/admin/users/bob/system-privileges')).toHaveLength(1);
      await others([1, 2]);
      await click('user-save');
      await noDialog('重試成功');
      expect(bodies('put', '/admin/users/bob')).toEqual([{ displayName: '鮑伯二', groupIds: [1, 2], isSystemAdmin: false }]);
      expect(bodies('put', '/admin/users/bob/system-privileges')).toHaveLength(1);
    });

    it('新增使用者：選好群組後名單被拒，帳號照建、不帶群組，並說出群組沒存', async () => {
      await mountAt(USER);
      await run(['user-create', () => input('user-id', 'new1'), () => input('user-name', '新人'), () => input('user-password', 'Password-1'), pick('user-groups', [2])]);
      await fail('/groups');
      await recover('/groups');
      await click('user-save');
      await noDialog('存檔後');
      expect(bodies('post', '/admin/users')).toEqual([expect.objectContaining({ userId: 'new1', groupIds: [] })]);
      await vi.waitFor(() => expect(notices()).toContain(zhTW.users.groupsNotSaved));
    });
  });

  describe('報表分享：名單是唯一的內容，被拒過就不能再送', () => {
    const PUT = '/reports/7/shares';
    const shares = () => bodies('put', PUT).map((b) => (b as { groupIds: number[] }).groupIds);

    it.each([true, false])('改了沒存 → 被拒（恢復：%s）：名稱收掉、不能儲存；重開後照最新的分享起算', async (recovered) => {
      await denySecondary(SHARE, ['report-share', 'share-group-1'], '/reports/share-targets', S);
      if (recovered) await recover('/reports/share-targets');
      expect(shown()).not.toContain(S);
      expect(text()).toContain(zhTW.dynamic.reopenToEdit);
      expect(disabled('share-save')).toBe(true);
      replies['/reports/7'] = () => ({ ...(SHARE.data['/reports/7'] as object), sharedGroupIds: [1] });   // 別人同時分享給甲
      replies['/reports/share-targets'] = undefined;
      await refetch();
      expect(disabled('share-save'), '框還開著').toBe(true);
      await click('share-cancel');
      await noDialog('取消');
      await click('report-share');
      await vi.waitFor(() => expect(find('share-group-1')?.getAttribute('aria-checked')).toBe('true'));
      await click('share-save');
      await noDialog('重開後儲存');
      expect(shares()).toEqual([[1]]);
    });

    it.each([true, false])('送出途中被拒（回來前恢復：%s），那一次成功就照常關框，不會再用舊選取送一次', async (recovered) => {
      await mountAt(SHARE);
      await run(['report-share', 'share-group-1']);
      const late = hold(() => null);
      replies[`put ${PUT}`] = late.reply;
      await click('share-save');
      await vi.waitFor(() => expect(shares()).toHaveLength(1));
      await deny('/reports/share-targets');
      if (recovered) await allow('/reports/share-targets');
      await isOpen('還沒回來，框留著');
      late.release();
      await noDialog('那一次成功');
      expect(shares()).toEqual([[1]]);
      await vi.waitFor(() => expect(notices()).toContain(zhTW.reports.shareSaved));
    });

    it('送出途中被拒又恢復，那一次失敗：框留著顯示錯誤，不能再送', async () => {
      await mountAt(SHARE);
      await run(['report-share', 'share-group-1']);
      const late = hold(() => BOOM);
      replies[`put ${PUT}`] = late.reply;
      await click('share-save');
      await vi.waitFor(() => expect(shares()).toHaveLength(1));
      await deny('/reports/share-targets');
      await allow('/reports/share-targets');
      late.release();
      await vi.waitFor(() => expect(find('share-error')).not.toBeNull());
      expect(disabled('share-save')).toBe(true);
      expect(shares()).toEqual([[1]]);
    });
  });
});

// ─────────────────────────── 規則三：被拒後不再出現舊名稱，也不能送出 ───────────────────────────
const LOCK = caseOf('期間鎖定');
const lockGroup = (LOCK.data['/period-locks'] as { groups: object[] }).groups[0]!;
const preview = (k: 'groups' | 'masters') => {
  const group = { code: 'sales', name: zh('業務'), reason: 'new', choice: { mode: 'map', groupId: 1 } };
  const base = caseOf('積木包更新').data['/apps/crm/upgrade/preview'] as { items: object[] };
  return { ...base, groups: k === 'groups' ? [group] : [], masters: k === 'masters' ? [{ id: 'customer', name: zh('客戶主檔'), fromVersion: '1', toVersion: '2', hasBaseline: true, groups: [group], items: [], counts: {} }] : [] };
};
const OPENING = { ...(caseOf('積木包清單').data['/apps/packages/mes/preview'] as object), groups: [{ code: 'sales', name: zh('業務'), suggestion: 'map', suggestedGroupId: 1 }] };
const APP = caseOf('積木包詳細');
interface Name { name: string; page: Page; steps: Step[]; url: string; submit?: string; never?: string; /** 送出整份名單的框：恢復後還是不能送，重開才行。值是關掉它的步驟；沒有關閉鈕的是離開再回來。 */ reopen?: Step[] | 'page'; /** 被拒後還在的東西：整塊消失不算通過。 */ stays?: string; /** 不是對話框，直接在分頁上。 */ inline?: boolean }
/** 沒有 testid 的取消鈕。 */
const cancel = () => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].find((b) => b.textContent!.trim() === zhTW.dynamic.cancel)!.click();
const DASHBOARD = { id: 1, name: zh('甲'), layout: { cards: [] }, groupIds: [1], version: 1 };
const MAPPED = { modules: [], fields: [], options: [], notApplied: [], skipped: [], substitutions: [] };
const NAMES: Name[] = [
  { name: '儀表板的指派群組', page: withData(caseOf('儀表板管理'), { '/admin/groups': [groupOf(1, S)], '/admin/dashboards/1': DASHBOARD }), steps: [], url: '/admin/groups', submit: 'admin-save-assign', never: 'put /admin/dashboards/1/assignments', reopen: ['admin-dashboard-2', 'admin-dashboard-1'] },
  { name: '開啟積木包', page: withData(caseOf('積木包清單'), { '/apps/packages/mes/preview': OPENING, '/admin/groups': [groupOf(1, S)] }), steps: ['app-open', pick('open-group-choice', 'map:1')], url: '/admin/groups', submit: 'open-confirm', never: 'post /apps/packages/mes/open', reopen: ['open-cancel'] },
  { name: '更新積木包（只有應用程式自己的群組）', page: withData(caseOf('積木包更新'), { '/apps/crm/upgrade/preview': preview('groups'), '/admin/groups': [groupOf(1, S)] }), steps: [], url: '/admin/groups', submit: 'upgrade-apply', never: 'post /apps/crm/upgrade', reopen: 'page' },
  { name: '更新積木包（共用主檔的群組）', page: withData(caseOf('積木包更新'), { '/apps/crm/upgrade/preview': preview('masters'), '/admin/groups': [groupOf(1, S)] }), steps: [], url: '/admin/groups', submit: 'upgrade-apply', never: 'post /apps/crm/upgrade', reopen: 'page' },
  { name: '期間鎖定的群組', page: withData(LOCK, { '/period-locks': { ...(LOCK.data['/period-locks'] as object), groups: [{ ...lockGroup, lockGroups: [1], unlockGroups: [] }] }, '/groups': [{ id: 1, key: 'g1', name: zh(S) }] }), steps: ['period-lock-edit-g'], url: '/groups', submit: 'period-lock-save', never: 'put /period-locks/g', reopen: [cancel] },
  { name: '調整群組對應', page: withData(APP, { '/admin/groups': [groupOf(1, S), groupOf(7, '業務部')], '/app-group-maps/crm/preview': MAPPED, 'put /app-group-maps/crm/sales': MAPPED }), steps: ['group-map-adjust', pick('group-map-target', 'map:1')], url: '/admin/groups', submit: 'group-map-apply', never: 'put /app-group-maps/crm/sales', reopen: [cancel] },
  { name: '變更通知的收件群組', page: withData(APP, { '/apps/crm': appOf('crm', '客戶管理', { integrations: [{ ...(APP.data['/apps/crm'] as { integrations: object[] }).integrations[0]!, notifyEvents: [{ event: 'e1', name: zh('變更'), groups: [{ id: 1, name: zh('收件') }], missing: [], token: 't' }] }] }), '/admin/groups': [groupOf(1, S)] }), steps: ['integration-notify-adjust'], url: '/admin/groups', submit: 'integration-notify-save', never: 'put /apps/crm/integrations/i1/events/e1/notify', reopen: [cancel] },
  {
    name: '狀態可修改的群組', url: '/groups', steps: [pick('state-edit-group-ids-11', [1])], inline: true, stays: 'workflow-status-field', submit: 'save-workflow', never: 'put /modules/m/workflow',
    page: withData(caseOf('狀態流程分頁'), { '/modules/m/workflow': { ...(caseOf('狀態流程分頁').data['/modules/m/workflow'] as object), states: [11, 12].map((optionId) => ({ optionId, readOnly: false, editGroupIds: [1] })), transitions: [{ from: 11, to: 12, groupIds: [] }] }, '/groups': [{ id: 1, key: 'g1', name: zh(S) }] }),
  },
  {
    name: '報表設計的資料來源', url: '/reports/catalog', steps: [],
    page: { name: '', load: () => import('./reports/ReportDesignerPage.vue'), path: '/reports/7/edit', route: '/reports/:id(\\d+)/edit', data: { '/reports/7': REPORT.data['/reports/7'], '/reports/catalog': [{ key: 'm', name: S }], '/reports/catalog/m': { fields: [], via: [], children: [] }, '/reports/preview': RESULT } },
  },
];

/** 設計器的編輯框：選單在框裡被選過一次之後，名稱就留在 QSelect 自己的快取；依賴的模組被拒後框還開著，名稱不能再出現。 */
const openItem = (name: string) => () => [...document.querySelectorAll<HTMLElement>('.q-item, tr')].find((e) => e.textContent!.includes(name))!.click();
/** 沒有 testid 的下拉用標籤找。 */
const pickLabelled = (label: string, value: unknown) => async () => {
  await vi.waitFor(() => expect(wrapper!.findAllComponents({ name: 'QSelect' }).some((c) => c.props('label') === label), `找不到下拉 ${label}`).toBe(true));
  wrapper!.findAllComponents({ name: 'QSelect' }).find((c) => c.props('label') === label)!.vm.$emit('update:modelValue', value);
  await flushPromises();
};
const numberField = (id: number, label: string) => ({ ...field(id, 'decimal', label), status: 'Active' });
const withField = <M extends { blocks: { fields: unknown[] }[] }>(m: M, f: unknown) => ({ ...m, blocks: m.blocks.map((b) => ({ ...b, fields: [...b.fields, f] })) });
const target = { ...moduleOf('t', '目標'), status: 'Active' };
const EVENTS = withData(caseOf('事件分頁'), {
  '/modules': [{ ...target, name: zh(S) }, { ...target, key: 'd', detailOf: 'm', name: zh(S) }], '/modules/t': withField(target, numberField(9, S)), '/modules/d': withField({ ...target, key: 'd' }, numberField(8, S)), '/policies': { values: {} },
  '/events': [{ key: 'post', name: zh('過帳'), sourceModuleKey: 'm', active: true, definition: { trigger: { on: 'create' }, effects: [{ code: 'a', kind: 'create', targetModuleKey: 't', set: [{ to: 9, const: 1, allowHiddenSource: false }] }] } }],
});
const line = (key: string, detailOf: string) => ({ ...moduleOf(key, '明細'), status: 'Active', detailOf });
const WITH_LINES = withData(caseOf('單據轉換'), {
  '/modules': [{ ...moduleOf('a', '報價'), status: 'Active' }, { ...moduleOf('b', '訂單'), status: 'Active' }, line('c', 'a'), line('d', 'b')], '/modules/c': line('c', 'a'), '/modules/d': line('d', 'b'),
  '/modules/c/conversion-where-options': [{ label: '本身', fields: [{ fieldId: 3, label: S, options: [] }] }],
  '/modules/c/conversion-group-options': { sources: [{ label: '本身', fields: [{ fieldId: 3, label: '供應商', kind: 'x' }] }], targets: [], maxKeys: 3 },
  '/conversions': [{ key: 'q2o', name: zh('報價轉訂單'), sourceModuleKey: 'a', targetModuleKey: 'b', active: true, definition: {
    sourceStates: [], header: { sourceFieldId: 1, copy: [] },
    lines: { sourceModuleKey: 'c', targetModuleKey: 'd', sourceLineFieldId: 1, quantity: { from: 1, to: 1 }, copy: [], where: { fieldId: 3, optionIds: [] }, groupBy: [{ fieldId: 3 }] },
  } }],
});
const moduleS = (key: string) => ({ ...moduleOf(key, S), status: 'Active' });
const IN_EDITORS: Name[] = [
  { name: '檢查：經參照比較的欄位', page: withData(caseOf('檢查分頁'), { '/modules/m': withField(tabModule, numberField(9, S)) }), steps: [openItem('庫存'), () => wrapper!.findAllComponents({ name: 'QBtnToggle' }).find((c) => c.attributes('data-testid') === 'check-limit-kind')!.vm.$emit('update:modelValue', 'via'), pick('check-limit-via', 4), pick('check-limit-via-field', 9)], url: '/modules/m', stays: 'check-limit-via-field' },
  { name: '事件：目標模組', page: withData(EVENTS, { '/modules/t': target }), steps: [openItem('過帳'), pick('effect-0-target', 't'), pick('effect-0-target', null), pick('effect-0-target', 't')], url: '/modules', stays: 'effect-0-target' },
  { name: '事件：目標模組的欄位', page: withData(EVENTS, { '/modules': [target] }), steps: [openItem('過帳'), pick('set-0-0-to', null), pick('set-0-0-to', 9)], url: '/modules/t', stays: 'effect-0-target' },
  { name: '轉換：來源模組', page: withData(caseOf('單據轉換'), { '/modules': [moduleS('a'), { ...moduleOf('b', '訂單'), status: 'Active' }] }), steps: ['conversion-create', pickLabelled(zhTW.docflow.conversion.source, 'a')], url: '/modules', stays: 'conversion-save' },
  { name: '轉換：表頭來源欄位', page: withData(caseOf('單據轉換'), { '/modules/b': withField({ ...moduleOf('b', '訂單'), status: 'Active' }, { ...field(9, 'reference', S), status: 'Active', config: { ...field(9).config, refTarget: { kind: 'module', key: 'a' } } }) }), steps: ['conversion-row-q2o', pick('conversion-header-source-field', null), pick('conversion-header-source-field', 9)], url: '/modules/b', stays: 'conversion-header-source-field' },
  { name: '轉換：只轉符合條件的明細', page: WITH_LINES, steps: ['conversion-row-q2o', pick('conversion-where-field', null), pick('conversion-where-field', 3)], url: '/modules/c/conversion-where-options', stays: 'conversion-where-field' },
  {
    name: '轉換：依欄位分組', url: '/modules/c/conversion-group-options', stays: 'conversion-group-field-0',
    page: withData(WITH_LINES, { '/modules/c/conversion-where-options': [], '/modules/c/conversion-group-options': { sources: [{ label: S, fields: [{ fieldId: 3, label: S, kind: 'x' }] }], targets: [], maxKeys: 3 } }),
    steps: ['conversion-row-q2o', pick('conversion-group-field-0', '0:4'), pick('conversion-group-field-0', '0:3')],
  },
  { name: '欄位：參照的目標模組', page: withData(caseOf('模組設計'), { '/modules': [moduleS('t')], '/modules/t': target }), steps: ['add-field', pickLabelled(zhTW.designer.fieldType, 'reference'), pickLabelled(zhTW.designer.reference.target, 't')], url: '/modules', stays: 'field-save' },
];

describe('規則三：名單被拒後，選好的名稱不再出現，也不能照它送出', () => {
  it.each([...NAMES, ...IN_EDITORS])('$name', async (x) => {
    await denySecondary(x.page, x.steps, x.url, S, undefined, x.inline);
    const sends = () => calls.filter((c) => `${c.method} ${c.url}` === x.never);
    const blocked = async (when: string) => {
      if (!x.submit) return;
      expect(disabled(x.submit), when).toBe(true);
      await click(x.submit);
      expect(x.never ? sends() : [], `${when}：送出了 ${x.never}`).toEqual([]);
    };
    await vi.waitFor(() => expect(shown()).not.toContain(S));
    if (x.stays) expect(find(x.stays), `${x.stays} 也不見了；畫面：${text()}`).not.toBeNull();
    await blocked('被拒');
    await fail(x.url, BOOM);
    expect(shown()).not.toContain(S);
    await blocked('接著讀取失敗');
    await recover(x.url);
    if (!x.submit) return;
    if (x.reopen) {
      await blocked('恢復了，還沒重開');
      expect(text()).toContain(zhTW.dynamic.reopenToEdit);
      if (x.reopen === 'page') await leaveAndReturn(x.page.path);
      else await run(x.reopen);
      await run(x.steps);
      await settle();
    }
    await vi.waitFor(() => expect(disabled(x.submit!)).toBe(false));
    await click(x.submit);
    if (x.submit === 'upgrade-apply') await click('upgrade-confirm-ok');
    await vi.waitFor(() => expect(sends(), `應該送得出 ${x.never}`).toHaveLength(1));
  });

  // 狀態流程、權限是分頁上整份的草稿，不是開關的框：名單被拒時不能存，但沒有程式去改草稿，恢復後送的就是畫面上的那一份，所以不鎖到重開
  it('狀態流程、權限：名單被拒又恢復，改了沒存的還在，照畫面上的送', async () => {
    const flow = NAMES.find((x) => x.submit === 'save-workflow')!;
    await mountAt(withData(flow.page, { '/groups': [1, 2].map((id) => ({ id, key: `g${id}`, name: zh(`群組${id}`) })) }));
    await run([pick('state-edit-group-ids-11', [1, 2])]);
    await fail('/groups');
    await click('save-workflow');
    await recover('/groups');
    await click('save-workflow');
    const workflows = sent('put', '/modules/m/workflow').map((c) => (bodyOf(c) as { states: { optionId: number; editGroupIds?: number[] }[] }).states.find((s) => s.optionId === 11)!.editGroupIds);
    expect(workflows).toEqual([[1, 2]]);
    wrapper!.unmount();
    clearBody();

    const Tab = (await import('src/presentation/dynamic/permissions/PermissionsTab.vue')).default;
    await mountAt({ load: () => Promise.resolve({ default: { render: () => h(Tab, { moduleKey: 'm' }) } }), path: '/p', route: '/p', data: {
      '/modules/m/permissions': { groups: [], users: [], fields: [], options: [] }, '/groups': [{ id: 1, key: 'g1', name: zh('業務'), members: [] }],
    } });
    await click('g-1-read');
    await fail('/groups');
    expect(find('save-permissions')).toBeNull();
    await recover('/groups');
    await click('save-permissions');
    expect(sent('put', '/modules/m/permissions').map((c) => (bodyOf(c) as { groups: unknown[] }).groups)).toEqual([[expect.objectContaining({ groupId: 1, privileges: expect.objectContaining({ read: true }) })]]);
  });

  it.each(['groups', 'masters'] as const)('更新積木包：確認框開著時群組名單（%s）被拒，確認框收掉，不送出', async (k) => {
    await denySecondary(withData(caseOf('積木包更新'), { '/apps/crm/upgrade/preview': preview(k), '/admin/groups': [groupOf(1, S)] }), ['upgrade-apply'], '/admin/groups', S);
    await noDialog('群組名單被拒');
    expect(calls.filter((c) => c.method === 'post' && !c.url.endsWith('/preview'))).toEqual([]);
    await recover('/admin/groups');
    await noDialog('恢復');
  });

  it('儀表板加卡片：選好報表後名單被拒，選取清掉、不能確定；恢復後要重選', async () => {
    await denySecondary(withData(caseOf('儀表板管理'), { '/reports': [{ id: 3, name: zh(S), ownerName: 'a', isOwner: true, sharedGroupIds: [], viz: 'bar' }] }), ['admin-add-card', 'add-report-3'], '/reports', S);
    expect(shown()).not.toContain(S);
    expect(disabled('add-confirm')).toBe(true);
    await recover('/reports');
    await vi.waitFor(() => expect(shown()).toContain(S));
    expect(disabled('add-confirm')).toBe(true);
  });

  it('從範本建立：選好範本後清單被拒，範本內容收掉', async () => {
    const tpl = { key: 't', name: zh(S), source: 'builtIn', modules: [{ code: 'a', key: 'a', name: zh('模組甲'), fields: [] }] };
    await denySecondary(withData(caseOf('模組清單'), { '/templates': [tpl] }), ['from-template', 'template-t'], '/templates', S);
    expect(shown()).not.toContain(S);
    expect(find('template-create')).toBeNull();
    await recover('/templates');
    await vi.waitFor(() => expect(find('template-t')).not.toBeNull());
    expect(find('template-create')).toBeNull();
  });

  it.each([['403', DENIED], ['404', GONE]])('送簽：預覽讀到過又回 %s，候選人收掉、不能送出；恢復後要重新選人', async (_how, reply) => {
    await denySecondary(SUBMIT, ['submit-approval-12', pick('pick-s', ['bob'])], '/records/5/approval/preview', S, reply);
    expect(shown()).not.toContain(S);
    expect(disabled('submit-approval-send')).toBe(true);
    await recover('/records/5/approval/preview');
    expect(disabled('submit-approval-send')).toBe(true);
    await run([pick('pick-s', ['bob'])]);
    expect(disabled('submit-approval-send')).toBe(false);
  });
});

// ─────────────────────────── 規則四：單筆看不到（404）要記住 ───────────────────────────
const REF = { ...field(2, 'reference', '客戶'), reference: { kind: 'module', targetKey: 't', lightUrl: '/modules/t/records/light' } };
interface Single { name: string; page: Page; steps: Step[]; url: string; hidden: () => void; visible: () => void }
const SINGLES: Single[] = [
  { name: '任務', page: { ...TASKS, path: '/tasks?open=7' }, steps: [], url: '/tasks/7', hidden: () => { expect(find('task-not-found')?.textContent).toContain(zhTW.tasks.notFound); expect(find('task-save')).toBeNull(); }, visible: () => expect(shown()).toContain(S) },
  {
    name: '新增單據帶入的參照',
    page: { name: '', load: () => import('./dynamic/FormPage.vue'), path: '/dynamic/m/new?prefill=f_2:9', route: '/dynamic/:moduleKey/new', data: { '/modules/m/schema': schemaOf('m', '報修單', [field(1), REF as never]), '/records/9': recordOf(9, 't', S) } },
    steps: [], url: '/records/9', hidden: () => undefined, visible: () => expect(shown()).toContain(S),
  },
  { name: '積木包詳細', page: withData(caseOf('積木包詳細（已關閉）'), { '/apps/crm': appOf('crm', S, { status: 'Closed' }) }), steps: ['app-delete'], url: '/apps/crm', hidden: () => expect(find('app-delete')).toBeNull(), visible: () => { expect(shown()).toContain(S); expect(find('app-delete')).not.toBeNull(); } },
  { name: '流程設計', page: withData(caseOf('流程設計'), { '/approval-flows/po': { ...(caseOf('流程設計').data['/approval-flows/po'] as object), name: zh(S) } }), steps: [() => component('DesignerToolbar').vm.$emit('deleteFlow')], url: '/approval-flows/po', hidden: () => expect(component('DesignerToolbar').exists()).toBe(false), visible: () => expect(component('DesignerToolbar').exists()).toBe(true) },
];

describe('規則四：讀到過又回 404，之後 500、離開再回來都不顯示舊內容，讀到才恢復', () => {
  it.each(SINGLES)('$name', async (x) => {
    await mountAt(x.page);
    await run(x.steps);
    await settle();
    await vi.waitFor(() => x.visible());
    if (x.steps.length) await isOpen();
    await fail(x.url, GONE);
    for (const when of ['404', '500', '離開再回來', '恢復']) {
      if (when === '500') await fail(x.url, BOOM);
      if (when === '離開再回來') await leaveAndReturn(x.page.path);
      if (when === '恢復') break;
      await vi.waitFor(() => x.hidden());
      expect(shown(), when).not.toContain(S);
      if (x.steps.length) await noDialog(when);
    }
    await recover(x.url);
    await vi.waitFor(() => x.visible());
    if (x.steps.length) await noDialog('恢復');
  });

  it('首次就 404 的單筆不算「看過又不見」：看板移動表單說明後收掉，不會一直停在載入中', async () => {
    await mountAt(withData(LIST, { '/records/5': GONE }));
    await click(moveCard);
    await vi.waitFor(() => expect(notices()).toContain(zhTW.recordBoard.stale));
    await noDialog('那一筆已經不在');
  });
});
