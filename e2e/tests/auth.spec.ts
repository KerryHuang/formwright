import { expect, test } from '@playwright/test';
import { clickDemoAccount } from './helpers';

test('AC-01 未登入導回登入頁，登入後回原頁，可登出', async ({ page }) => {
  await page.goto('/approvals');
  await expect(page.getByText('Demo 帳號（點一下直接登入）')).toBeVisible();

  await clickDemoAccount(page, 'sales01');
  await expect(page).toHaveURL(/\/approvals/);
  await expect(page.getByText('簽核中心').first()).toBeVisible();

  await page.getByTestId('logout').click();
  await expect(page).toHaveURL(/\/login/);
  await page.goto('/approvals');
  await expect(page).toHaveURL(/\/login/);
  await expect(page.getByText('Demo 帳號（點一下直接登入）')).toBeVisible();
});
