import type { NameLimits } from 'src/domain/dynamic/types';

/** 測試用的 GET /me limits；正式值只有後端一份。 */
export const TEST_LIMITS: NameLimits = {
  reportName: 100, dashboardCardTitle: 100, taskViewName: 100, moduleSection: 100,
  reportRangeN: 3650, taskAssignees: 50, taskKeyword: 100, taskOffsetDays: 3650, conditionListItems: 50, sortFields: 3,
};
