import type { NameLimits } from 'src/domain/dynamic/types';

/** 測試用的 GET /me limits；正式值只有後端一份。 */
export const TEST_LIMITS: NameLimits = {
  reportName: 100, dashboardCardTitle: 100, taskViewName: 100, moduleSection: 100,
  reportRangeN: 3650, taskAssignees: 50, taskKeyword: 100, taskOffsetDays: 3650, conditionListItems: 50, sortFields: 3,
  taskTitle: 200, taskDescription: 4000, taskRuleName: 200, commentBody: 4000, recordSearch: 100, printTemplateKey: 40, siteName: 100, boardCardFields: 6, comparePeriods: 12, decimalScale: 6, tolerancePercent: 100,
  departmentCode: 40, taskCode: 40,
  brandLogoBytes: 524288, brandLogoEdge: 2000,
  appPackageBytes: 1048576, templateBytes: 1048576, periodLockCode: 40,
};
