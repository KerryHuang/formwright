import { expect, type Page } from '@playwright/test';

/** 登入只按登入頁的 Demo 帳號按鈕，不在任何欄位輸入密碼。 */
export async function clickDemoAccount(page: Page, userId: string) {
  await page.getByTestId(`demo-account-${userId}`).click();
  await expect(page).not.toHaveURL(/\/login/);
}

export async function loginAs(page: Page, userId: string) {
  await page.goto('/login');
  await clickDemoAccount(page, userId);
}

/** 簽核中心「待我簽核」裡標題符合的那一列（桌機寬度）。 */
export const approvalRow = (page: Page, title: string) => page.locator('[data-testid^="approval-row-"]').filter({ hasText: title });

/** 清單載完（有列，或顯示空清單）之後，斷言某筆「不在」才有意義。 */
export const expectApprovalListLoaded = (page: Page) =>
  expect(page.locator('[data-testid^="approval-row-"]').first().or(page.getByTestId('approval-empty'))).toBeVisible();

/** 從簽核中心點開待簽單據，停在詳情頁。 */
export async function openPendingApproval(page: Page, title: string) {
  await page.goto('/approvals');
  await approvalRow(page, title).click();
  await expect(page.getByTestId('record-title')).toContainText(title);
}
