import { QueryClient, VueQueryPlugin } from '@tanstack/vue-query';
import { flushPromises, mount } from '@vue/test-utils';
import { createPinia, setActivePinia } from 'pinia';
import * as quasar from 'quasar';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { h } from 'vue';
import { createI18n } from 'vue-i18n';
import type { CalendarImportResult, WorkCalendar, WorkSchedule } from 'src/domain/dynamic/work-calendar-types';
import zhTW from 'shared/i18n/zh-TW/ui.json';
import { useIdentityStore } from 'src/stores/use-identity-store';
import { bodyOf, HttpFail, mockHttp, type Call } from 'src/test-utils/mock-http';
import WorkCalendarPage from './WorkCalendarPage.vue';

let calls: Call[];
vi.stubGlobal('ResizeObserver', class { observe() {} unobserve() {} disconnect() {} });

const day: WorkSchedule = {
  id: 1, code: 'day', name: { 'zh-TW': '日班' }, start: '09:00', end: '18:00', breaks: [{ start: '12:00', end: '13:00' }],
  weekPattern: ['work', 'work', 'work', 'work', 'work', 'rest', 'off'], isDefault: true, active: true, sortOrder: 0, dailyHours: 8,
};
const night: WorkSchedule = {
  ...day, id: 2, code: 'night', name: { 'zh-TW': '夜班' }, start: '20:00', end: '05:00', breaks: [{ start: '00:00', end: '01:00' }], isDefault: false, sortOrder: 1,
};
// 2026-01：1/1 週四元旦放假、2/7 週六補班不在本月；週起始星期一，月曆從 2025-12-29 排起
const calendar = (o: Partial<WorkCalendar> = {}): WorkCalendar => ({
  schedules: [day, night], maxBreaks: 3, today: '2026-01-15', weekStart: 'monday',
  days: [{ date: '2026-01-01', kind: 'holiday', name: { 'zh-TW': '元旦' } }, { date: '2026-02-07', kind: 'workday', name: { 'zh-TW': '補班' } }], ...o,
});
const preview: CalendarImportResult = {
  changes: [{ line: 2, date: '2026-01-01', kind: 'holiday', name: '元旦', change: 'update' }, { line: 3, date: '2026-01-02', kind: '', name: '', change: 'remove' }],
  errors: [{ line: 5, message: '第 5 列：日期格式不對' }], unchanged: 1, skipped: 3, fingerprint: 'fp1',
};

async function mountPage(data: WorkCalendar, admin = true, importReply: (c: Call) => unknown = () => preview, maxImportBytes = 1048576) {
  const pinia = createPinia();
  setActivePinia(pinia);
  useIdentityStore().setSession(admin ? 'admin' : 'sales01');
  calls = mockHttp((c) => {
    if (c.url === '/me') return { userId: 'x', isSystemAdmin: admin, designer: { read: false } };
    if (c.url === '/work-calendar' && c.method === 'get') return data;
    if (c.url === '/work-calendar/import') return importReply(c);
    if (c.url === '/policies/effective') return { moduleKey: null, values: { 'import.maxFileBytes': maxImportBytes }, locales: [] };
    return {};
  });
  const qc = new QueryClient({ defaultOptions: { queries: { retry: false } } });
  const i18n = createI18n({ legacy: false, locale: 'zh-TW', messages: { 'zh-TW': zhTW } });
  const Host = { render: () => h(quasar.QLayout, null, () => h(quasar.QPageContainer, null, () => h(WorkCalendarPage))) };
  const w = mount(Host, {
    attachTo: document.body,
    global: {
      plugins: [[quasar.Quasar, { components: quasar, directives: quasar, plugins: { Notify: quasar.Notify, Dialog: quasar.Dialog } }], pinia, i18n, [VueQueryPlugin, { queryClient: qc }]],
      stubs: { RouterLink: { template: '<a><slot /></a>' } },
    },
  });
  await flushPromises();
  return w;
}
const q = (id: string) => document.querySelector(`[data-testid="${id}"]`) as HTMLElement | null;
const resize = async (width: number) => {
  window.innerWidth = width;
  window.dispatchEvent(new Event('resize'));
  await new Promise((r) => setTimeout(r, 150));
  await flushPromises();
};

