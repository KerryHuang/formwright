import { expect, test } from '@playwright/test';
import { approvalRow, loginAs, openPendingApproval } from './helpers';

test('AC-04 業務送簽、主管同意', async ({ page, browser }) => {
  const title = '控制箱面板改版';
  await loginAs(page, 'sales01');
  await page.goto('/dynamic/design-case');
  await page.getByRole('row').filter({ hasText: title }).click();
  await expect(page.getByTestId('record-title')).toContainText(title);
  const recordUrl = page.url();

  await page.getByRole('button', { name: '送出簽核：待主管確認' }).click();
  const submit = page.getByTestId('submit-approval-dialog');
  await submit.getByLabel('意見（選填）').fill('e2e：客戶已確認');
  await submit.getByTestId('submit-approval-send').click();
  await expect(page.getByText('已送出簽核')).toBeVisible();
  await expect(page.getByTestId('approval-pending-readonly')).toBeVisible();

  const managerContext = await browser.newContext();
  const manager = await managerContext.newPage();
  await loginAs(manager, 'manager01');
  await openPendingApproval(manager, title);
  await manager.getByTestId('action-approve').click();
  const approve = manager.getByTestId('approve-dialog');
  await approve.getByLabel('意見（選填）').fill('e2e：同意');
  await approve.getByTestId('approve-send').click();
  await expect(approve).toBeHidden();
  await manager.goto('/approvals');
  // 另一筆種子待簽仍在，代表清單已載入，才斷言這筆不見了
  await expect(manager.locator('[data-testid^="approval-row-"]').first()).toBeVisible();
  await expect(approvalRow(manager, title)).toHaveCount(0);
  await managerContext.close();

  await page.goto(recordUrl);
  await expect(page.getByTestId('approval-main-status')).toContainText('已核准');
  await expect(page.getByTestId('approval-pending-readonly')).toHaveCount(0);
  await expect(page.getByTestId('record-header-bar').getByText('待主管確認', { exact: true })).toBeVisible();
});

test('AC-05 主管退回', async ({ page }) => {
  const title = '門市燈箱改版';
  await loginAs(page, 'manager01');
  await openPendingApproval(page, title);
  const recordUrl = page.url();

  await page.getByTestId('action-reject').click();
  const reject = page.getByTestId('reject-dialog');
  await reject.getByRole('textbox', { name: '意見（必填）' }).fill('e2e：背板尺寸請再確認');
  await reject.getByTestId('reject-send').click();
  await expect(reject).toBeHidden();

  await page.goto('/approvals');
  await expect(page.getByTestId('approval-tab-todo')).toBeVisible();
  await expect(page.locator('[data-testid^="approval-row-"]').first()).toBeVisible();
  await expect(approvalRow(page, title)).toHaveCount(0);

  await page.goto(recordUrl);
  await expect(page.getByTestId('record-title')).toContainText(title);
  await expect(page.getByTestId('record-header-bar').getByText('設計中', { exact: true })).toBeVisible();
  await expect(page.getByTestId('approval-pending-readonly')).toHaveCount(0);
});
