import { describe, expect, it } from 'vitest';

/** 票 #121：多語名稱的字數上限只有後端一份（GET /me 的 limits）。這些畫面不得再寫死數字。 */
const files = import.meta.glob(
  [
    '../pages/dashboards/DashboardPage.vue', '../pages/system/DashboardsAdminPage.vue', '../presentation/dashboards/DashboardView.vue',
    '../presentation/dashboards/CardOptionsDialog.vue', '../presentation/reports/designer/StepPreview.vue',
    '../presentation/tasks/board/BoardPicker.vue', '../presentation/tasks/board/BoardSettingsDialog.vue',
  ],
  { query: '?raw', import: 'default', eager: true },
) as Record<string, string>;

describe('name length limits come from the server', () => {
  it.each(Object.entries(files))('%s takes maxlength of name inputs from the identity store', (_, source) => {
    const names = source.match(/<I18nTextInput\b[^>]*?\/>|<q-input\b[^>]*?picker\.name[^>]*?\/>/gs) ?? [];
    expect(names.length).toBeGreaterThan(0);
    for (const tag of names) expect(tag).toMatch(/:maxlength="identity\.nameLimits\?\.(reportName|dashboardCardTitle|taskViewName)"/);
  });

  it('covers all seven screens', () => expect(Object.keys(files)).toHaveLength(7));
});

/** 票 #164：模組分區名稱的上限同樣只有後端一份。模組名稱沒有字數上限，這兩頁只檢查分區輸入框。 */
const sectionFiles = import.meta.glob(
  ['../pages/system/dynamic-modules/ModuleListPage.vue', '../pages/system/dynamic-modules/ModuleEditorPage.vue'],
  { query: '?raw', import: 'default', eager: true },
) as Record<string, string>;

describe('module section length limit comes from the server', () => {
  it.each(Object.entries(sectionFiles))('%s takes maxlength of the section input from the identity store', (_, source) => {
    const sections = source.match(/<I18nTextInput\b[^>]*?designer\.section'.*?\/>/gs) ?? [];
    expect(sections).toHaveLength(1);
    expect(sections[0]).toContain(':maxlength="identity.nameLimits?.moduleSection"');
  });

  it('covers both screens', () => expect(Object.keys(sectionFiles)).toHaveLength(2));
});
