import { expect, it } from 'vitest';

// #634：`mutateAsync` 之後的程式在元件收掉、換了帳號之後仍會執行，那裡直接呼叫 `$q.notify` 會顯示給下一個登入的人看。
// 用到 `mutateAsync` 的檔一律走 `useSessionToast`／`useSessionNotify`／`useLateNotify`。
const sources = import.meta.glob<string>(['../**/*.vue', '../**/*.ts', '!../**/*.spec.ts'], { query: '?raw', import: 'default', eager: true });
/** 還沒改的既有檔；改掉一個就刪一行，不能增加。 */
const NOT_YET = [
  'pages/system/DataFeedsPage.vue', 'presentation/approvals/DelegateSettingsDialog.vue', 'presentation/dynamic/ledger/RecordLedger.vue', 'presentation/dynamic/plans/PlanScheduleCard.vue',
  'presentation/dynamic/tasks/use-moved-out-notice.ts', 'presentation/locale/LocalePackImportDialog.vue', 'presentation/ops/HealthCheckCard.vue', 'presentation/ops/OpsChannelTab.vue',
  'presentation/period-locks/PeriodLockThroughDialog.vue', 'presentation/tasks/gantt/use-gantt-schedule.ts', 'presentation/work-calendar/CalendarDayDialog.vue',
  'presentation/work-calendar/CalendarImportDialog.vue', 'presentation/work-calendar/WorkScheduleDialog.vue',
];

it('送出後的通知都認得是哪一次登入', () => {
  expect(Object.keys(sources).length).toBeGreaterThan(300);
  const direct = Object.entries(sources)
    .filter(([path, code]) => !path.endsWith('/session-notices.ts') && code.includes('mutateAsync') && /\$q\.notify\b|\bNotify\.create\b/.test(code))
    .map(([path]) => path.replace(/^(\.\.\/|\.\/)/, ''));
  expect(direct.sort()).toEqual([...NOT_YET].sort());
});
