import { expect, test, type Page } from '@playwright/test';
import { loginAs } from './helpers';

const openTask = async (page: Page, title: string) => {
  await page.goto('/tasks');
  await page.locator('[data-testid^="my-task-open-"]').filter({ hasText: title }).click();
  await expect(page.getByTestId('task-dialog')).toBeVisible();
};

test('AC-06 任務留言重新整理後仍在', async ({ page }) => {
  const title = '回覆恆川機械樣品問題';
  const comment = 'e2e：樣品尺寸週五前回覆';
  await loginAs(page, 'sales01');
  await openTask(page, title);

  await page.getByTestId('comment-composer').getByRole('textbox').fill(comment);
  await page.getByTestId('comment-send').click();
  await expect(page.getByTestId('task-timeline')).toContainText(comment);

  await openTask(page, title);
  await expect(page.getByTestId('task-timeline')).toContainText(comment);
});
