import { expect, test, type Page } from '@playwright/test';
import { loginAs } from './helpers';

const openNewForm = async (page: Page) => {
  await page.goto('/dynamic/design-case');
  await page.getByTestId('new-btn').click();
  await expect(page.getByTestId('form-save')).toBeVisible();
};

/** 關聯記錄欄位（挑選框）：點開後選指定名稱的那一筆。 */
const pickRecord = async (page: Page, label: string, option: string) => {
  await page.getByLabel(label).click();
  await page.getByTestId('popup-dialog').getByTestId('popup-item').filter({ has: page.getByText(option, { exact: true }) }).click();
  await expect(page.getByTestId('popup-dialog')).toBeHidden();
};

/** 使用者欄位（下拉選單）。 */
const pickUser = async (page: Page, label: string, name: string) => {
  await page.getByRole('combobox', { name: label }).click();
  await page.getByRole('option', { name, exact: true }).click();
  await expect(page.getByRole('listbox')).toHaveCount(0);
};

const searchList = async (page: Page, keyword: string) => {
  await page.goto('/dynamic/design-case');
  await page.getByTestId('keyword').fill(keyword);
};

test('AC-02 業務建立一筆設計案', async ({ page }) => {
  const name = 'e2e 招牌改版';
  await loginAs(page, 'sales01');
  await openNewForm(page);

  await page.getByLabel('案名').fill(name);
  await pickRecord(page, '客戶', '安泰五金');
  await pickUser(page, '負責業務', '業務一');
  await pickUser(page, '設計負責人', '設計人員');
  await page.getByLabel('需求說明').fill('e2e：招牌改成可更換面板');
  await page.getByTestId('form-save').click();

  await expect(page.getByTestId('record-title')).toContainText(name);
  await searchList(page, name);
  // 不符合的種子列消失，代表搜尋已生效
  await expect(page.getByRole('row').filter({ hasText: '控制箱面板改版' })).toHaveCount(0);
  await expect(page.getByRole('row').filter({ hasText: name })).toBeVisible();
});

test('AC-03 缺必填欄位不能建立', async ({ page }) => {
  const name = 'e2e 缺必填的設計案';
  await loginAs(page, 'sales01');
  await openNewForm(page);

  await page.getByLabel('案名').fill(name);
  await page.getByTestId('form-save').click();

  await expect(page.getByText('此欄位必填').first()).toBeVisible();
  await expect(page).toHaveURL(/\/dynamic\/design-case\/new/);
  await searchList(page, name);
  await expect(page.getByText('沒有符合條件的資料。')).toBeVisible();
});
