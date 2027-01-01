import { flushPromises } from '@vue/test-utils';
import { beforeEach, describe, expect, it, vi } from 'vitest';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { viewDetailWire } from 'src/presentation/tasks/board/board-fixtures';
import { endSessionNotices } from 'src/stores/session-notices';
import {
  appOf, calls, caseOf, click, DENIED, dialogs, fail, find, hold, moduleOf, mountAt, noDialog, recordOf, recover, refetch, replies, reportOf, router, run, S, settle, shown, text, wrapper, zh, type Step,
} from './denied-dialogs-fixtures';
import { GONE, input, isOpen, TASKS, withData, type Page } from './denied-dialogs-steps';

// #634 第三輪（必修 7～10）：對話框、草稿、下拉與導頁，各自只跟自己的那一份內容走。
vi.setConfig({ testTimeout: 20_000 });
beforeEach(() => endSessionNotices());

const visit = async (path: string) => { await router.push(path); await settle(); };

describe('看板的設定框跟目前看板走，分享框跟被分享的那一張走', () => {
  const PAGE = withData(TASKS, { '/task-views/6': viewDetailWire({ id: 6, name: zh('另一張') }) });
  const SHARE_6: Step[] = ['board-picker', 'picker-share-6'];
  const title = zhTW.taskBoard.share.title;
  const sharing = () => dialogs().some((d) => d.includes(title));

  it('在甲看板分享乙：甲被拒，乙的分享框還在；乙被拒才關', async () => {
    await mountAt(PAGE);
    await run(SHARE_6);
    await vi.waitFor(() => expect(sharing()).toBe(true));
    await fail('/task-views/5');
    expect(sharing(), '甲被拒不關乙的框').toBe(true);
    await fail('/task-views/6');
    await vi.waitFor(() => expect(sharing(), '乙被拒要關').toBe(false));
  });

  it('在甲看板分享乙：甲不再分享而退回預設看板，乙的分享框還在', async () => {
    await mountAt(PAGE);
    await run(SHARE_6);
    await vi.waitFor(() => expect(sharing()).toBe(true));
    await fail('/task-board/columns');
    await vi.waitFor(() => expect(router.currentRoute.value.query.board).toBeUndefined());
    expect(sharing()).toBe(true);
  });

  it('分享的就是目前看板：換到別的看板或換成甘特圖就關', async () => {
    for (const path of ['/tasks?view=board&board=6', '/tasks?view=gantt']) {
      await mountAt(PAGE);
      await run(['board-share']);
      await vi.waitFor(() => expect(sharing()).toBe(true));
      await visit(path);
      await vi.waitFor(() => expect(sharing(), path).toBe(false));
      wrapper!.unmount();
    }
  });

  it('設定框跟目前看板走：甲被拒就關，只有乙被拒不關', async () => {
    await mountAt(PAGE);
    await run(['board-settings']);
    await isOpen();
    await fail('/task-views/6', GONE).catch(() => undefined);
    await isOpen('乙被拒不影響甲的設定框');
    await fail('/task-views/5');
    await noDialog('甲被拒要關');
  });
});

// 換了設定就換了查詢：被拒的次數要重新起算，不能拿上一個查詢的次數比
it('預設看板套用設定、被拒、恢復之後，再套用同一份設定會留著', async () => {
  await mountAt({ ...TASKS, path: '/tasks?view=board' });
  const apply = async () => { await run(['board-settings', 'settings-apply']); await settle(); };
  await apply();
  expect(find('board-unsaved')).not.toBeNull();
  // 只有這份設定的查詢被拒一次，預設看板的查詢沒有：兩個查詢的次數不同
  let refused = false;
  const columns = TASKS.data['/task-board/columns'];
  replies['/task-board/columns'] = () => { const first = !refused; refused = true; return first ? DENIED : columns; };
  await refetch();
  await vi.waitFor(() => expect(find('board-unsaved'), '被拒後草稿不留').toBeNull());
  await settle();
  for (const time of ['第一次', '第二次']) {
    await apply();
    expect(find('board-unsaved'), `恢復後${time}套用`).not.toBeNull();
  }
});

