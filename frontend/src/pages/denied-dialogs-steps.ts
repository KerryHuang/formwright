import { flushPromises } from '@vue/test-utils';
import { expect, vi } from 'vitest';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { shareTargetsWire, boardWire, cardWire, columnWire, viewDetailWire, viewSummaryWire } from 'src/presentation/tasks/board/board-fixtures';
import { ganttWire } from 'src/presentation/tasks/gantt/gantt-fixtures';
import { taskDetailWire } from 'src/presentation/dynamic/tasks/task-fixtures';
import { HttpFail } from 'src/test-utils/mock-http';
import { caseOf, dialogs, field, find, recordOf, router, S, schemaOf, settle, text, wrapper, zh, type Case } from './denied-dialogs-fixtures';

/** 規則測試（denied-dialogs-rules、denied-dialogs-late）共用的頁面與操作。 */

export type Page = Omit<Case, 'dialogs' | 'guard' | 'other'>;
export const GONE = new HttpFail(404, { message: '找不到' });
export const notices = () => document.body.querySelector('.q-notifications')?.textContent ?? '';
export const withData = (x: Page, data: Record<string, unknown>): Page => ({ ...x, data: { ...x.data, ...data } });
export const isOpen = (why = '對話框應該開著') => vi.waitFor(() => expect(dialogs(), `${why}；畫面：${text()}`).not.toEqual([]));
export const input = async (id: string, value: string) => {
  const el = find(id)!;
  const box = (el.matches('input, textarea') ? el : el.querySelector('input, textarea') ?? el.closest('.q-field')!.querySelector('input, textarea')) as HTMLInputElement;
  box.value = value;
  box.dispatchEvent(new Event('input'));
  await flushPromises();
};
/** 下拉選單直接選：jsdom 不好點開虛擬清單。 */
export const pick = (id: string, value: unknown) => async () => {
  await vi.waitFor(() => expect(find(id), `找不到 ${id}；畫面：${text()}`).not.toBeNull());
  const select = wrapper!.findAllComponents({ name: 'QSelect' }).find((c) => c.attributes('data-testid') === id || c.element.querySelector?.(`[data-testid="${id}"]`) || c.element === find(id)?.closest('.q-field') || find(id)!.contains(c.element));
  expect(select, `找不到下拉 ${id}`).toBeDefined();
  select!.vm.$emit('update:modelValue', value);
};
/** 離開這一頁再回來：元件重新掛上，查詢快取還在。 */
export async function leaveAndReturn(path: string) {
  await router.push('/elsewhere');
  await settle();
  await router.push(path);
  await settle();
}

export const ENUM = { ...field(2, 'enum', '狀態'), options: [11, 12].map((n) => ({ id: n, value: `opt_${n}`, label: zh(`狀態${n}`), sequence: n, active: true, isActive: true })) };
export const RECORD = caseOf('單據');
export const SUBMIT = withData(RECORD, {
  '/modules/m/schema': { ...schemaOf('m', '報修單', [field(1), ENUM as never]), workflow: { statusFieldKey: 'f_2', states: [], transitions: [] } },
  '/records/5': { ...recordOf(5), approval: { status: 'none', canSubmit: true } }, '/records/5/approval': { current: null, previous: [], submitTargets: [12] },
  '/records/5/approval/preview': { outcome: 'flow', flowName: zh('採購簽核'), picks: [{ stageCode: 's', name: zh('複核'), min: 1, max: 1, candidates: [{ userId: 'bob', displayName: S }] }], stages: [{ code: 's', name: zh('複核'), status: 'pick', approvers: [], usesFallback: false }] },
});
export const TASKS: Page = {
  name: '我的任務', load: () => import('./tasks/MyTasksPage.vue'), path: '/tasks?view=board&board=5', route: '/tasks',
  data: {
    '/task-views': { mine: [viewSummaryWire(), viewSummaryWire({ id: 6, name: zh('另一張') })], shared: [] }, '/task-board/columns': boardWire({ columns: [columnWire({ cards: [cardWire()] })] }), '/tasks/gantt': ganttWire(),
    '/task-views/5': viewDetailWire({ shares: [{ kind: 'user', id: 'sales02', displayName: S, nameI18n: null }] }), '/task-views/6': viewDetailWire({ id: 6, name: zh('另一張') }), '/task-views/share-targets': shareTargetsWire(),
    '/tasks/capabilities': { subordinates: false }, '/attachments/settings': { uploadEnabled: true, maxBytes: 1, allowedExtensions: [], maxFilesPerField: 1 }, '/tasks/7': taskDetailWire({ id: 7, title: S }), '/tasks/8': taskDetailWire({ id: 8, title: '任務乙' }), 'get /tasks': { items: [], totalCount: 0, currentPage: 1, pagesSize: 20 },
  },
};
/** 沒有 testid 的取消鈕。 */
export const cancel = () => [...document.querySelectorAll<HTMLElement>('.q-dialog button')].find((b) => b.textContent!.trim() === zhTW.dynamic.cancel)!.click();