describe('WorkCalendarPage', () => {
  afterEach(() => resize(1366));

  it('month grid starts on the policy week start, marks exceptions and weekend kinds from the default shift', async () => {
    const w = await mountPage(calendar());
    expect(q('work-calendar-month')?.textContent).toContain('2026 年 1 月');
    const cells = Array.from(document.querySelectorAll('[data-testid^="work-calendar-day-"]')).map((e) => e.getAttribute('data-testid'));
    expect(cells[0]).toBe('work-calendar-day-2025-12-29');
    expect(cells.length % 7).toBe(0);
    expect(q('work-calendar-day-2026-01-01')?.textContent).toContain('放假');
    expect(q('work-calendar-day-2026-01-01')?.textContent).toContain('元旦');
    expect(q('work-calendar-day-2026-01-03')?.textContent).toContain('休息日');
    expect(q('work-calendar-day-2026-01-04')?.textContent).toContain('例假日');
    expect(q('work-calendar-day-2026-01-05')?.textContent).toContain('上班日');
    q('work-calendar-next')!.click();
    await flushPromises();
    expect(q('work-calendar-day-2026-02-07')?.textContent).toContain('補班');
    w.unmount();
  });

  it('sunday week start puts Sunday first', async () => {
    const w = await mountPage(calendar({ weekStart: 'sunday' }));
    const first = document.querySelector('[data-testid^="work-calendar-day-"]')?.getAttribute('data-testid');
    expect(first).toBe('work-calendar-day-2025-12-28');
    w.unmount();
  });

  it('admin clicks a day and saves a holiday with a name', async () => {
    const w = await mountPage(calendar());
    q('work-calendar-day-2026-01-05')!.click();
    await flushPromises();
    expect(q('calendar-day-dialog')?.textContent).toContain('照班別（上班日）');
    const radios = Array.from(document.querySelectorAll('[data-testid="calendar-day-kind"] [role="radio"]')) as HTMLElement[];
    radios[1].click();
    await flushPromises();
    q('calendar-day-save')!.click();
    await flushPromises();
    const put = calls.find((c) => c.method === 'put' && c.url === '/work-calendar/days/2026-01-05');
    expect(bodyOf(put)).toEqual({ kind: 'holiday', name: {} });
    w.unmount();
  });

  it('choosing "follow shift" sends kind null to remove the exception', async () => {
    const w = await mountPage(calendar());
    q('work-calendar-day-2026-01-01')!.click();
    await flushPromises();
    (document.querySelectorAll('[data-testid="calendar-day-kind"] [role="radio"]')[0] as HTMLElement).click();
    await flushPromises();
    q('calendar-day-save')!.click();
    await flushPromises();
    expect(bodyOf(calls.find((c) => c.method === 'put'))).toEqual({ kind: null, name: {} });
    w.unmount();
  });

  it('non-admins can read but get no edit controls', async () => {
    const w = await mountPage(calendar(), false);
    expect(q('work-calendar-import')).toBeNull();
    q('work-calendar-day-2026-01-05')!.click();
    await flushPromises();
    expect(q('calendar-day-dialog')).toBeNull();
    q('work-calendar-tab-schedules')!.click();
    await flushPromises();
    expect(q('work-schedule-night')?.textContent).toContain('夜班');
    expect(q('work-schedule-add')).toBeNull();
    expect(q('work-schedule-edit-night')).toBeNull();
    w.unmount();
  });

  it('schedule cards: default badge, overnight, no delete on the default; new shift copies the default as template', async () => {
    const w = await mountPage(calendar());
    q('work-calendar-tab-schedules')!.click();
    await flushPromises();
    expect(q('work-schedule-day')?.textContent).toContain('預設');
    expect(q('work-schedule-night')?.textContent).toContain('跨日');
    expect(q('work-schedule-day')?.textContent).toContain('每天 8 小時');
    expect(q('work-schedule-delete-day')).toBeNull();
    expect(q('work-schedule-delete-night')).not.toBeNull();
    q('work-schedule-add')!.click();
    await flushPromises();
    const start = q('work-schedule-start')!;
    expect((start.matches('input') ? start as HTMLInputElement : start.querySelector('input')!).value).toBe('09:00');
    w.unmount();
  });

  it('break count is capped by the server limit', async () => {
    const w = await mountPage(calendar({ maxBreaks: 1 }));
    q('work-calendar-tab-schedules')!.click();
    await flushPromises();
    q('work-schedule-edit-night')!.click();
    await flushPromises();
    expect(q('work-schedule-add-break')?.hasAttribute('disabled') || q('work-schedule-add-break')?.classList.contains('disabled')).toBe(true);
    w.unmount();
  });

  it('import previews first, then commits the same file', async () => {
    const w = await mountPage(calendar());
    q('work-calendar-import')!.click();
    await flushPromises();
    const file = new File(['日期,是否放假,名稱\n'], 'cal.csv', { type: 'text/csv' });
    w.findComponent(quasar.QFile).vm.$emit('update:modelValue', file);
    await flushPromises();
    const previewCall = calls.find((c) => c.url === '/work-calendar/import');
    expect(previewCall?.params).toEqual({ commit: false });
    expect(q('calendar-import-summary')?.textContent).toContain('覆蓋 1');
    expect(q('calendar-import-summary')?.textContent).toContain('改回照班別 1');
    expect(q('calendar-import-summary')?.textContent).toContain('錯誤 1');
    expect(q('calendar-import-errors')?.textContent).toContain('第 5 列');
    q('calendar-import-confirm')!.click();
    await flushPromises();
    expect(calls.filter((c) => c.url === '/work-calendar/import').map((c) => c.params)).toEqual([{ commit: false }, { commit: true, fingerprint: 'fp1' }]);
    w.unmount();
  });

  // 審查 r2 #4：先選 A 再選 B，B 的預覽先回、A 的後回；畫面與確認都要是 B，預覽中不能確認
  it('import ignores a stale preview reply and commits the file it shows', async () => {
    const pending: Record<string, (v: unknown) => void> = {};
    const fileOf = (c: Call) => ((c.data as FormData).get('file') as File).name;
    const w = await mountPage(calendar(), true, (c) => (c.params?.commit
      ? { ...preview, fingerprint: 'done' }
      : new Promise((resolve) => { pending[fileOf(c)] = resolve; })));
    q('work-calendar-import')!.click();
    await flushPromises();
    const pick = async (name: string) => {
      w.findComponent(quasar.QFile).vm.$emit('update:modelValue', new File(['x'], name, { type: 'text/csv' }));
      await flushPromises();
    };
    const confirmDisabled = () => q('calendar-import-confirm')!.hasAttribute('disabled') || q('calendar-import-confirm')!.classList.contains('disabled');
    await pick('a.csv');
    await pick('b.csv');
    expect(confirmDisabled()).toBe(true);
    pending['b.csv']!({ ...preview, changes: [{ line: 2, date: '2026-01-05', kind: 'holiday', name: '', change: 'add' }], fingerprint: 'fpB' });
    await flushPromises();
    pending['a.csv']!({ ...preview, fingerprint: 'fpA' });
    await flushPromises();
    expect(q('calendar-import-summary')?.textContent).toContain('新增 1');
    expect(q('calendar-import-summary')?.textContent).toContain('覆蓋 0');
    expect(confirmDisabled()).toBe(false);
    q('calendar-import-confirm')!.click();
    await flushPromises();
    const commit = calls.find((c) => c.url === '/work-calendar/import' && c.params?.commit);
    expect(commit?.params).toEqual({ commit: true, fingerprint: 'fpB' });
    expect(fileOf(commit!)).toBe('b.csv');
    w.unmount();
  });

  // 審查 r2 #3：確認時日曆已變（409 calendarImportStale）→ 提示並自動重新預覽，對話框留著讓人看過新的變更再確認
  it('import re-previews when the calendar changed after the preview', async () => {
    let previews = 0;
    const w = await mountPage(calendar(), true, (c) => (c.params?.commit
      ? new HttpFail(409, { code: 'calendarImportStale', message: '工作日曆或匯入檔在預覽後有變動，請重新預覽後再確認' })
      : { ...preview, fingerprint: `fp${++previews}`, unchanged: previews }));
    q('work-calendar-import')!.click();
    await flushPromises();
    w.findComponent(quasar.QFile).vm.$emit('update:modelValue', new File(['x'], 'cal.csv', { type: 'text/csv' }));
    await flushPromises();
    q('calendar-import-confirm')!.click();
    await flushPromises();
    expect(calls.filter((c) => c.url === '/work-calendar/import').map((c) => c.params))
      .toEqual([{ commit: false }, { commit: true, fingerprint: 'fp1' }, { commit: false }]);
    expect(q('calendar-import-dialog')).not.toBeNull();
    expect(q('calendar-import-stale')?.textContent).toContain('已依最新的日曆重新預覽');
    expect(q('calendar-import-summary')?.textContent).toContain('不變 5');   // 第二次預覽：unchanged 2 + skipped 3
    w.unmount();
  });

  // hr0 複審 r3：409 之後的自動重新預覽失敗（斷線、500）時，不能顯示「已重新預覽」；改顯示錯誤，沒有預覽可確認
  it('import does not claim a re-preview when the re-preview fails', async () => {
    let previews = 0;
    const w = await mountPage(calendar(), true, (c) => {
      if (c.params?.commit) return new HttpFail(409, { code: 'calendarImportStale', message: '工作日曆或匯入檔在預覽後有變動，請重新預覽後再確認' });
      return ++previews === 1 ? preview : new HttpFail(500, { message: '伺服器錯誤' });
    });
    q('work-calendar-import')!.click();
    await flushPromises();
    w.findComponent(quasar.QFile).vm.$emit('update:modelValue', new File(['x'], 'cal.csv', { type: 'text/csv' }));
    await flushPromises();
    q('calendar-import-confirm')!.click();
    await flushPromises();
    expect(previews).toBe(2);
    expect(q('calendar-import-stale')).toBeNull();
    expect(q('calendar-import-summary')).toBeNull();
    expect(q('calendar-import-confirm')!.hasAttribute('disabled') || q('calendar-import-confirm')!.classList.contains('disabled')).toBe(true);
    expect(document.body.textContent).toContain('請重新預覽後再確認');
    w.unmount();
  });

  it('on a phone the month becomes a day list', async () => {
    const w = await mountPage(calendar());
    await resize(390);
    expect(q('work-calendar-grid')).toBeNull();
    expect(q('work-calendar-list')).not.toBeNull();
    expect(q('work-calendar-day-2025-12-29')).toBeNull();
    expect(q('work-calendar-day-2026-01-01')?.textContent).toContain('元旦');
    w.unmount();
  });
});

// #592 驗收 4
describe('行事曆匯入大小上限', () => {
  it('超過上限的檔不送預覽，畫面寫出上限', async () => {
    const w = await mountPage(calendar(), true, () => preview, 1024);
    q('work-calendar-import')!.click();
    await flushPromises();
    w.findComponent(quasar.QFile).vm.$emit('update:modelValue', new File(['x'.repeat(1025)], 'cal.csv', { type: 'text/csv' }));
    await flushPromises();
    expect(calls.some((c) => c.url === '/work-calendar/import')).toBe(false);
    expect(q('calendar-import-too-big')?.textContent).toContain('「cal.csv」超過大小上限（1 KB）');
    w.unmount();
    document.body.innerHTML = '';
  });
});