describe('報表的資料來源：只遮被拒的那一類', () => {
  const definition = (source: object) => ({ ...(reportOf(7, '甲報表').definition as object), ...source });
  const page = (source: object): Page => ({
    name: '', load: () => import('./reports/ReportDesignerPage.vue'), path: '/reports/7/edit', route: '/reports/:id(\\d+)/edit',
    data: {
      '/reports/7': { ...reportOf(7, '甲報表'), definition: definition(source) }, '/reports/catalog': [{ key: 'm', name: `模組${S}` }], '/reports/catalog/m': { fields: [], via: [], children: [] },
      '/reports/datasets': [{ dataset: 'tasks', name: `任務${S}` }], '/reports/datasets/tasks/catalog': { fields: [], via: [], children: [] },
    },
  });
  const KINDS = [
    { kind: '模組', url: '/reports/catalog', value: 'module:m', name: `模組${S}`, other: 'dataset:tasks', otherName: `任務${S}`, source: { dataset: 'module', mainModuleKey: 'm' } },
    { kind: '系統資料', url: '/reports/datasets', value: 'dataset:tasks', name: `任務${S}`, other: 'module:m', otherName: `模組${S}`, source: { dataset: 'tasks', mainModuleKey: null } },
  ];
  const select = () => wrapper!.findAllComponents({ name: 'QSelect' }).find((c) => c.attributes('data-testid') === 'main-module' || c.element.querySelector('[data-testid="main-module"]'))!;
  const options = () => JSON.stringify(select().props('options'));

  it.each(KINDS)('目前選的是$kind，它的名單被拒：名稱不見、原值還在、另一類照常可選', async (x) => {
    await mountAt(page(x.source));
    await vi.waitFor(() => expect(shown()).toContain(x.name));
    await fail(x.url);
    expect(shown()).not.toContain(x.name);
    expect(options()).not.toContain(x.name);
    expect(shown(), '要說沒有權限').toContain(zhTW.dynamic.forbidden);
    expect(select().props('modelValue'), '原值還在').toBe(x.value);
    expect(options()).toContain(x.otherName);
    select().vm.$emit('update:modelValue', x.other);
    await flushPromises();
    if (find('main-change-confirm')) await click('main-change-confirm');
    expect(select().props('modelValue')).toBe(x.other);
    await vi.waitFor(() => expect(shown()).toContain(x.otherName));
    await recover(x.url);
    expect(options()).toContain(x.name);
  });

  it.each(KINDS)('目前選的是$kind，另一類的名單被拒：目前的照常顯示，另一類說沒有權限', async (x) => {
    const other = KINDS.find((k) => k !== x)!;
    await mountAt(page(x.source));
    await vi.waitFor(() => expect(shown()).toContain(x.name));
    await fail(other.url);
    expect(shown()).toContain(x.name);
    expect(options()).not.toContain(other.name);
    expect(shown()).toContain(zhTW.dynamic.forbidden);
  });
});

describe('刪除成功後的導頁：核對這一次進入', () => {
  const PURGE = { canDelete: true, blockers: [], purge: { records: 0, indexRows: 0, historyRows: 0 }, clearedValues: 0, purgedTotal: 0, cleared: [], orphaned: [], reports: [] };
  const closed = (key: string, name: string) => appOf(key, name, { status: 'Closed' });
  const DELETES = [
    { name: '積木包', page: withData(caseOf('積木包詳細（已關閉）'), { '/apps/crm': closed('crm', '客戶'), '/apps/sales': closed('sales', '銷售'), '/apps/crm/delete-check': PURGE }), other: '/system/apps/sales', act: ['app-delete', 'app-delete-confirm', 'app-delete-submit'], url: 'delete /apps/crm', source: '/apps/crm', to: '/system/apps' },
    { name: '報表', page: withData(caseOf('報表'), { '/reports/7': { ...reportOf(7, '甲'), isOwner: true } }), other: '/reports/8', act: ['report-delete', 'delete-confirm'], url: 'delete /reports/7', source: '/reports/7', to: '/reports' },
    { name: '單據', page: withData(caseOf('單據'), { '/records/6': recordOf(6) }), other: '/dynamic/m/6', act: ['record-delete', () => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].at(-1)!.click()], url: 'delete /records/5', source: '/records/5', to: '/dynamic/m' },
    {
      name: '模組', page: withData(caseOf('模組設計'), { '/modules/m': moduleOf('m', '甲'), '/modules/n': moduleOf('n', '乙'), '/modules/m/delete-check': PURGE }), other: '/m/n',
      act: ['delete-module', () => vi.waitFor(() => expect(find('delete-confirm-input')).not.toBeNull()), () => input('delete-confirm-input', 'm'), 'delete-submit'], url: 'delete /modules/m', source: '/modules/m', to: '/system/dynamic-modules',
    },
  ] as { name: string; page: Page; other: string; act: Step[]; url: string; source: string; to: string }[];
  const begin = async (x: (typeof DELETES)[number]) => {
    await mountAt(x.page);
    const late = hold(() => (x.name === '積木包' ? { warnings: [] } : null));
    replies[x.url] = late.reply;
    await run(x.act);
    await vi.waitFor(() => expect(calls.some((c) => `${c.method} ${c.url}` === x.url), text().slice(-300)).toBe(true));
    return async () => { late.release(); await settle(); await flushPromises(); };
  };

  it.each(DELETES)('$name：還在原頁，自己刪掉造成的 404 照常離開', async (x) => {
    const finish = await begin(x);
    await fail(x.source, GONE);
    await finish();
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe(x.to));
  });

  it.each(DELETES)('$name：換到別筆再回來，晚到的成功不帶人離開', async (x) => {
    const finish = await begin(x);
    await visit(x.other);
    await visit(x.page.path);
    await finish();
    await new Promise((r) => { setTimeout(r); });
    expect(router.currentRoute.value.path).toBe(x.page.path);
  });
});
